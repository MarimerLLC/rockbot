using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RockBot.Agent.Notifications;
using RockBot.Host;
using RockBot.Messaging;
using RockBot.UserProxy;

namespace RockBot.Agent.Tests.Notifications;

/// <summary>
/// #896: the ntfy sink delivers the notifications that target it, with ntfy's JSON publishing, to
/// the topic for their kind, and answers each with a receipt. Unset settings fall back to the
/// approval push ones (#881), so an existing setup keeps working.
/// </summary>
[TestClass]
public class NtfyNotificationSinkTests
{
    private const string Agent = "rockbot";

    private RecordingPublisher _publisher = null!;
    private AgentHostOptions _options = null!;
    private CapturingHandler _handler = null!;
    private NtfyNotificationSink _sink = null!;

    [TestInitialize]
    public void Setup()
    {
        _publisher = new RecordingPublisher();
        _options = new AgentHostOptions();
        _options.Notifications.Ntfy.Enabled = true;
        _options.Notifications.Ntfy.Server = "https://ntfy.example.com/";
        _options.Notifications.Ntfy.Topic = "rockbot-alerts";
        _options.Notifications.Ntfy.ApprovalTopic = "rockbot-approvals";
        _options.Notifications.Ntfy.Token = "tk_secret";
        _handler = new CapturingHandler(HttpStatusCode.OK);
        _sink = NewSink();
    }

    private NtfyNotificationSink NewSink() =>
        new(new SingleClientFactory(_handler), _publisher, new NullSubscriber(), new AgentIdentity(Agent),
            Options.Create(_options), NullLogger<NtfyNotificationSink>.Instance);

    private static UserNotification Notification(string kind = UserNotificationKinds.Tool, string urgency = UserNotificationUrgency.Normal,
        string? link = null, string? label = null, params string[] targets) => new()
    {
        NotificationId = "ntf-1",
        Title = "Nightly build failed",
        Body = "main is red since 02:10",
        Urgency = urgency,
        Kind = kind,
        Link = link,
        LinkLabel = label,
        Tags = ["bell"],
        Targets = targets.Length == 0 ? ["ntfy"] : targets,
    };

    private Task DeliverAsync(UserNotification notification) =>
        _sink.HandleAsync(notification.ToEnvelope<UserNotification>(source: Agent), default);

    private UserNotificationReceipt Receipt => _publisher.PayloadsOn<UserNotificationReceipt>(UserProxyTopics.NotificationReceipt + ".").Single();

    [TestMethod]
    public async Task ToolNotification_PostsJson_ToTheAlertsTopic_WithTheToken()
    {
        await DeliverAsync(Notification(urgency: UserNotificationUrgency.High, link: "https://ci.example.com/run/7", label: "Open"));

        Assert.AreEqual(HttpMethod.Post, _handler.Method);
        Assert.AreEqual("https://ntfy.example.com/", _handler.Uri!.ToString());
        Assert.AreEqual("Bearer tk_secret", _handler.Authorization);
        using var json = JsonDocument.Parse(_handler.Body!);
        var root = json.RootElement;
        Assert.AreEqual("rockbot-alerts", root.GetProperty("topic").GetString());
        Assert.AreEqual("Nightly build failed", root.GetProperty("title").GetString());
        Assert.AreEqual("main is red since 02:10", root.GetProperty("message").GetString());
        Assert.AreEqual(5, root.GetProperty("priority").GetInt32());
        Assert.AreEqual("bell", root.GetProperty("tags")[0].GetString());
        Assert.AreEqual("https://ci.example.com/run/7", root.GetProperty("click").GetString());
        var action = root.GetProperty("actions")[0];
        Assert.AreEqual("view", action.GetProperty("action").GetString());
        Assert.AreEqual("Open", action.GetProperty("label").GetString());

        var receipt = Receipt;
        Assert.AreEqual("ntf-1", receipt.NotificationId);
        Assert.AreEqual("ntfy", receipt.Sink);
        Assert.IsTrue(receipt.Delivered);
        Assert.AreEqual($"{UserProxyTopics.NotificationReceipt}.{Agent}", _publisher.Published.Single().Topic);
    }

    [TestMethod]
    [DataRow(UserNotificationUrgency.Low, 2)]
    [DataRow(UserNotificationUrgency.Normal, 3)]
    [DataRow(UserNotificationUrgency.High, 5)]
    public void ToolPriority_FollowsUrgency(string urgency, int priority) =>
        Assert.AreEqual(priority, NtfyNotificationSink.Priority(_options, Notification(urgency: urgency)));

    [TestMethod]
    public async Task ApprovalNotification_GoesToTheApprovalTopic_WithThePushPriority()
    {
        _options.ConsequentialActionGate.Push.Priority = 4;
        await DeliverAsync(Notification(kind: UserNotificationKinds.Approval, link: "https://rockbot.example.com/?approvals=1", label: "Open approvals"));

        using var json = JsonDocument.Parse(_handler.Body!);
        var root = json.RootElement;
        Assert.AreEqual("rockbot-approvals", root.GetProperty("topic").GetString());
        Assert.AreEqual(4, root.GetProperty("priority").GetInt32());
        Assert.AreEqual("Open approvals", root.GetProperty("actions")[0].GetProperty("label").GetString());
    }

    [TestMethod]
    public async Task ApprovalNotification_WithoutAPushPriority_LeavesTheServerDefault()
    {
        await DeliverAsync(Notification(kind: UserNotificationKinds.Approval));

        using var json = JsonDocument.Parse(_handler.Body!);
        Assert.IsFalse(json.RootElement.TryGetProperty("priority", out _));
        Assert.IsFalse(json.RootElement.TryGetProperty("click", out _));
        Assert.IsFalse(json.RootElement.TryGetProperty("actions", out _));
    }

    [TestMethod]
    public async Task NotTargeted_IsIgnored()
    {
        await DeliverAsync(Notification(targets: ["discord"]));

        Assert.IsNull(_handler.Method);
        Assert.AreEqual(0, _publisher.Published.Count, "no receipt either");
    }

    [TestMethod]
    public async Task Refused_SendsAFailedReceipt()
    {
        _handler = new CapturingHandler(HttpStatusCode.Forbidden);
        _sink = NewSink();

        await DeliverAsync(Notification());

        var receipt = Receipt;
        Assert.IsFalse(receipt.Delivered);
        Assert.AreEqual("HTTP 403", receipt.Error);
    }

    [TestMethod]
    public async Task NoTopicForTheKind_SendsAFailedReceipt_WithoutPosting()
    {
        _options.Notifications.Ntfy.Topic = null;

        await DeliverAsync(Notification());

        Assert.IsNull(_handler.Method);
        Assert.IsFalse(Receipt.Delivered);
    }

    [TestMethod]
    public async Task LegacyApprovalPushSettings_AreTheFallback()
    {
        _options = new AgentHostOptions();
        _options.ConsequentialActionGate.Push.Enabled = true;
        _options.ConsequentialActionGate.Push.Server = "https://ntfy.legacy.example.com";
        _options.ConsequentialActionGate.Push.Topic = "legacy-approvals";
        _options.ConsequentialActionGate.Push.Token = "tk_legacy";
        _sink = NewSink();

        Assert.IsTrue(_sink.CanDeliver(UserNotificationKinds.Approval));
        Assert.IsFalse(_sink.CanDeliver(UserNotificationKinds.Tool), "no alerts topic");

        await DeliverAsync(Notification(kind: UserNotificationKinds.Approval));

        Assert.AreEqual("https://ntfy.legacy.example.com/", _handler.Uri!.ToString());
        Assert.AreEqual("Bearer tk_legacy", _handler.Authorization);
        using var json = JsonDocument.Parse(_handler.Body!);
        Assert.AreEqual("legacy-approvals", json.RootElement.GetProperty("topic").GetString());
    }

    [TestMethod]
    public void Off_CanDeliverNothing()
    {
        _options = new AgentHostOptions();
        _options.Notifications.Ntfy.Topic = "rockbot-alerts";
        _sink = NewSink();

        Assert.IsFalse(_sink.CanDeliver(UserNotificationKinds.Tool));
    }

    [TestMethod]
    public async Task WithoutAToken_PublishesAnonymously_ToTheDefaultServer()
    {
        _options = new AgentHostOptions();
        _options.Notifications.Ntfy.Enabled = true;
        _options.Notifications.Ntfy.Topic = "t";
        _sink = NewSink();

        await DeliverAsync(Notification());

        Assert.AreEqual("https://ntfy.sh/", _handler.Uri!.ToString());
        Assert.IsNull(_handler.Authorization);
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
