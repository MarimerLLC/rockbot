using System.Text.Json;
using Microsoft.Extensions.Options;
using RockBot.Agent.Notifications;
using RockBot.Host;
using RockBot.Tools;
using RockBot.Tools.Mcp;
using RockBot.UserProxy;

namespace RockBot.Agent.Tests.Notifications;

/// <summary>
/// #896: <c>notify_user</c> validates its arguments, takes the run's origin, session and label from
/// the gate context (never from the model), and tells the model what became of the notification.
/// </summary>
[TestClass]
public class NotifyUserToolTests
{
    private string _dir = null!;
    private CapturingPublisher _notifications = null!;
    private AgentHostOptions _options = null!;
    private NotifyUserExecutor _executor = null!;

    [TestInitialize]
    public void Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), "rockbot-notify-tool-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _notifications = new CapturingPublisher();
        _options = new AgentHostOptions();
        _executor = new NotifyUserExecutor(_notifications, NotificationTestHost.Clock(_dir, "America/Chicago"), Options.Create(_options));
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp */ }
    }

    private Task<ToolInvokeResponse> CallAsync(object args, string? session = null) =>
        _executor.ExecuteAsync(new ToolInvokeRequest
        {
            ToolCallId = "call-1",
            ToolName = NotificationToolRegistrar.ToolName,
            Arguments = JsonSerializer.Serialize(args),
            SessionId = session,
        }, default);

    // ── Arguments ───────────────────────────────────────────────────────────

    [TestMethod]
    public async Task Valid_PublishesAToolNotification()
    {
        var response = await CallAsync(new { title = "Build failed", message = "main is red", urgency = "HIGH", link = "https://ci.example.com/7" });

        Assert.IsFalse(response.IsError);
        var request = _notifications.Requests.Single();
        Assert.AreEqual("Build failed", request.Title);
        Assert.AreEqual("main is red", request.Body);
        Assert.AreEqual(UserNotificationKinds.Tool, request.Kind);
        Assert.AreEqual(UserNotificationUrgency.High, request.Urgency);
        Assert.AreEqual("https://ci.example.com/7", request.Link);
    }

    [TestMethod]
    public async Task UrgencyDefaultsToNormal()
    {
        await CallAsync(new { title = "T", message = "M" });
        Assert.AreEqual(UserNotificationUrgency.Normal, _notifications.Requests.Single().Urgency);
    }

    [TestMethod]
    [DataRow("{\"message\":\"M\"}", "title")]
    [DataRow("{\"title\":\"T\"}", "message")]
    [DataRow("{\"title\":\"T\",\"message\":\"M\",\"urgency\":\"urgent\"}", "urgency")]
    [DataRow("{\"title\":\"T\",\"message\":\"M\",\"link\":\"javascript:alert(1)\"}", "link")]
    [DataRow("{\"title\":\"T\",\"message\":\"M\",\"link\":\"ftp://example.com/x\"}", "link")]
    [DataRow("{\"title\":\"T\",\"message\":\"M\",\"link\":\"/relative\"}", "link")]
    [DataRow("not json", "Invalid arguments")]
    public async Task Invalid_IsAnError_AndSendsNothing(string json, string mentions)
    {
        var response = await _executor.ExecuteAsync(new ToolInvokeRequest
        {
            ToolCallId = "c", ToolName = NotificationToolRegistrar.ToolName, Arguments = json,
        }, default);

        Assert.IsTrue(response.IsError);
        StringAssert.Contains(response.Content, mentions);
        Assert.AreEqual(0, _notifications.Requests.Count);
    }

    [TestMethod]
    public async Task TooLong_IsAnError()
    {
        var title = await CallAsync(new { title = new string('x', NotifyUserExecutor.MaxTitleChars + 1), message = "M" });
        var message = await CallAsync(new { title = "T", message = new string('x', NotifyUserExecutor.MaxMessageChars + 1) });

        Assert.IsTrue(title.IsError);
        Assert.IsTrue(message.IsError);
        Assert.AreEqual(0, _notifications.Requests.Count);
    }

    // ── Provenance ──────────────────────────────────────────────────────────

    [TestMethod]
    public async Task ScheduledRun_IsLabelledByItsTask()
    {
        using (ActionGateContext.Set(ActionGateScope.ForScheduledTask with { SessionId = "patrol/inbox" }, new AllowAll()))
            await CallAsync(new { title = "T", message = "M" });

        var request = _notifications.Requests.Single();
        Assert.AreEqual("scheduled", request.RunOrigin);
        Assert.AreEqual("scheduled task inbox", request.Source);
        Assert.AreEqual("patrol/inbox", request.SessionId);
        Assert.IsFalse(request.FromUserConversation);
    }

    [TestMethod]
    public async Task SubagentOfAScheduledRun_KeepsItsLabel()
    {
        var parent = ActionGateScope.ForScheduledTask with { SessionId = "patrol/inbox" };
        using (ActionGateContext.Set(parent.ForSubagent(), new AllowAll()))
            await CallAsync(new { title = "T", message = "M" }, session: "subagent-123");

        Assert.AreEqual("scheduled task inbox", _notifications.Requests.Single().Source);
    }

    [TestMethod]
    public async Task WatchTurn_UsesTheRunLabel_AndItsSubagentsToo()
    {
        var watch = McpTaskResultHandler.GateScopeFor(new McpTaskResult
        {
            SessionId = "blazor-session",
            TaskId = "w-1",
            ServerName = "calendar",
            ToolName = "watch",
            Kind = McpTaskResult.KindResourceUpdated,
            ResourceUri = "calendar://today",
            RunOrigin = "user-turn",
        })! with { SessionId = "blazor-session" };

        using (ActionGateContext.Set(watch.ForSubagent(), new AllowAll()))
            await CallAsync(new { title = "T", message = "M" });

        var request = _notifications.Requests.Single();
        Assert.AreEqual("watch calendar/calendar://today", request.Source);
        Assert.AreEqual("subagent-of-user-turn", request.RunOrigin);
        Assert.IsTrue(request.FromUserConversation, "the watch was set up in that conversation");
        Assert.AreEqual("blazor-session", request.SessionId);
    }

    [TestMethod]
    public void WatchScope_WithoutAnOrigin_StillCarriesTheLabel()
    {
        var scope = McpTaskResultHandler.GateScopeFor(new McpTaskResult
        {
            SessionId = "s", TaskId = "w", ServerName = "mail", ToolName = "watch",
            Kind = McpTaskResult.KindWatchExpiring,
        });

        Assert.AreEqual(RunOrigin.Unknown, scope!.Origin);
        Assert.AreEqual("watch mail", scope.RunLabel);
    }

    [TestMethod]
    public void NonWatchResult_HasNoLabel() =>
        Assert.IsNull(McpTaskResultHandler.GateScopeFor(new McpTaskResult
        {
            SessionId = "s", TaskId = "t", ServerName = "mail", ToolName = "search",
            Kind = McpTaskResult.KindCompleted, RunOrigin = "scheduled",
        })!.RunLabel);

    [TestMethod]
    public async Task UserTurn_IsAConversation()
    {
        using (ActionGateContext.Set(ActionGateScope.ForUserMessage with { SessionId = "blazor-session" }, new AllowAll()))
            await CallAsync(new { title = "T", message = "M" });

        var request = _notifications.Requests.Single();
        Assert.AreEqual("user-turn", request.RunOrigin);
        Assert.AreEqual("a conversation", request.Source);
        Assert.IsTrue(request.FromUserConversation);
    }

    [TestMethod]
    public async Task NoScope_IsABackgroundRun()
    {
        await CallAsync(new { title = "T", message = "M" });

        var request = _notifications.Requests.Single();
        Assert.AreEqual("unknown", request.RunOrigin);
        Assert.AreEqual("a background run", request.Source);
        Assert.IsFalse(request.FromUserConversation);
    }

    // ── What the model is told ──────────────────────────────────────────────

    [TestMethod]
    public void Result_Sent() =>
        Assert.AreEqual("Sent to the user (ntfy).",
            _executor.Describe(new NotificationResult(NotificationOutcome.Sent, ["ntfy"])));

    [TestMethod]
    public void Result_RateLimited() =>
        Assert.AreEqual("Not sent: rate limit (10 per hour); the user was not notified. Put it in your reply or the session instead.",
            _executor.Describe(new NotificationResult(NotificationOutcome.RateLimited, [])));

    [TestMethod]
    public void Result_Duplicate_InTheUsersZone() =>
        // 20:02 UTC is 14:02 in Chicago (CST).
        Assert.AreEqual("Not sent: an identical notification went out at 14:02.",
            _executor.Describe(new NotificationResult(NotificationOutcome.Duplicate, [],
                FirstSentAt: new DateTimeOffset(2026, 12, 1, 20, 2, 0, TimeSpan.Zero))));

    [TestMethod]
    public void Result_QuietHours() =>
        Assert.AreEqual("Quiet hours: saved to the user's session instead.",
            _executor.Describe(new NotificationResult(NotificationOutcome.LandedInSession, [],
                LandedSession: "scheduled", Reason: LandingReason.QuietHours)));

    [TestMethod]
    public void Result_NoChannel() =>
        Assert.AreEqual("No notification channel is available: saved to the user's session instead.",
            _executor.Describe(new NotificationResult(NotificationOutcome.LandedInSession, [],
                LandedSession: "scheduled", Reason: LandingReason.NoChannel)));

    [TestMethod]
    public void Result_Lost() =>
        StringAssert.StartsWith(
            _executor.Describe(new NotificationResult(NotificationOutcome.LandedInSession, [], Reason: LandingReason.NoChannel)),
            "Not sent:");

    [TestMethod]
    public async Task Result_IsReturnedToTheModel()
    {
        _notifications.Next = new NotificationResult(NotificationOutcome.RateLimited, []);
        var response = await CallAsync(new { title = "T", message = "M" });

        Assert.IsFalse(response.IsError);
        StringAssert.StartsWith(response.Content, "Not sent: rate limit");
    }

    // ── The gate and the registry ───────────────────────────────────────────

    [TestMethod]
    public void NotifyUser_IsNotAConsequentialAction() =>
        Assert.IsFalse(ConsequentialActions.IsConsequential(NotificationToolRegistrar.ToolName,
            """{"title":"Build failed","message":"main is red","urgency":"high"}"""));

    [TestMethod]
    public async Task Registrar_RegistersOnlyWhenEnabled()
    {
        var registry = new ListRegistry();
        var off = new NotificationToolRegistrar(registry, _notifications, NotificationTestHost.Clock(_dir), Options.Create(_options),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<NotificationToolRegistrar>.Instance);
        await off.StartAsync(default);
        Assert.IsFalse(registry.GetTools().Any(t => t.Name == NotificationToolRegistrar.ToolName));

        _options.Notifications.Enabled = true;
        await off.StartAsync(default);
        var tool = registry.GetTools().Single(t => t.Name == NotificationToolRegistrar.ToolName);
        Assert.AreEqual(NotificationToolRegistrar.Source, tool.Source);
    }

    private sealed class CapturingPublisher : IUserNotificationPublisher
    {
        public List<NotificationRequest> Requests { get; } = [];
        public NotificationResult Next { get; set; } = new(NotificationOutcome.Sent, ["ntfy"]);

        public Task<NotificationResult> PublishAsync(NotificationRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(Next);
        }
    }

    private sealed class ListRegistry : IToolRegistry
    {
        private readonly List<ToolRegistration> _tools = [];
        public IReadOnlyList<ToolRegistration> GetTools() => [.. _tools];
        public IToolExecutor? GetExecutor(string toolName) => null;
        public void Register(ToolRegistration registration, IToolExecutor executor) => _tools.Add(registration);
        public bool Unregister(string toolName) => _tools.RemoveAll(t => t.Name == toolName) > 0;
    }

    private sealed class AllowAll : IConsequentialActionGate
    {
        public ValueTask<string?> CheckAsync(string toolName, string? arguments, ActionGateScope? scope,
            CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(null);
    }
}
