using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using RockBot.Bridge.Approvals;
using RockBot.Bridge.Mcp;

namespace RockBot.Bridge.Tests;

/// <summary>Approving with changed arguments (#975): checked against the tool's schema, run once with them, and the session told what changed.</summary>
[TestClass]
public sealed class ApprovalEditTests
{
    private const string HostToken = "host-token";

    private readonly string _data = TestData.NewDirectory();
    private McpHarness _server = null!;
    private FakeHost _host = null!;
    private WebApplicationFactory<Program>? _bridge;
    private HttpClient _http = null!;

    [TestInitialize]
    public async Task Init()
    {
        _server = new McpHarness();
        await _server.StartAsync();
        _host = new FakeHost();
        await _host.StartAsync();
        var config = new LiveConfig();
        config.Set("Bridge:DataDirectory", _data);
        config.Set("Bridge:HostUrl", _host.Url);
        config.Set("Bridge:Servers:notes:Url", _server.Url);
        _bridge = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Bridge:HostToken", HostToken);
            b.UseSetting("Bridge:SandboxToken", "sandbox-token");
            b.ConfigureAppConfiguration((_, c) => c.Add(config));
        });
        _http = _bridge.CreateClient();
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", HostToken);
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!(await SearchConnectedAsync()))
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail("notes never connected");
            await Task.Delay(100);
        }
    }

    private async Task<bool> SearchConnectedAsync()
    {
        using var response = await _http.PostAsJsonAsync("/mcp/search", new { query = "", server = "notes" });
        return (await response.Content.ReadFromJsonAsync<McpSearchResponse>())!.Servers.Single().Connected;
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        _bridge?.Dispose();
        await _server.DisposeAsync();
        await _host.DisposeAsync();
        TestData.Delete(_data);
    }

    private async Task<string> WaitingAsync(string text)
    {
        using var response = await _http.PostAsJsonAsync("/mcp/call", new { server = "notes", tool = "send_note", arguments = new { text }, session = "s1", run = "r1" });
        var body = string.Join("\n", (await response.Content.ReadFromJsonAsync<McpCallResponse>())!.Content.Select(c => c.Text));
        return body.Substring(body.IndexOf("apr-", StringComparison.Ordinal), 12);
    }

    [TestMethod]
    public async Task ChangedArguments_RunOnce_AndTheSessionHearsWhatChanged()
    {
        var id = await WaitingAsync("hi Bob");

        using var approved = await _http.PostAsJsonAsync($"/approvals/{id}/approve", new { arguments = new { text = "hi Alice" } });
        Assert.AreEqual(HttpStatusCode.OK, approved.StatusCode, await approved.Content.ReadAsStringAsync());
        var decision = (await approved.Content.ReadFromJsonAsync<DecisionResponse>())!;
        Assert.AreEqual("sent hi Alice", decision.Approval.Result!.Content.Single().Text);
        Assert.AreEqual("hi Alice", decision.Approval.Arguments.GetProperty("text").GetString());
        Assert.AreEqual("hi Bob", decision.Approval.OriginalArguments!.Value.GetProperty("text").GetString());
        Assert.AreEqual(1, _server.State.Sends);

        var e = _host.Events.Single();
        StringAssert.Contains(e.Text, "changed its arguments before approving");
        StringAssert.Contains(e.Text, "- text: \"hi Bob\" → \"hi Alice\"");
        StringAssert.Contains(e.Text, "sent hi Alice");
    }

    [TestMethod]
    [DataRow("""{"text": 42}""", "arguments.text must be string")]
    [DataRow("""{"text": null}""", "arguments.text is required")]
    [DataRow("""[1]""", "must be a JSON object")]
    public async Task ArgumentsThatDontFitTheSchema_AreRefused_AndTheCallStillWaits(string changes, string problem)
    {
        var id = await WaitingAsync("hi");

        using var refused = await _http.PostAsync($"/approvals/{id}/approve",
            new StringContent($$"""{"arguments": {{changes}}}""", System.Text.Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.BadRequest, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(), problem);
        Assert.AreEqual(0, _server.State.Sends);
        Assert.AreEqual("pending", (await _http.GetFromJsonAsync<ApprovalView>($"/approvals/{id}"))!.State);

        using var plain = await _http.PostAsJsonAsync($"/approvals/{id}/approve", new { });
        Assert.AreEqual(HttpStatusCode.OK, plain.StatusCode);
        Assert.IsNull((await plain.Content.ReadFromJsonAsync<DecisionResponse>())!.Approval.OriginalArguments);
        Assert.AreEqual(1, _server.State.Sends);
    }

    [TestMethod]
    public void Schema_Subset()
    {
        var schema = JsonDocument.Parse("""
            {"type":"object","required":["to"],"additionalProperties":false,
             "properties":{"to":{"type":"string"},"count":{"type":"integer"},"tags":{"type":"array","items":{"type":"string"}},
                           "mode":{"enum":["a","b"]}}}
            """).RootElement;
        var (ok, none) = ApprovalEdits.Apply("""{"to":"x","api_key":"s"}""", JsonDocument.Parse("""{"count":2,"api_key":null}""").RootElement, schema);
        Assert.IsNull(none);
        Assert.AreEqual("""{"to":"x","count":2}""", ok);

        var (_, problem) = ApprovalEdits.Apply("""{"to":"x"}""",
            JsonDocument.Parse("""{"count":2.5,"tags":["a",1],"mode":"c","extra":true}""").RootElement, schema);
        StringAssert.Contains(problem, "arguments.count must be integer");
        StringAssert.Contains(problem, "arguments.tags[1] must be string");
        StringAssert.Contains(problem, "arguments.mode must be one of");
        StringAssert.Contains(problem, "arguments.extra is not an argument");

        Assert.IsNotNull(ApprovalEdits.Apply("{}", JsonDocument.Parse("{}").RootElement, null).Problem, "no schema, no edit");
    }

    [TestMethod]
    public void Describe_HidesSecrets_AndNamesRemovedAndAdded()
    {
        var text = ApprovalEdits.Describe("""{"to":"a","api_key":"old","cc":"c"}""", """{"to":"b","api_key":"new","bcc":"d"}""");
        StringAssert.Contains(text, "- to: \"a\" → \"b\"");
        StringAssert.Contains(text, "- api_key: changed (hidden)");
        Assert.DoesNotContain("new", text);
        StringAssert.Contains(text, "- cc: \"c\" → removed");
        StringAssert.Contains(text, "- bcc: added \"d\"");
    }
}
