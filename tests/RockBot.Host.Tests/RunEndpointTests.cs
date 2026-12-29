using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using RockBot.Kernel;
using RockBot.Kernel.Store;
using RockBot.Kernel.Tests;
using RockBot.Kernel.Workspace;

namespace RockBot.Host.Tests;

/// <summary>
/// The Host's background-run endpoints for the web UI's Operations panel: <c>GET /runs</c> lists
/// every run, whoever started it, and <c>POST /runs/{id}/stop</c> stops one — a stop the user made,
/// so the run's parent hears of it. An id that is not a run's is a 404; a finished run stops nothing.
/// </summary>
[TestClass]
public sealed class RunEndpointTests
{
    private const string Token = "test-token";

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

    private HttpClient Client()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return client;
    }

    /// <summary>Three runs of three states: run-a is running (started by s1), run-b is queued, run-c
    /// is finished; plus run-d, whose task and latest text are long enough to be clipped.</summary>
    private async Task<KernelStore> StoreWithRunsAsync()
    {
        var store = _factory.Services.GetRequiredService<KernelStore>();
        await store.GetOrCreateSessionAsync("s1", "user", "test");
        await store.GetOrCreateSessionAsync("run-a", SessionKinds.Run, "test", "s1");
        await store.EnqueueAsync("run-a", InputKinds.Task, "work on it");
        await store.AppendMessagesAsync("run-a", [new ChatMessage(ChatRole.Assistant, "looking into it")]);
        await store.SetOpenRunAsync("run-a", "open");
        await store.GetOrCreateSessionAsync("run-b", SessionKinds.Run, "test");
        await store.EnqueueAsync("run-b", InputKinds.Task, "queued task");
        await store.GetOrCreateSessionAsync("run-c", SessionKinds.Run, "test");
        await store.GetOrCreateSessionAsync("run-d", SessionKinds.Run, "test");
        await store.EnqueueAsync("run-d", InputKinds.Task, new string('t', 400));
        await store.AppendMessagesAsync("run-d", [new ChatMessage(ChatRole.Assistant, new string('l', 400))]);
        return store;
    }

    private static JsonNode? Run(JsonArray runs, string id) => runs.SingleOrDefault(r => (string?)r!["id"] == id);

    [TestMethod]
    public async Task Runs_ListsTheActiveOnes_AndAllWhenAsked()
    {
        await StoreWithRunsAsync();
        using var client = Client();

        var active = JsonNode.Parse(await client.GetStringAsync("/runs"))!.AsArray();
        Assert.IsNotNull(Run(active, "run-a"), "the running one is listed");
        Assert.IsNotNull(Run(active, "run-b"), "the queued one is listed");
        Assert.IsNotNull(Run(active, "run-d"), "the other queued one is listed");
        Assert.IsNull(Run(active, "run-c"), "the finished one is not, unless asked for");

        var a = Run(active, "run-a")!;
        Assert.AreEqual(("s1", "running", "test", 1L, "work on it", "looking into it"),
            ((string?)a["parentId"], (string?)a["status"], (string?)a["model"], (long?)a["steps"], (string?)a["task"], (string?)a["latest"]));

        var d = Run(active, "run-d")!;
        Assert.AreEqual(new string('t', 300) + "…", (string?)d["task"], "the task is clipped to 300 characters");
        Assert.AreEqual(new string('l', 300) + "…", (string?)d["latest"], "the latest is clipped to 300 characters");

        var all = JsonNode.Parse(await client.GetStringAsync("/runs?all=true"))!.AsArray();
        Assert.IsNotNull(Run(all, "run-c"), "with all, the finished one is listed too");
    }

    [TestMethod]
    public async Task Runs_HonoursTheLimit_AndClampsIt()
    {
        await StoreWithRunsAsync();
        using var client = Client();

        var one = JsonNode.Parse(await client.GetStringAsync("/runs?limit=1"))!.AsArray();
        Assert.HasCount(1, one, "limit=1 lists one run");
        var clamped = JsonNode.Parse(await client.GetStringAsync("/runs?limit=0"))!.AsArray();
        Assert.HasCount(1, clamped, "limit=0 is clamped up to one");
    }

    [TestMethod]
    public async Task TheEndpoints_RequireTheAccessToken()
    {
        await StoreWithRunsAsync();
        using var client = _factory.CreateClient(); // no bearer token

        using var list = await client.GetAsync("/runs");
        Assert.AreEqual(HttpStatusCode.Unauthorized, list.StatusCode);
        using var stop = await client.PostAsync("/runs/run-b/stop", null);
        Assert.AreEqual(HttpStatusCode.Unauthorized, stop.StatusCode);
    }

    [TestMethod]
    public async Task Stop_StopsAnActiveRun_SaysSoForAFinishedOne_AndRejectsWhatIsNotARun()
    {
        await StoreWithRunsAsync();
        using var client = Client();

        using var queued = await client.PostAsync("/runs/run-b/stop", null);
        Assert.AreEqual(HttpStatusCode.OK, queued.StatusCode);
        Assert.IsTrue((bool?)JsonNode.Parse(await queued.Content.ReadAsStringAsync())!["stopped"], "a queued run is stopped");

        using var finished = await client.PostAsync("/runs/run-c/stop", null);
        Assert.AreEqual(HttpStatusCode.OK, finished.StatusCode);
        Assert.IsFalse((bool?)JsonNode.Parse(await finished.Content.ReadAsStringAsync())!["stopped"], "a finished run stops nothing");

        using var notARun = await client.PostAsync("/runs/s1/stop", null);
        Assert.AreEqual(HttpStatusCode.NotFound, notARun.StatusCode);
        Assert.AreEqual("There is no background run 's1'.", (string?)JsonNode.Parse(await notARun.Content.ReadAsStringAsync())!["error"]);

        using var unknown = await client.PostAsync("/runs/nope/stop", null);
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.AreEqual("There is no background run 'nope'.", (string?)JsonNode.Parse(await unknown.Content.ReadAsStringAsync())!["error"]);
    }
}
