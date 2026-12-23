using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using RockBot.Kernel;
using RockBot.Kernel.Mcp;
using RockBot.Kernel.Store;
using RockBot.Kernel.Tests;
using RockBot.Kernel.Workspace;

namespace RockBot.Host.Tests;

/// <summary>
/// Inbound A2A at the Host: a request starts (or continues) the caller's own <c>a2a</c> session,
/// never a user's, and the run's reply goes back to the caller, or to the feed when it no longer waits.
/// </summary>
[TestClass]
public sealed class A2ARequestTests
{
    private const string BridgeToken = "bridge-token";

    private string _dataDirectory = null!;
    private readonly ScriptedChatClient _model = new();
    private readonly RecordingReplies _replies = new();
    private WebApplicationFactory<Program> _factory = null!;

    [TestInitialize]
    public void Init()
    {
        _dataDirectory = Path.Combine(Path.GetTempPath(), "rockbot-host-tests", Guid.NewGuid().ToString("N"));
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Host:AccessToken", "test-token");
            b.UseSetting("Kernel:DataDirectory", _dataDirectory);
            b.UseSetting("Kernel:DefaultModel", "test");
            b.UseSetting("Kernel:AutoTitles", "false"); // its calls would take the scripted steps
            b.UseSetting("Sandbox:Url", "http://127.0.0.1:9/");
            b.UseSetting("Sandbox:Token", "unused");
            b.UseSetting("Bridge:Url", "http://bridge.test:8080");
            b.UseSetting("Bridge:Token", BridgeToken);
            b.ConfigureServices(s =>
            {
                s.AddSingleton<IModelCatalog>(new ModelCatalog([new ModelEntry("test", _model, 100_000)]));
                s.AddSingleton<ISandbox>(new InMemorySandbox());
                s.AddSingleton(new A2AInbound(_replies));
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

    private HttpClient Bridge()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", BridgeToken);
        return client;
    }

    private static object Request(string session) =>
        new { session, kind = InputKinds.A2ARequest, text = "A2A agent \"peer\" asks you. Its words follow: \"What is 6 x 7?\"" };

    [TestMethod]
    public async Task ARequest_StartsTheCallersA2ASession_AndTheReplyGoesBackToIt()
    {
        _model.ReplyText("42.");
        using var bridge = Bridge();

        using var response = await bridge.PostAsJsonAsync("/internal/events", Request("a2a-peer-abc"));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var reply = await _replies.Next.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(("a2a-peer-abc", "completed", "42."), reply);
        Assert.AreEqual(SessionKinds.A2A, (await _factory.Services.GetRequiredService<KernelStore>().GetSessionAsync("a2a-peer-abc"))!.Kind);
        StringAssert.Contains(_model.Requests.Single().Last(m => m.Role == ChatRole.User).Text, "[Event: a2a-request]");
    }

    [TestMethod]
    public async Task ARequest_NeverLandsInAUsersSession()
    {
        var store = _factory.Services.GetRequiredService<KernelStore>();
        await store.GetOrCreateSessionAsync("s1", SessionKinds.User, "test");
        await store.GetOrCreateSessionAsync("a2a-mine", SessionKinds.User, "test");
        using var bridge = Bridge();

        using var named = await bridge.PostAsJsonAsync("/internal/events", Request("s1"));
        using var lookalike = await bridge.PostAsJsonAsync("/internal/events", Request("a2a-mine"));

        Assert.AreEqual(HttpStatusCode.Conflict, named.StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, lookalike.StatusCode);
        Assert.IsFalse(await store.HasPendingAsync("s1"));
        Assert.IsFalse(await store.HasPendingAsync("a2a-mine"));
    }

    [TestMethod]
    public async Task AReplyNobodyWaitsFor_GoesToTheFeed()
    {
        _model.ReplyText("42, but late.");
        _replies.Waiting = false;
        var notified = new TaskCompletionSource<Notification>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = _factory.Services.GetRequiredService<Notifier>().Subscribe(n => { notified.TrySetResult(n); return ValueTask.CompletedTask; });
        using var bridge = Bridge();

        await bridge.PostAsJsonAsync("/internal/events", Request("a2a-peer-late"));

        Assert.AreEqual("42, but late.", (await notified.Task.WaitAsync(TimeSpan.FromSeconds(10))).Text);
    }

    private sealed class RecordingReplies : IA2AReplies
    {
        public bool Waiting { get; set; } = true;

        public TaskCompletionSource<(string, string, string)> Next { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> ReplyAsync(string session, string state, string text, CancellationToken ct)
        {
            Next.TrySetResult((session, state, text));
            return Task.FromResult(Waiting);
        }
    }
}
