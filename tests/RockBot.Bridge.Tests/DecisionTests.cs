using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace RockBot.Bridge.Tests;

/// <summary>
/// <c>/decide</c>: the decision model asked with the bridge's key, its usage told to the Host, and
/// an unsure answer (never a failure) whenever it can't answer.
/// </summary>
[TestClass]
public sealed class DecisionTests
{
    private const string HostToken = "host-token";
    private const string SandboxToken = "sandbox-token";
    private const string Key = "foundry-key";

    private readonly string _data = TestData.NewDirectory();
    private readonly ConcurrentQueue<(string Path, string? ApiKey, string? Authorization, JsonObject Body)> _received = new();
    private WebApplication _fake = null!;
    private LiveConfig _config = null!;
    private WebApplicationFactory<Program>? _bridge;

    /// <summary>What the fake Foundry answers; null answers 500.</summary>
    private string? _answer = """{"model":"microsoft-decision-1","answers":{"answer":{"noul":0.08,"type":"noul"}},"usage":{"input_tokens":1000000,"output_tokens":1}}""";

    [TestInitialize]
    public async Task Init()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = ["--urls=http://127.0.0.1:0"] });
        builder.Logging.ClearProviders();
        _fake = builder.Build();
        _fake.MapPost("/{**path}", async (string path, HttpContext context) =>
        {
            var body = (await JsonNode.ParseAsync(context.Request.Body))!.AsObject();
            _received.Enqueue((path, context.Request.Headers["api-key"].ToString(), context.Request.Headers.Authorization.ToString(), body));
            return path == "internal/usage" || _answer is not null
                ? Results.Text(path == "internal/usage" ? "{}" : _answer!, "application/json")
                : Results.StatusCode(500);
        });
        await _fake.StartAsync();
        var url = _fake.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _config = new LiveConfig();
        _config.Set("Bridge:DataDirectory", _data);
        _config.Set("Bridge:HostUrl", url);
        _config.Set("Bridge:Decision:Endpoint", url);
        _config.Set("Bridge:Decision:ApiKey", Key);
        _config.Set("Bridge:Decision:Deployment", "decision-1");
        _config.Set("Bridge:Decision:MaxStateChars", "50");
        _bridge = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Bridge:HostToken", HostToken);
            b.UseSetting("Bridge:SandboxToken", SandboxToken);
            b.ConfigureAppConfiguration((_, c) => c.Add(_config));
        });
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        _bridge?.Dispose();
        await _fake.DisposeAsync();
        TestData.Delete(_data);
    }

    private HttpClient Client(string? token)
    {
        var client = _bridge!.CreateClient();
        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static object Request(string state = "From: Ana. Can we meet?", params string[] labels) => new
    {
        question = "Does a person need a reply?", labels = labels.Length == 0 ? ["yes", "no"] : labels, state, session = "s1", run = "r1",
    };

    private async Task<DecideResult> DecideAsync(object request, string token = SandboxToken)
    {
        using var response = await Client(token).PostAsJsonAsync("/decide", request);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<DecideResult>())!;
    }

    [TestMethod]
    public async Task TwoLabels_AskYesOrNo_WithTheBridgesKey_AndTellTheHostTheCost()
    {
        var result = await DecideAsync(Request());

        Assert.AreEqual("no", result.Label);
        Assert.AreEqual(0.92, result.Confidence, 1e-9);
        var asked = _received.Single(r => r.Path != "internal/usage");
        Assert.AreEqual("providers/microsoft/v1/systemone", asked.Path);
        Assert.AreEqual(Key, asked.ApiKey);
        Assert.AreEqual("decision-1", (string?)asked.Body["model"]);
        Assert.AreEqual("From: Ana. Can we meet?", (string?)asked.Body["state"]);
        var question = asked.Body["questions"]!["answer"]!;
        Assert.AreEqual("noul", (string?)question["type"]);
        Assert.AreEqual("yes", (string?)question["criteria"]!["true"]);
        Assert.AreEqual("no", (string?)question["criteria"]!["false"]);
        var usage = _received.Single(r => r.Path == "internal/usage");
        Assert.AreEqual($"Bearer {HostToken}", usage.Authorization);
        Assert.AreEqual("decide", (string?)usage.Body["model"]);
        Assert.AreEqual("s1", (string?)usage.Body["session"]);
        Assert.AreEqual(0.042, (double)usage.Body["cost"]!, 1e-9);
    }

    [TestMethod]
    public async Task MoreLabels_AreAChoice_WithItsConfidence()
    {
        _answer = """{"answers":{"answer":{"choice":"billing","confidence":0.85,"probabilities":{"support":0.1,"billing":0.85,"sales":0.05},"type":"choice"}},"usage":{"input_tokens":10,"output_tokens":1}}""";

        var result = await DecideAsync(Request("invoice 42", "support", "billing", "sales"));

        Assert.AreEqual(("billing", 0.85), (result.Label, result.Confidence));
        var question = _received.Single(r => r.Path != "internal/usage").Body["questions"]!["answer"]!;
        Assert.AreEqual("choice", (string?)question["type"]);
        Assert.AreEqual(3, question["criteria"]!.AsObject().Count);
    }

    [TestMethod]
    public async Task ItIsUnsure_NotFailing_WhenTheModelCantAnswer()
    {
        var tooLong = await DecideAsync(Request(new string('x', 51)));
        Assert.IsTrue(_received.IsEmpty, "State past the limit is not sent, not even cut short.");
        _answer = null;
        var failed = await DecideAsync(Request());
        _answer = """{"answers":{"answer":{"choice":"refunds","type":"choice"}}}""";
        var notALabel = await DecideAsync(Request("x", "support", "billing", "sales"));
        _config.Set("Bridge:Decision:ApiKey", "");
        _config.Reload();
        var notConfigured = await DecideAsync(Request());

        foreach (var r in new[] { tooLong, failed, notALabel, notConfigured })
            Assert.AreEqual((null, 0d), (r.Label, r.Confidence), r.Reason);
        StringAssert.Contains(failed.Reason, "HTTP 500");
        StringAssert.Contains(notConfigured.Reason, "no decision model is configured");
    }

    [TestMethod]
    public async Task ItTakesEitherToken_AndRefusesBadQuestions()
    {
        using var nobody = await Client(null).PostAsJsonAsync("/decide", Request());
        using var oneLabel = await Client(SandboxToken).PostAsJsonAsync("/decide", Request("x", "yes"));
        using var sameLabel = await Client(SandboxToken).PostAsJsonAsync("/decide", Request("x", "yes", "yes"));
        var host = await DecideAsync(Request(), HostToken);

        Assert.AreEqual(HttpStatusCode.Unauthorized, nobody.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, oneLabel.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, sameLabel.StatusCode);
        Assert.AreEqual("no", host.Label);
    }
}
