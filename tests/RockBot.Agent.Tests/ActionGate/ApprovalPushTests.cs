using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RockBot.Agent.ActionGate;
using RockBot.Host;
using RockBot.UserProxy;

namespace RockBot.Agent.Tests.ActionGate;

/// <summary>
/// #881: new pending actions from runs no user started reach the user's phone as one ntfy message
/// per burst, carrying the deterministic summary (or only its shape), the source, the expiry and a
/// link; never the arguments. Quiet hours hold a message; a reminder goes out once before expiry.
/// </summary>
[TestClass]
public class ApprovalPushTests
{
    private const string InvokeArgs =
        """{"server_name":"calendar","tool_name":"create_event","arguments":{"title":"Lunch with Ana","start":"2026-11-29T12:00"}}""";

    private string _dir = null!;
    private PushClock _clock = null!;
    private PendingActionStore _store = null!;
    private FakePushSender _sender = null!;
    private ApprovalPushOptions _push = null!;
    private ApprovalPushService _service = null!;

    [TestInitialize]
    public void Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), "rockbot-push-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _clock = new PushClock(new DateTimeOffset(2026, 11, 28, 9, 0, 0, TimeSpan.Zero));
        _store = new PendingActionStore(Path.Combine(_dir, "pending.json"), NullLogger.Instance, _clock);
        _sender = new FakePushSender();
        _push = new ApprovalPushOptions
        {
            Enabled = true,
            Topic = "rockbot-approvals",
            LinkUrl = "https://rockbot.example.com/",
        };
        _service = NewService(_store, _sender, _push, _dir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp */ }
    }

    internal static ApprovalPushService NewService(PendingActionStore store, IApprovalPushSender sender,
        ApprovalPushOptions push, string profileDir, string timezone = "UTC")
    {
        var options = new AgentHostOptions();
        options.ConsequentialActionGate.Push = push;
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Agent:Timezone"] = timezone })
            .Build();
        var clock = new AgentClock(config, Options.Create(new AgentProfileOptions { BasePath = profileDir }),
            NullLogger<AgentClock>.Instance);
        return new ApprovalPushService(store, sender, clock, Options.Create(options), NullLogger<ApprovalPushService>.Instance);
    }

    // ── Sending ─────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task ScheduledAction_IsSentOnce_AfterTheBatchWindow()
    {
        var action = await QueueAsync(origin: "scheduled", run: "patrol/morning-check");

        _clock.Advance(TimeSpan.FromSeconds(30));
        await _service.TickAsync(default);
        Assert.AreEqual(0, _sender.Sent.Count, "the window is still open for more actions");

        _clock.Advance(TimeSpan.FromSeconds(30));
        await _service.TickAsync(default);
        var message = _sender.Sent.Single();
        Assert.AreEqual("RockBot needs your approval", message.Title);
        StringAssert.Contains(message.Body, action.Summary);
        StringAssert.Contains(message.Body, "From scheduled task morning-check.");
        StringAssert.Contains(message.Body, "Expires Sun at 09:00 if nobody decides.");
        Assert.AreEqual("https://rockbot.example.com/?approvals=1", message.ClickUrl);

        _clock.Advance(TimeSpan.FromMinutes(5));
        await _service.TickAsync(default);
        Assert.AreEqual(1, _sender.Sent.Count, "sent once");
    }

    [TestMethod]
    public async Task ABurst_SendsOneMessage_ListingEveryAction()
    {
        await QueueAsync(origin: "scheduled", run: "patrol/inbox", title: "One");
        _clock.Advance(TimeSpan.FromSeconds(20));
        await QueueAsync(origin: "scheduled", run: "patrol/inbox", title: "Two");
        _clock.Advance(TimeSpan.FromSeconds(20));
        await QueueAsync(origin: "a2a", run: "a2a-1", title: "Three");

        _clock.Advance(TimeSpan.FromSeconds(20));
        await _service.TickAsync(default);

        var message = _sender.Sent.Single();
        Assert.AreEqual("RockBot: 3 actions need your approval", message.Title);
        StringAssert.Contains(message.Body, "title=One");
        StringAssert.Contains(message.Body, "title=Two");
        StringAssert.Contains(message.Body, "title=Three, start=2026-11-29T12:00 (another agent's request)");
        StringAssert.Contains(message.Body, "title=One, start=2026-11-29T12:00 (scheduled task inbox)");
        StringAssert.Contains(message.Body, "The first expires");
    }

    [TestMethod]
    public async Task ALargeBurst_ListsFive_AndCountsTheRest()
    {
        for (var i = 0; i < 7; i++)
            await QueueAsync(title: $"Item {i}");

        _clock.Advance(TimeSpan.FromMinutes(1));
        await _service.TickAsync(default);

        var message = _sender.Sent.Single();
        Assert.AreEqual("RockBot: 7 actions need your approval", message.Title);
        Assert.AreEqual(ApprovalPushService.MaxListedActions, message.Body.Split('\n').Count(l => l.StartsWith('•')));
        StringAssert.Contains(message.Body, "…and 2 more.");
    }

    [TestMethod]
    public async Task AnActionDecidedBeforeTheWindowCloses_IsNotSent()
    {
        var action = await QueueAsync();
        await _store.TryClaimAsync(action.Id, PendingActionState.Rejected, "blazor-user", "blazor-session", null, default);

        _clock.Advance(TimeSpan.FromMinutes(1));
        await _service.TickAsync(default);

        Assert.AreEqual(0, _sender.Sent.Count);
    }

    [TestMethod]
    public async Task TheMessage_NeverCarriesTheArguments()
    {
        await QueueAsync();
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _service.TickAsync(default);

        var body = _sender.Sent.Single().Body;
        Assert.IsFalse(body.Contains("server_name", StringComparison.Ordinal), "not the raw call");
        Assert.IsFalse(body.Contains('{'), "no JSON");
    }

    [TestMethod]
    public async Task ShapeDetail_LeavesTheValuesOut()
    {
        _push.Detail = "shape";
        await QueueAsync(title: "Lunch with Ana");
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _service.TickAsync(default);

        var body = _sender.Sent.Single().Body;
        StringAssert.Contains(body, "create_event on calendar (title, start)");
        Assert.IsFalse(body.Contains("Lunch with Ana", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task NoLinkUrl_SendsNoLink()
    {
        _push.LinkUrl = null;
        await QueueAsync();
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _service.TickAsync(default);

        Assert.IsNull(_sender.Sent.Single().ClickUrl);
    }

    // ── What pushes ─────────────────────────────────────────────────────────

    [TestMethod]
    public async Task Disabled_SendsNothing()
    {
        _push.Enabled = false;
        await QueueAsync();
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _service.TickAsync(default);

        Assert.AreEqual(0, _sender.Sent.Count);
    }

    [TestMethod]
    public async Task NoTopic_SendsNothing()
    {
        _push.Topic = " ";
        await QueueAsync();
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _service.TickAsync(default);

        Assert.AreEqual(0, _sender.Sent.Count);
    }

    [TestMethod]
    public async Task ChatApprovals_DontPushByDefault()
    {
        await QueueAsync(origin: "user-turn", run: "blazor-session");
        await QueueAsync(origin: "subagent-of-user-turn", run: "blazor-session", title: "Sub");
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _service.TickAsync(default);

        Assert.AreEqual(0, _sender.Sent.Count, "the user is in that conversation");
    }

    [TestMethod]
    public async Task ConfiguredOrigins_ReplaceTheDefaults()
    {
        _push.Origins = ["user-turn"];
        await QueueAsync(origin: "user-turn", run: "blazor-session", title: "Chat");
        await QueueAsync(origin: "scheduled", title: "Patrol");
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _service.TickAsync(default);

        var body = _sender.Sent.Single().Body;
        StringAssert.Contains(body, "title=Chat");
        Assert.IsFalse(body.Contains("title=Patrol", StringComparison.Ordinal));
    }

    // ── Quiet hours ─────────────────────────────────────────────────────────

    [TestMethod]
    public async Task QuietHours_HoldTheMessage_UntilTheyEnd()
    {
        _push.QuietHoursStart = "22:00";
        _push.QuietHoursEnd = "07:00";
        _clock.Set(new DateTimeOffset(2026, 11, 28, 23, 0, 0, TimeSpan.Zero));
        await QueueAsync();

        _clock.Advance(TimeSpan.FromMinutes(5));
        await _service.TickAsync(default);
        _clock.Set(new DateTimeOffset(2026, 11, 29, 6, 59, 0, TimeSpan.Zero));
        await _service.TickAsync(default);
        Assert.AreEqual(0, _sender.Sent.Count, "quiet hours");

        _clock.Set(new DateTimeOffset(2026, 11, 29, 7, 0, 0, TimeSpan.Zero));
        await _service.TickAsync(default);
        Assert.AreEqual(1, _sender.Sent.Count, "sent when quiet hours end");
    }

    [TestMethod]
    public async Task QuietHours_AnActionDecidedOvernight_IsNotSentInTheMorning()
    {
        _push.QuietHoursStart = "22:00";
        _push.QuietHoursEnd = "07:00";
        _clock.Set(new DateTimeOffset(2026, 11, 28, 23, 0, 0, TimeSpan.Zero));
        var action = await QueueAsync();
        _clock.Advance(TimeSpan.FromMinutes(5));
        await _service.TickAsync(default);
        await _store.TryClaimAsync(action.Id, PendingActionState.Rejected, "cli", null, null, default);

        _clock.Set(new DateTimeOffset(2026, 11, 29, 7, 0, 0, TimeSpan.Zero));
        await _service.TickAsync(default);
        Assert.AreEqual(0, _sender.Sent.Count);
    }

    [TestMethod]
    public void QuietHours_FollowTheUsersTimeZone()
    {
        _push.QuietHoursStart = "22:00";
        _push.QuietHoursEnd = "07:00";
        var chicago = NewService(_store, _sender, _push, _dir, "America/Chicago");

        // 04:00 UTC is 22:00 the evening before in Chicago (CST, UTC-6).
        Assert.IsTrue(chicago.InQuietHours(new DateTimeOffset(2026, 11, 29, 4, 0, 0, TimeSpan.Zero)));
        Assert.IsFalse(chicago.InQuietHours(new DateTimeOffset(2026, 11, 29, 14, 0, 0, TimeSpan.Zero)));
        Assert.IsFalse(_service.InQuietHours(new DateTimeOffset(2026, 11, 29, 14, 0, 0, TimeSpan.Zero)));
    }

    [TestMethod]
    public void QuietHours_Unparseable_AreIgnored()
    {
        _push.QuietHoursStart = "10pm";
        _push.QuietHoursEnd = "07:00";
        Assert.IsFalse(_service.InQuietHours(new DateTimeOffset(2026, 11, 28, 23, 0, 0, TimeSpan.Zero)));
    }

    // ── Reminders ───────────────────────────────────────────────────────────

    [TestMethod]
    public async Task Reminder_IsSentOnce_BeforeExpiry()
    {
        _push.ReminderBeforeExpiryMinutes = 60;
        var action = await QueueAsync();
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _service.TickAsync(default);
        Assert.AreEqual(1, _sender.Sent.Count, "the first notification");

        _clock.Set(action.ExpiresAt - TimeSpan.FromMinutes(90));
        await _service.TickAsync(default);
        Assert.AreEqual(1, _sender.Sent.Count, "not yet");

        _clock.Set(action.ExpiresAt - TimeSpan.FromMinutes(59));
        await _service.TickAsync(default);
        var reminder = _sender.Sent.Last();
        Assert.AreEqual(2, _sender.Sent.Count);
        Assert.AreEqual("Reminder: a RockBot approval expires soon", reminder.Title);
        StringAssert.Contains(reminder.Body, "it won't run unless you approve it.");

        _clock.Advance(TimeSpan.FromMinutes(5));
        await _service.TickAsync(default);
        Assert.AreEqual(2, _sender.Sent.Count, "one reminder");
    }

    [TestMethod]
    public async Task Reminder_Off_SendsNone()
    {
        var action = await QueueAsync();
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _service.TickAsync(default);

        _clock.Set(action.ExpiresAt - TimeSpan.FromMinutes(10));
        await _service.TickAsync(default);
        Assert.AreEqual(1, _sender.Sent.Count);
    }

    [TestMethod]
    public async Task Reminder_NotForAnActionAlreadyDecided()
    {
        _push.ReminderBeforeExpiryMinutes = 60;
        var action = await QueueAsync();
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _service.TickAsync(default);
        await _store.TryClaimAsync(action.Id, PendingActionState.Rejected, "cli", null, null, default);

        _clock.Set(action.ExpiresAt - TimeSpan.FromMinutes(30));
        await _service.TickAsync(default);
        Assert.AreEqual(1, _sender.Sent.Count);
    }

    [TestMethod]
    public async Task Reminder_NotRightAfterTheFirstMessage_WhenThatWasAlreadyCloseToExpiry()
    {
        _push.ReminderBeforeExpiryMinutes = 60;
        await QueueAsync(ttl: TimeSpan.FromMinutes(30));
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _service.TickAsync(default);
        _clock.Advance(TimeSpan.FromMinutes(2));
        await _service.TickAsync(default);

        Assert.AreEqual(1, _sender.Sent.Count);
    }

    // ── ntfy ────────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task Ntfy_PostsJsonToTheServer_WithTheToken()
    {
        var handler = new CapturingHandler(HttpStatusCode.OK);
        var options = new AgentHostOptions();
        options.ConsequentialActionGate.Push = new ApprovalPushOptions
        {
            Enabled = true,
            Server = "https://ntfy.example.com/",
            Topic = "rockbot-approvals",
            Token = "tk_secret",
            Priority = 4,
        };
        var sender = new NtfyApprovalPushSender(new SingleClientFactory(handler), Options.Create(options),
            NullLogger<NtfyApprovalPushSender>.Instance);

        var ok = await sender.SendAsync(new ApprovalPushMessage("RockBot needs your approval", "create_event on calendar → x",
            "https://rockbot.example.com/?approvals=1", ["hourglass_flowing_sand"]), default);

        Assert.IsTrue(ok);
        Assert.AreEqual(HttpMethod.Post, handler.Method);
        Assert.AreEqual("https://ntfy.example.com/", handler.Uri!.ToString());
        Assert.AreEqual("Bearer tk_secret", handler.Authorization);
        using var json = JsonDocument.Parse(handler.Body!);
        var root = json.RootElement;
        Assert.AreEqual("rockbot-approvals", root.GetProperty("topic").GetString());
        Assert.AreEqual("RockBot needs your approval", root.GetProperty("title").GetString());
        Assert.AreEqual("create_event on calendar → x", root.GetProperty("message").GetString());
        Assert.AreEqual(4, root.GetProperty("priority").GetInt32());
        Assert.AreEqual("https://rockbot.example.com/?approvals=1", root.GetProperty("click").GetString());
        var action = root.GetProperty("actions")[0];
        Assert.AreEqual("view", action.GetProperty("action").GetString());
        Assert.AreEqual("https://rockbot.example.com/?approvals=1", action.GetProperty("url").GetString());
        Assert.AreEqual("hourglass_flowing_sand", root.GetProperty("tags")[0].GetString());
    }

    [TestMethod]
    public async Task Ntfy_WithoutATokenOrLink_SendsNeither_AndAFailureIsFalse()
    {
        var handler = new CapturingHandler(HttpStatusCode.Forbidden);
        var options = new AgentHostOptions();
        options.ConsequentialActionGate.Push = new ApprovalPushOptions { Enabled = true, Topic = "t" };
        var sender = new NtfyApprovalPushSender(new SingleClientFactory(handler), Options.Create(options),
            NullLogger<NtfyApprovalPushSender>.Instance);

        var ok = await sender.SendAsync(new ApprovalPushMessage("T", "B", null, ["x"]), default);

        Assert.IsFalse(ok);
        Assert.AreEqual("https://ntfy.sh/", handler.Uri!.ToString());
        Assert.IsNull(handler.Authorization);
        using var json = JsonDocument.Parse(handler.Body!);
        Assert.IsFalse(json.RootElement.TryGetProperty("click", out _));
        Assert.IsFalse(json.RootElement.TryGetProperty("actions", out _));
        Assert.IsFalse(json.RootElement.TryGetProperty("priority", out _));
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private async Task<PendingAction> QueueAsync(string origin = "scheduled", string run = "patrol/morning-check",
        string title = "Lunch with Ana", TimeSpan? ttl = null)
    {
        var now = _clock.GetUtcNow();
        var args = InvokeArgs.Replace("Lunch with Ana", title, StringComparison.Ordinal);
        var userOrigin = origin is "user-turn" or "subagent-of-user-turn";
        var (action, added) = await _store.AddOrReuseAsync(new PendingAction
        {
            Id = "act-" + Guid.NewGuid().ToString("N")[..10],
            ToolName = "mcp_invoke_tool",
            EffectiveToolName = "create_event",
            DisplayName = "create_event (via mcp_invoke_tool)",
            Target = "calendar",
            ArgumentsJson = args,
            Summary = PendingActionSummary.Build("create_event", "calendar", args),
            Origin = origin,
            SessionId = userOrigin ? run : null,
            RunSessionId = run,
            CreatedAt = now,
            ExpiresAt = now + (ttl ?? TimeSpan.FromHours(24)),
        }, default);
        Assert.IsTrue(added);
        _service.Offer(action);
        return action;
    }

    internal sealed class FakePushSender : IApprovalPushSender
    {
        public List<ApprovalPushMessage> Sent { get; } = [];

        public Task<bool> SendAsync(ApprovalPushMessage message, CancellationToken ct)
        {
            Sent.Add(message);
            return Task.FromResult(true);
        }
    }

    internal sealed class PushClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
        public void Set(DateTimeOffset at) => _now = at;
    }

    private sealed class CapturingHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }
        public Uri? Uri { get; private set; }
        public string? Authorization { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            Uri = request.RequestUri;
            Authorization = request.Headers.Authorization?.ToString();
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status);
        }
    }

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
