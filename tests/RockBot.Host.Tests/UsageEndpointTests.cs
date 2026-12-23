using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using RockBot.Kernel;
using RockBot.Kernel.Store;
using RockBot.Kernel.Tests;
using RockBot.Kernel.Workspace;

namespace RockBot.Host.Tests;

/// <summary>Item 20: usage and cost per run, from the kernel's usage table, without asking the model.</summary>
[TestClass]
public sealed class UsageEndpointTests
{
    private const string Token = "test-token";
    private const string BridgeToken = "bridge-token";

    private string _dataDirectory = null!;
    private WebApplicationFactory<Program> _factory = null!;

    [TestInitialize]
    public void Init()
    {
        _dataDirectory = Path.Combine(Path.GetTempPath(), "rockbot-host-tests", Guid.NewGuid().ToString("N"));
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Host:AccessToken", Token);
            b.UseSetting("Kernel:DataDirectory", _dataDirectory);
            b.UseSetting("Kernel:DefaultModel", "test");
            b.UseSetting("Kernel:AutoTitles", "false"); // its calls would take the scripted steps
            b.UseSetting("Sandbox:Url", "http://127.0.0.1:9/");
            b.UseSetting("Sandbox:Token", "unused");
            b.UseSetting("Bridge:Token", BridgeToken);
            b.ConfigureServices(s =>
            {
                s.AddSingleton<IModelCatalog>(new ModelCatalog([new ModelEntry("test", new ScriptedChatClient(), 100_000)]));
                s.AddSingleton<ISandbox>(new InMemorySandbox());
            });
        });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _factory.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dataDirectory, recursive: true); } catch (IOException) { }
    }

    [TestMethod]
    public async Task Usage_IsReportedPerRun_ByModel_AndByPeriod()
    {
        var store = _factory.Services.GetRequiredService<KernelStore>();
        await store.RecordUsageAsync(new UsageRecord("run-a", "s1", "strong", 1000, 100, 800, 0, 0.01));
        await store.RecordUsageAsync(new UsageRecord("run-a", "s1", "strong", 1200, 50, 1000, 0, 0.02));
        await store.RecordUsageAsync(new UsageRecord("run-b", "s2", "local", 500, 20, 0, 0, 0));
        var now = DateTimeOffset.UtcNow;
        await store.CreateScheduleAsync(new ScheduleInfo("schedule-g", "schedule-g", "0 7 * * *", "UTC", "x", now, true, "gate.sh"), "test", null);
        await store.FireDueSchedulesAsync(now, _ => now.AddDays(1), new Dictionary<string, string?> { ["schedule-g"] = null });
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);

        var report = JsonNode.Parse(await client.GetStringAsync("/usage?days=7&runs=10"))!;
        var onlyS2 = JsonNode.Parse(await client.GetStringAsync("/usage?session=s2"))!;

        Assert.AreEqual(1L, (long)report["periods"]!.AsArray().Single(p => (string?)p!["name"] == "24h")!["skippedFires"]!, "a gate's skip");
        var day = report["periods"]!.AsArray().Single(p => (string?)p!["name"] == "24h")!["total"]!;
        Assert.AreEqual((3L, 2700L, 170L), ((long)day["calls"]!, (long)day["inputTokens"]!, (long)day["outputTokens"]!));
        Assert.AreEqual(0.03, (double)day["cost"]!, 1e-9);
        var models = report["models"]!.AsArray();
        Assert.AreEqual("strong", (string?)models[0]!["model"], "costliest first");
        var runA = report["runs"]!.AsArray().Single(r => (string?)r!["runId"] == "run-a")!;
        Assert.AreEqual(("s1", "strong", 2L, 1800L), ((string?)runA["sessionId"], (string?)runA["model"], (long)runA["calls"]!, (long)runA["cachedInputTokens"]!));
        Assert.AreEqual("run-b", (string?)onlyS2["runs"]!.AsArray().Single()!["runId"]);
    }

    [TestMethod]
    public async Task Usage_NeedsTheAccessToken()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync("/usage");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task TheBridgesDecisions_AreRecorded_WithTheBridgesTokenOnly()
    {
        using var bridge = _factory.CreateClient();
        bridge.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", BridgeToken);
        using var user = _factory.CreateClient();
        user.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        var usage = new { session = "s1", run = (string?)null, model = "decide", inputTokens = 500, outputTokens = 1, cost = 0.00002 };

        using var fromBridge = await bridge.PostAsJsonAsync("/internal/usage", usage);
        using var fromUser = await user.PostAsJsonAsync("/internal/usage", usage);
        using var negative = await bridge.PostAsJsonAsync("/internal/usage", usage with { cost = -1 });

        Assert.AreEqual((HttpStatusCode.OK, HttpStatusCode.Unauthorized, HttpStatusCode.BadRequest), (fromBridge.StatusCode, fromUser.StatusCode, negative.StatusCode));
        var report = JsonNode.Parse(await user.GetStringAsync("/usage"))!;
        var run = report["runs"]!.AsArray().Single()!;
        Assert.AreEqual(("decide-s1", "s1", "decide"), ((string?)run["runId"], (string?)run["sessionId"], (string?)run["model"]));
        Assert.AreEqual(0.00002, (double)report["periods"]!.AsArray()[0]!["total"]!["cost"]!, 1e-12, "it counts toward the day's spend");
    }
}