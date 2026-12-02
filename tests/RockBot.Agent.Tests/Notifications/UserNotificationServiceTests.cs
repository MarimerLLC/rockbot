using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RockBot.Agent.Notifications;
using RockBot.Host;
using RockBot.Messaging;
using RockBot.UserProxy;

namespace RockBot.Agent.Tests.Notifications;

/// <summary>
/// #896: every notification passes dedupe, the rate limit (the model's only), quiet hours and
/// routing, is published stamped with its targets, and lands in a session when no sink delivers it.
/// </summary>
[TestClass]
public class UserNotificationServiceTests
{
    private const string Agent = "rockbot";

    private string _dir = null!;
    private FakeTime _time = null!;
    private RecordingPublisher _publisher = null!;
    private FakeSinkDirectory _sinks = null!;
    private AgentHostOptions _options = null!;
    private UserNotificationService _service = null!;

    [TestInitialize]
    public void Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), "rockbot-notify-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _time = new FakeTime(new DateTimeOffset(2026, 12, 1, 14, 0, 0, TimeSpan.Zero));
        _publisher = new RecordingPublisher();
        _sinks = new FakeSinkDirectory();
        _options = new AgentHostOptions();
        _service = NewService();
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp */ }
    }

    private UserNotificationService NewService() =>
        new(_publisher, new NullSubscriber(), new AgentIdentity(Agent), _sinks,
            NotificationTestHost.Clock(_dir), Options.Create(_options),
            NullLogger<UserNotificationService>.Instance, conversationMemory: null, time: _time);

    private static NotificationRequest Tool(string title = "Build failed", string body = "main is red",
        string urgency = UserNotificationUrgency.Normal, bool conversation = false, string? session = "patrol/nightly") =>
        new()
        {
            Title = title,
            Body = body,
            Urgency = urgency,
            Kind = UserNotificationKinds.Tool,
            RunOrigin = conversation ? "user-turn" : "scheduled",
            Source = "scheduled task nightly",
            SessionId = session,
            FromUserConversation = conversation,
        };

    private IReadOnlyList<UserNotification> Notifications => _publisher.PayloadsOn<UserNotification>(UserProxyTopics.Notification + ".");
    private IReadOnlyList<AgentReply> Landed => _publisher.PayloadsOn<AgentReply>(UserProxyTopics.UserResponse + ".");

    // ── Publishing ──────────────────────────────────────────────────────────

    [TestMethod]
    public async Task Sent_IsPublishedOnTheAgentsTopic_WithItsTargets()
    {
        var result = await _service.PublishAsync(Tool(), default);

        Assert.AreEqual(NotificationOutcome.Sent, result.Outcome);
        CollectionAssert.AreEqual(new[] { "ntfy" }, result.Targets.ToArray());
        var (topic, envelope) = _publisher.Published.Single();
        Assert.AreEqual($"{UserProxyTopics.Notification}.{Agent}", topic);
        var notification = envelope.GetPayload<UserNotification>()!;
        CollectionAssert.AreEqual(new[] { "ntfy" }, notification.Targets.ToArray());
        Assert.AreEqual("Build failed", notification.Title);
        Assert.AreEqual(UserNotificationKinds.Tool, notification.Kind);
        Assert.AreEqual("scheduled", notification.RunOrigin);
        Assert.AreEqual("scheduled task nightly", notification.Source);
        Assert.AreEqual(result.NotificationId, notification.NotificationId);
    }

    // ── Dedupe ──────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task Duplicate_WithinTheWindow_IsNotSent_AndSaysWhenTheFirstWent()
    {
        await _service.PublishAsync(Tool(), default);
        _time.Advance(TimeSpan.FromMinutes(10));

        var again = await _service.PublishAsync(Tool(title: "  build FAILED ", body: "main   is red"), default);

        Assert.AreEqual(NotificationOutcome.Duplicate, again.Outcome);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 1, 14, 0, 0, TimeSpan.Zero), again.FirstSentAt);
        Assert.AreEqual(1, Notifications.Count);
    }

    [TestMethod]
    public async Task Duplicate_AfterTheWindow_IsSentAgain()
    {
        await _service.PublishAsync(Tool(), default);
        _time.Advance(TimeSpan.FromMinutes(61));

        Assert.AreEqual(NotificationOutcome.Sent, (await _service.PublishAsync(Tool(), default)).Outcome);
        Assert.AreEqual(2, Notifications.Count);
    }

    [TestMethod]
    public async Task Dedupe_SpansKinds()
    {
        await _service.PublishAsync(Tool() with { Kind = UserNotificationKinds.Approval }, default);
        Assert.AreEqual(NotificationOutcome.Duplicate, (await _service.PublishAsync(Tool(), default)).Outcome);
    }

    // ── Rate limit ──────────────────────────────────────────────────────────

    [TestMethod]
    public async Task RateLimit_AllowsABurst_ThenRefillsOverTime()
    {
        _options.Notifications.Burst = 3;
        _options.Notifications.MaxPerHour = 10;

        for (var i = 0; i < 3; i++)
            Assert.AreEqual(NotificationOutcome.Sent, (await _service.PublishAsync(Tool(title: $"T{i}"), default)).Outcome);
        Assert.AreEqual(NotificationOutcome.RateLimited, (await _service.PublishAsync(Tool(title: "T3"), default)).Outcome);

        // One token every six minutes at 10 per hour.
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.AreEqual(NotificationOutcome.RateLimited, (await _service.PublishAsync(Tool(title: "T4"), default)).Outcome);
        _time.Advance(TimeSpan.FromMinutes(1.5));
        Assert.AreEqual(NotificationOutcome.Sent, (await _service.PublishAsync(Tool(title: "T5"), default)).Outcome);
        Assert.AreEqual(4, Notifications.Count, "a rate-limited notification is neither sent nor landed");
        Assert.AreEqual(0, Landed.Count);
    }

    [TestMethod]
    public async Task RateLimit_AppliesToTheToolOnly()
    {
        _options.Notifications.Burst = 1;
        await _service.PublishAsync(Tool(title: "T0"), default);

        var approval = await _service.PublishAsync(Tool(title: "A") with { Kind = UserNotificationKinds.Approval }, default);
        Assert.AreEqual(NotificationOutcome.Sent, approval.Outcome);
        Assert.AreEqual(NotificationOutcome.RateLimited, (await _service.PublishAsync(Tool(title: "T1"), default)).Outcome);
    }

    [TestMethod]
    public async Task RateLimited_DoesNotCountForDedupe()
    {
        _options.Notifications.Burst = 1;
        await _service.PublishAsync(Tool(title: "T0"), default);
        Assert.AreEqual(NotificationOutcome.RateLimited, (await _service.PublishAsync(Tool(title: "T1"), default)).Outcome);

        _time.Advance(TimeSpan.FromMinutes(7));
        Assert.AreEqual(NotificationOutcome.Sent, (await _service.PublishAsync(Tool(title: "T1"), default)).Outcome);
    }

    // ── Quiet hours ─────────────────────────────────────────────────────────

    [TestMethod]
    public async Task QuietHours_NormalLands_HighIsSent()
    {
        _options.Notifications.QuietHoursStart = "13:00";
        _options.Notifications.QuietHoursEnd = "15:00";

        var normal = await _service.PublishAsync(Tool(title: "Normal"), default);
        Assert.AreEqual(NotificationOutcome.LandedInSession, normal.Outcome);
        Assert.AreEqual(LandingReason.QuietHours, normal.Reason);
        Assert.AreEqual(WellKnownSessions.Scheduled, normal.LandedSession);

        var high = await _service.PublishAsync(Tool(title: "High", urgency: UserNotificationUrgency.High), default);
        Assert.AreEqual(NotificationOutcome.Sent, high.Outcome);

        Assert.AreEqual("High", Notifications.Single().Title);
        StringAssert.Contains(Landed.Single().Content, "Normal");
    }

    [TestMethod]
    public async Task QuietHours_FallBackToTheLegacyApprovalPushOnes()
    {
        _options.ConsequentialActionGate.Push.QuietHoursStart = "13:00";
        _options.ConsequentialActionGate.Push.QuietHoursEnd = "15:00";

        Assert.AreEqual(NotificationOutcome.LandedInSession, (await _service.PublishAsync(Tool(), default)).Outcome);
    }

    // ── Routing ─────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task RouteFirst_PicksTheFirstAvailableSink()
    {
        _options.Notifications.Route = ["discord", "ntfy"];
        Assert.AreEqual("ntfy", (await _service.PublishAsync(Tool(title: "1"), default)).Targets.Single());

        _sinks.Available.Add("discord");
        Assert.AreEqual("discord", (await _service.PublishAsync(Tool(title: "2"), default)).Targets.Single());
    }

    [TestMethod]
    public async Task RouteAll_TargetsEveryAvailableSink()
    {
        _options.Notifications.Route = ["discord", "ntfy", "whatsapp"];
        _options.Notifications.RouteMode = "all";
        _sinks.Available.Add("discord");

        var result = await _service.PublishAsync(Tool(), default);
        CollectionAssert.AreEqual(new[] { "discord", "ntfy" }, result.Targets.ToArray());
        CollectionAssert.AreEqual(new[] { "discord", "ntfy" }, Notifications.Single().Targets.ToArray());
    }

    [TestMethod]
    public async Task NoSinkAvailable_Lands()
    {
        _sinks.Available.Clear();

        var result = await _service.PublishAsync(Tool(), default);

        Assert.AreEqual(NotificationOutcome.LandedInSession, result.Outcome);
        Assert.AreEqual(LandingReason.NoChannel, result.Reason);
        Assert.AreEqual(0, Notifications.Count);
        var reply = Landed.Single();
        Assert.AreEqual(WellKnownSessions.Scheduled, reply.SessionId);
        StringAssert.Contains(reply.Content, "Build failed");
        StringAssert.Contains(reply.Content, "main is red");
        StringAssert.Contains(reply.Content, "scheduled task nightly");
    }

    [TestMethod]
    public async Task NoSinkAvailable_FromAConversation_LandsInThatConversation()
    {
        _sinks.Available.Clear();

        var result = await _service.PublishAsync(Tool(conversation: true, session: "blazor-session"), default);

        Assert.AreEqual("blazor-session", result.LandedSession);
        Assert.AreEqual("blazor-session", Landed.Single().SessionId);
    }

    [TestMethod]
    public async Task NoSinkAvailable_ForAnApproval_IsNotLanded()
    {
        _sinks.Available.Clear();

        var result = await _service.PublishAsync(Tool() with { Kind = UserNotificationKinds.Approval }, default);

        Assert.AreEqual(NotificationOutcome.NotSent, result.Outcome);
        Assert.AreEqual(0, _publisher.Published.Count, "every frontend already lists the waiting action");
    }

    // ── Receipts ────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task DeliveredReceipt_Settles_WithoutLanding()
    {
        var result = await _service.PublishAsync(Tool(), default);
        await ReceiptAsync(result.NotificationId!, "ntfy", delivered: true);

        _time.Advance(TimeSpan.FromMinutes(5));
        await _service.SweepAsync(default);
        Assert.AreEqual(0, Landed.Count);
    }

    [TestMethod]
    public async Task FailedReceipt_Lands()
    {
        var result = await _service.PublishAsync(Tool(), default);
        await ReceiptAsync(result.NotificationId!, "ntfy", delivered: false);

        Assert.AreEqual(WellKnownSessions.Scheduled, Landed.Single().SessionId);
        _time.Advance(TimeSpan.FromMinutes(5));
        await _service.SweepAsync(default);
        Assert.AreEqual(1, Landed.Count, "landed once");
    }

    [TestMethod]
    public async Task FailedReceipt_FromOneOfTwoTargets_WaitsForTheOther()
    {
        _options.Notifications.Route = ["discord", "ntfy"];
        _options.Notifications.RouteMode = "all";
        _sinks.Available.Add("discord");
        var result = await _service.PublishAsync(Tool(), default);

        await ReceiptAsync(result.NotificationId!, "discord", delivered: false);
        Assert.AreEqual(0, Landed.Count);
        await ReceiptAsync(result.NotificationId!, "ntfy", delivered: true);
        _time.Advance(TimeSpan.FromMinutes(5));
        await _service.SweepAsync(default);
        Assert.AreEqual(0, Landed.Count);
    }

    [TestMethod]
    public async Task NoReceipt_InTime_Lands()
    {
        await _service.PublishAsync(Tool(), default);

        _time.Advance(TimeSpan.FromSeconds(59));
        await _service.SweepAsync(default);
        Assert.AreEqual(0, Landed.Count);

        _time.Advance(TimeSpan.FromSeconds(2));
        await _service.SweepAsync(default);
        Assert.AreEqual(1, Landed.Count);
    }

    [TestMethod]
    public async Task FailedReceipt_ForAnApproval_IsNotLanded()
    {
        var result = await _service.PublishAsync(Tool() with { Kind = UserNotificationKinds.Approval }, default);
        await ReceiptAsync(result.NotificationId!, "ntfy", delivered: false);

        Assert.AreEqual(0, Landed.Count);
    }

    [TestMethod]
    public async Task PublishFailure_Lands()
    {
        _publisher.Fail = true;
        var result = await _service.PublishAsync(Tool(), default);

        Assert.AreEqual(NotificationOutcome.LandedInSession, result.Outcome);
        Assert.IsNull(result.LandedSession, "the broker is down for the reply too");
    }

    private Task ReceiptAsync(string id, string sink, bool delivered) =>
        _service.HandleReceiptAsync(new UserNotificationReceipt
        {
            NotificationId = id,
            Sink = sink,
            Delivered = delivered,
            Error = delivered ? null : "HTTP 403",
        }.ToEnvelope<UserNotificationReceipt>(source: sink), default);
}
