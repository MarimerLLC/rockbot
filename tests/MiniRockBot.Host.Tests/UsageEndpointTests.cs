using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using MiniRockBot.Kernel;
using MiniRockBot.Kernel.Store;
using MiniRockBot.Kernel.Tests;
using MiniRockBot.Kernel.Workspace;

namespace MiniRockBot.Host.Tests;

/// <summary>Item 20: usage and cost per run, from the kernel's usage table, without asking the model.</summary>
[TestClass]
public sealed class UsageEndpointTests
{
    private const string Token = "test-token";

    private string _dataDirectory = null!;
    private WebApplicationFactory<Program> _factory = null!;

    [TestInitialize]
    public void Init()
    {
        _dataDirectory = Path.Combine(Path.GetTempPath(), "minirockbot-host-tests", Guid.NewGuid().ToString("N"));
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Host:AccessToken", Token);
            b.UseSetting("Kernel:DataDirectory", _dataDirectory);
            b.UseSetting("Kernel:DefaultModel", "test");
            b.UseSetting("Sandbox:Url", "http://127.0.0.1:9/");
            b.UseSetting("Sandbox:Token", "unused");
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
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);

        var report = JsonNode.Parse(await client.GetStringAsync("/usage?days=7&runs=10"))!;
        var onlyS2 = JsonNode.Parse(await client.GetStringAsync("/usage?session=s2"))!;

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
}
