using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using MiniRockBot.Bridge.Mcp;

namespace MiniRockBot.Bridge.Tests;

/// <summary>A call refused with -32042: the user gets the link, the model is told to wait, the completion reaches the session.</summary>
[TestClass]
public sealed class McpUrlStepTests
{
    private const string HostToken = "host-token";

    private McpHarness _server = null!;
    private FakeHost _host = null!;
    private PushTests.FakeNtfy _ntfy = null!;
    private readonly LiveConfig _config = new();
    private WebApplicationFactory<Program> _bridge = null!;
    private HttpClient _http = null!;
    private readonly string _data = TestData.NewDirectory();

    [TestInitialize]
    public async Task Init()
    {
        _server = new McpHarness();
        await _server.StartAsync();
        _host = new FakeHost();
        await _host.StartAsync();
        _ntfy = new PushTests.FakeNtfy();
        await _ntfy.StartAsync();

        var config = _config;
        config.Set("Bridge:Push:Topic", "agent");
        config.Set("Bridge:Push:ApprovalTopic", "approvals");
        config.Set("Bridge:DataDirectory", _data);
        config.Set("Bridge:HostUrl", _host.Url);
        config.Set("Bridge:Servers:notes:Url", _server.Url);
        config.Set("Bridge:Autonomy:notes:Server", "notes");
        config.Set("Bridge:Autonomy:notes:Tool", "*");
        _bridge = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Bridge:HostToken", HostToken);
            b.ConfigureAppConfiguration((_, c) => c.Add(config));
        });
        _http = _bridge.CreateClient();
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", HostToken);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!(await (await _http.PostAsJsonAsync("/mcp/search", new { query = "" })).Content.ReadFromJsonAsync<McpSearchResponse>())!
                   .Servers.Single().Connected)
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail("Timed out waiting for the server to connect.");
            await Task.Delay(100);
        }
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        _bridge.Dispose();
        await _server.DisposeAsync();
        await _host.DisposeAsync();
        await _ntfy.DisposeAsync();
        TestData.Delete(_data);
    }

    private async Task<McpCallResponse> CallAsync(string tool)
    {
        using var response = await _http.PostAsJsonAsync("/mcp/call", new { server = "notes", tool, session = "s1" });
        return (await response.Content.ReadFromJsonAsync<McpCallResponse>())!;
    }

    [TestMethod]
    public async Task A_needed_browser_step_keeps_the_link_from_the_model_and_its_completion_reaches_the_session()
    {
        // Without push the link can't reach the user, and the model is told so rather than sent looking.
        var undelivered = await CallAsync("open_vault");
        Assert.AreEqual("rejected", undelivered.Error);
        StringAssert.Contains(undelivered.Content.Single().Text, "could not be sent to the user");

        _config.Set("Bridge:Push:Url", _ntfy.Url);
        _config.Reload();
        var refused = await CallAsync("open_vault");

        Assert.AreEqual("user-step-required", refused.Error, refused.Content.FirstOrDefault()?.Text);
        var text = string.Join("\n", refused.Content.Select(c => c.Text));
        StringAssert.Contains(text, "Sign in to the vault.");
        StringAssert.Contains(text, "call open_vault again");
        Assert.DoesNotContain("https://signin.example", text, "the link goes to the user only");
        StringAssert.Contains(_ntfy.Received.Single().Message, "https://signin.example/start");

        await CallAsync("finish_signin");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (_host.Events.Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        var finished = _host.Events.Single();
        Assert.AreEqual(("s1", "answer"), (finished.Session, finished.Kind));
        StringAssert.Contains(finished.Text, "Call open_vault again now.");

        var retried = await CallAsync("open_vault");
        Assert.IsFalse(retried.IsError);
        Assert.AreEqual("vault contents", retried.Content.Single().Text);
    }
}
