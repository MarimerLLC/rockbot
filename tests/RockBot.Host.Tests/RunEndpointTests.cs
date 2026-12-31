using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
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
/// The Host's background-run endpoints for the web UI's Operations panel and the CLI: <c>GET /runs</c>
/// lists every run, whoever started it, <c>POST /runs/{id}/stop</c> stops one — a stop the user made,
/// so the run's parent hears of it — and <c>POST /runs/{id}/messages</c> sends one a message. An id
/// that is not a run's is a 404; a finished run stops nothing and runs again on a message.
/// </summary>
[TestClass]
public sealed class RunEndpointTests
{
    private const string Token = "test-token";

    private WebApplicationFactory<Program> _factory = null!;
    private readonly List<WebApplicationFactory<Program>> _factories = [];
    private readonly List<string> _directories = [];

    [TestInitialize]
    public void Init() => _factory = New();

    [TestCleanup]
    public void Cleanup()
    {
        foreach (var factory in _factories)
            factory.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var directory in _directories)
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
    }

    /// <summary>A host on a directory of its own, with the settings and the services a case needs
    /// of its own; every one it makes is disposed with the test's.</summary>
    private WebApplicationFactory<Program> New(
        Action<IWebHostBuilder>? settings = null, Action<IServiceCollection>? services = null)
    {
        var directory = Path.Combine(Path.GetTempPath(), "rockbot-host-tests", Guid.NewGuid().ToString("N"));
        _directories.Add(directory);
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Host:AccessToken", Token);
            b.UseSetting("Kernel:DataDirectory", directory);
            b.UseSetting("Kernel:DefaultModel", "test");
            b.UseSetting("Kernel:AutoTitles", "false"); // its calls would take the scripted steps
            b.UseSetting("Sandbox:Url", "http://127.0.0.1:9/");
            b.UseSetting("Sandbox:Token", "unused");
            settings?.Invoke(b);
            b.ConfigureServices(s =>
            {
                s.AddSingleton<IModelCatalog>(new ModelCatalog([new ModelEntry("test", new ScriptedChatClient(), 100_000)]));
                s.AddSingleton<ISandbox>(new InMemorySandbox());
                services?.Invoke(s); // last, so a case's own model or services win
            });
        });
        _factories.Add(factory);
        return factory;
    }

    private HttpClient Client(WebApplicationFactory<Program>? factory = null)
    {
        var client = (factory ?? _factory).CreateClient();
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
        using var message = await client.PostAsync("/runs/run-b/messages", null);
        Assert.AreEqual(HttpStatusCode.Unauthorized, message.StatusCode);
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

    // ── Messaging a run ────────────────────────────────────────────────────

    [TestMethod]
    public async Task Message_SaysWhatEachStateOfTheRunDoesWithIt()
    {
        await StoreWithRunsAsync();
        using var client = Client();

        Assert.AreEqual("working", await SendAsync(client, "run-a", "more instructions"), "the working one takes it in its turn");
        Assert.AreEqual("queued", await SendAsync(client, "run-b", "and this"), "the queued one takes it when it starts");
        Assert.AreEqual("restarted", await SendAsync(client, "run-c", "again"), "the finished one runs again on its history");
    }

    [TestMethod]
    public async Task Message_RejectsWhatIsNotARun_TheWayTheStopDoes()
    {
        await StoreWithRunsAsync();
        using var client = Client();

        foreach (var id in new[] { "s1", "nope" })
        {
            using var response = await client.PostAsJsonAsync($"/runs/{id}/messages", new { message = "hello" });
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode, $"{id} is not a run");
            Assert.AreEqual($"There is no background run '{id}'.", (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]);
        }
    }

    [TestMethod]
    public async Task Message_NeedsAMessage()
    {
        await StoreWithRunsAsync();
        using var client = Client();

        foreach (var body in new object?[] { null, new { message = "" }, new { message = "   " } })
        {
            using var response = await MessageAsync(client, "run-b", body);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, "a missing or blank message is refused");
            Assert.AreEqual("A message is needed.", (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]);
        }
    }

    [TestMethod]
    public async Task Message_IsRefusedWhileTheRunIsStopping()
    {
        var release = new TaskCompletionSource();
        var held = new ScriptedChatClient { Before = () => release.Task }.ReplyText("never answers");
        using var factory = New(services: s =>
            s.AddSingleton<IModelCatalog>(new ModelCatalog([new ModelEntry("test", held, 100_000)])));
        var store = factory.Services.GetRequiredService<KernelStore>();
        var runner = factory.Services.GetRequiredService<SessionRunner>();
        await store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "test", "s1");
        await runner.SubmitAsync("run-1", InputKinds.Task, "task", CancellationToken.None);
        await UntilAsync(() => held.Requests.Count > 0, "the run is in its model call");

        var stop = runner.StopRunAsync("run-1", byUser: true); // the stop is marked before it is waited on
        await UntilAsync(() => runner.IsStopping("run-1"));
        try
        {
            using var response = await MessageAsync(Client(factory), "run-1", new { message = "one more thing" });
            Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
            StringAssert.Contains((string?)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]!, "is still stopping");
        }
        finally
        {
            release.SetResult(); // a failure above must not leave the host waiting for the run
        }
        await stop.WaitAsync(TimeSpan.FromSeconds(60));
    }

    [TestMethod]
    public async Task Message_IsRefusedWhenTooManyRunsWouldWait()
    {
        using var factory = New(b =>
        {
            b.UseSetting("Kernel:MaxConcurrentBackgroundRuns", "1");
            b.UseSetting("Kernel:MaxWaitingBackgroundRuns", "1");
        });
        var store = factory.Services.GetRequiredService<KernelStore>();
        var slots = factory.Services.GetRequiredService<BackgroundSlots>();
        await store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "test"); // finished: a message would start it again
        var held = slots.AcquireAsync("held", CancellationToken.None); // the only slot, held outside the runner
        using var cancel = new CancellationTokenSource();
        var waiting = slots.AcquireAsync("held", cancel.Token); // and one waiting for it
        await UntilAsync(() => slots.Waiting == 1);

        using var response = await MessageAsync(Client(factory), "run-1", new { message = "again" });

        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        StringAssert.Contains((string?)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]!, "already waiting for a slot");
        Assert.IsFalse(await store.HasPendingAsync("run-1"), "a refused message is not queued");
        cancel.Cancel();
        try
        {
            await waiting;
        }
        catch (OperationCanceledException)
        {
        }
        slots.Release("held");
        await held;
    }

    private static async Task<HttpResponseMessage> MessageAsync(HttpClient client, string id, object? body) =>
        await client.PostAsJsonAsync($"/runs/{Uri.EscapeDataString(id)}/messages", body ?? new { });

    /// <summary>The state a sent message came back with.</summary>
    private static async Task<string> SendAsync(HttpClient client, string id, string message)
    {
        using var response = await MessageAsync(client, id, new { message });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var state = (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["state"];
        return state ?? throw new InvalidOperationException("The Host answered no state.");
    }

    private static async Task UntilAsync(Func<bool> condition, string? because = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (!condition())
        {
            try
            {
                await Task.Delay(20, timeout.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException(because ?? "The condition never came true.");
            }
        }
    }
}
