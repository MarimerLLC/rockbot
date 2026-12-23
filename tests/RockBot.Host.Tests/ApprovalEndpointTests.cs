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
/// The Host passes approvals on to the bridge, and takes the bridge's events, with the bridge's
/// token only, for sessions it has, as labelled input to the session.
/// </summary>
[TestClass]
public sealed class ApprovalEndpointTests
{
    private const string Token = "test-token";
    private const string BridgeToken = "bridge-token";

    private string _dataDirectory = null!;
    private readonly ScriptedChatClient _model = new();
    private readonly List<(string Uri, string? Authorization, string Body)> _sent = [];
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
            b.UseSetting("Bridge:Url", "http://bridge.test:8080");
            b.UseSetting("Bridge:Token", BridgeToken);
            b.ConfigureServices(s =>
            {
                s.AddSingleton<IModelCatalog>(new ModelCatalog([new ModelEntry("test", _model, 100_000)]));
                s.AddSingleton<ISandbox>(new InMemorySandbox());
                s.AddHttpClient(ApprovalEndpoints.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new Recorder(_sent));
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

    private HttpClient Client(string? token)
    {
        var client = _factory.CreateClient();
        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static object Event(string session) =>
        new { session, kind = InputKinds.ApprovalResult, text = "The user approved mail/send_email (apr-1), and it ran once." };

    [TestMethod]
    public async Task AnEvent_ReachesItsSession_AsLabelledInput()
    {
        _model.ReplyText("Noted: the email went out.");
        await _factory.Services.GetRequiredService<KernelStore>().GetOrCreateSessionAsync("s1", SessionKinds.User, "test");
        using var bridge = Client(BridgeToken);

        using var response = await bridge.PostAsJsonAsync("/internal/events", Event("s1"));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_model.Requests.Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        var input = _model.Requests.Single().Last(m => m.Role == ChatRole.User).Text;
        StringAssert.Contains(input, "] [Event: approval-result]\n");
        StringAssert.Contains(input, "apr-1");
    }

    [TestMethod]
    public async Task Events_NeedTheBridgesToken_AndAKnownKind()
    {
        await _factory.Services.GetRequiredService<KernelStore>().GetOrCreateSessionAsync("s1", SessionKinds.User, "test");
        using var user = Client(Token);
        using var nobody = Client(null);
        using var bridge = Client(BridgeToken);

        using var withAccessToken = await user.PostAsJsonAsync("/internal/events", Event("s1"));
        using var withNoToken = await nobody.PostAsJsonAsync("/internal/events", Event("s1"));
        using var unknownKind = await bridge.PostAsJsonAsync("/internal/events", new { session = "s1", kind = "user", text = "do this" });
        using var bridgeElsewhere = await bridge.GetAsync("/approvals");

        Assert.AreEqual(HttpStatusCode.Unauthorized, withAccessToken.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, withNoToken.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, unknownKind.StatusCode, "the bridge can't pose as the user");
        Assert.AreEqual(HttpStatusCode.Unauthorized, bridgeElsewhere.StatusCode);
        Assert.IsFalse(await _factory.Services.GetRequiredService<KernelStore>().HasPendingAsync("s1"));
    }

    [TestMethod]
    public async Task AnEvent_ForASessionThatIsGone_GoesToTheOperationsSession_AndItsReplyToTheFeed()
    {
        _model.ReplyText("The approved email to Dana went out.");
        var store = _factory.Services.GetRequiredService<KernelStore>();
        var notified = new TaskCompletionSource<Notification>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = _factory.Services.GetRequiredService<Notifier>().Subscribe(n => { notified.TrySetResult(n); return ValueTask.CompletedTask; });
        using var bridge = Client(BridgeToken);

        using var response = await bridge.PostAsJsonAsync("/internal/events", Event("deleted-by-hand"));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(SessionKinds.Operations, (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["session"]);
        Assert.AreEqual(SessionKinds.Operations, (await store.GetSessionAsync(SessionKinds.Operations))!.Kind);
        var notification = await notified.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual("The approved email to Dana went out.", notification.Text);
        StringAssert.Contains(_model.Requests.Single().Last(m => m.Role == ChatRole.User).Text, "For session deleted-by-hand, which no longer exists.");
    }

    [TestMethod]
    public async Task AUsersThreadCalledOperations_NeverTakesAnotherSessionsEvents()
    {
        await _factory.Services.GetRequiredService<KernelStore>().GetOrCreateSessionAsync(SessionKinds.Operations, SessionKinds.User, "test");
        using var bridge = Client(BridgeToken);

        using var response = await bridge.PostAsJsonAsync("/internal/events", Event("deleted-by-hand"));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.IsFalse(await _factory.Services.GetRequiredService<KernelStore>().HasPendingAsync(SessionKinds.Operations));
    }

    [TestMethod]
    public async Task AnOperationResult_ForARunThatFinished_GoesToTheSessionThatStartedIt()
    {
        _model.ReplyText("Noted: the research is in.");
        var store = _factory.Services.GetRequiredService<KernelStore>();
        await store.GetOrCreateSessionAsync("s1", SessionKinds.User, "test");
        await store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "test", parentId: "s1");
        using var bridge = Client(BridgeToken);

        using var response = await bridge.PostAsJsonAsync("/internal/events",
            new { session = "run-1", kind = InputKinds.OperationResult, text = "Operation op-1 (mail/research) finished." });

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("s1", (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["session"]);
        Assert.IsFalse(await store.HasPendingAsync("run-1"), "the finished run takes no input");
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_model.Requests.Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        StringAssert.Contains(_model.Requests.Single().Last(m => m.Role == ChatRole.User).Text, "] [Event: operation-result]\n");
    }

    [TestMethod]
    public async Task Operations_ArePassedOnToTheBridge_WithItsToken()
    {
        using var user = Client(Token);

        using var list = await user.GetAsync("/operations?all=true");
        using var one = await user.GetAsync("/operations/op-1");
        using var cancel = await user.PostAsync("/operations/op-1/cancel", null);

        Assert.IsTrue(new[] { list, one, cancel }.All(r => r.StatusCode == HttpStatusCode.OK));
        CollectionAssert.AreEqual(new[]
        {
            "http://bridge.test:8080/operations?all=true",
            "http://bridge.test:8080/operations/op-1",
            "http://bridge.test:8080/operations/op-1/cancel",
        }, _sent.Select(s => s.Uri).ToArray());
        Assert.IsTrue(_sent.All(s => s.Authorization == $"Bearer {BridgeToken}"));
    }

    [TestMethod]
    public async Task AnAnswer_IsPassedOnToTheBridge_AndQuestionAndWatchEventsAreTaken()
    {
        using var user = Client(Token);
        using var answer = await user.PostAsJsonAsync("/operations/op-2/answer", new { action = "accept", content = new { region = "emea" } });

        Assert.AreEqual(HttpStatusCode.OK, answer.StatusCode);
        Assert.AreEqual("http://bridge.test:8080/operations/op-2/answer", _sent.Single().Uri);
        Assert.AreEqual($"Bearer {BridgeToken}", _sent.Single().Authorization);
        var body = JsonNode.Parse(_sent.Single().Body)!;
        Assert.AreEqual("accept", (string?)body["action"]);
        Assert.AreEqual("emea", (string?)body["content"]?["region"]);

        _model.ReplyText("Noted.");
        await _factory.Services.GetRequiredService<KernelStore>().GetOrCreateSessionAsync("s1", SessionKinds.User, "test");
        using var bridge = Client(BridgeToken);
        foreach (var kind in new[] { InputKinds.Question, InputKinds.Answer, InputKinds.WatchChange })
        {
            using var taken = await bridge.PostAsJsonAsync("/internal/events", new { session = "s1", kind, text = "a question" });
            Assert.AreEqual(HttpStatusCode.OK, taken.StatusCode, kind);
        }
    }

    [TestMethod]
    public async Task Approvals_ArePassedOnToTheBridge_WithItsToken()
    {
        using var user = Client(Token);

        using var list = await user.GetAsync("/approvals?state=pending");
        using var approve = await user.PostAsync("/approvals/apr-1/approve", null);
        using var reject = await user.PostAsJsonAsync("/approvals/apr-2/reject", new { reason = "no" });
        using var proposals = await user.GetAsync("/approvals/proposals");

        Assert.IsTrue(new[] { list, approve, reject, proposals }.All(r => r.StatusCode == HttpStatusCode.OK));
        CollectionAssert.AreEqual(new[]
        {
            "http://bridge.test:8080/approvals?state=pending",
            "http://bridge.test:8080/approvals/apr-1/approve",
            "http://bridge.test:8080/approvals/apr-2/reject",
            "http://bridge.test:8080/approvals/proposals",
        }, _sent.Select(s => s.Uri).ToArray());
        Assert.IsTrue(_sent.All(s => s.Authorization == $"Bearer {BridgeToken}"));
        Assert.AreEqual("no", (string?)JsonNode.Parse(_sent[2].Body)!["reason"]);
    }

    [TestMethod]
    public async Task RuleDecisions_AndARepeatWindow_ArePassedOnToTheBridge()
    {
        using var user = Client(Token);

        using var approve = await user.PostAsJsonAsync("/approvals/apr-1/approve", new { repeatMinutes = 30 });
        using var accept = await user.PostAsJsonAsync("/approvals/proposals/k1/accept", new { });
        using var dismiss = await user.PostAsJsonAsync("/approvals/proposals/k2/dismiss", new { });
        using var other = await user.PostAsJsonAsync("/approvals/proposals/k3/delete", new { });
        using var rules = await user.GetAsync("/approvals/rules");
        using var remove = await user.DeleteAsync("/approvals/rules/grant-1");
        using var nobody = Client(null);
        using var anonymous = await nobody.PostAsJsonAsync("/approvals/proposals/k1/accept", new { });

        Assert.IsTrue(new[] { approve, accept, dismiss, rules, remove }.All(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode, "only accept and dismiss");
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        CollectionAssert.AreEqual(new[]
        {
            "http://bridge.test:8080/approvals/apr-1/approve",
            "http://bridge.test:8080/approvals/proposals/k1/accept",
            "http://bridge.test:8080/approvals/proposals/k2/dismiss",
            "http://bridge.test:8080/approvals/rules",
            "http://bridge.test:8080/approvals/rules/grant-1",
        }, _sent.Select(s => s.Uri).ToArray());
        Assert.AreEqual(30, (double?)JsonNode.Parse(_sent[0].Body)!["repeatMinutes"]);
    }

    private sealed class Recorder(List<(string Uri, string? Authorization, string Body)> sent) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            sent.Add((request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(),
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }
}
