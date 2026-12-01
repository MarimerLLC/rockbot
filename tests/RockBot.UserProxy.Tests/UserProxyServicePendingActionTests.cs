using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Messaging;

namespace RockBot.UserProxy.Tests;

/// <summary>
/// The user proxy's side of pending approvals (#871): decisions and list requests go to the agent's
/// action-decision topic, list replies come back on the point-to-point topic, and notices arrive on
/// the broadcast topic for the frontend.
/// </summary>
[TestClass]
public sealed class UserProxyServicePendingActionTests
{
    private TrackingPublisher _publisher = null!;
    private StubSubscriber _subscriber = null!;
    private StubUserFrontend _frontend = null!;
    private UserProxyOptions _options = null!;
    private UserProxyService _service = null!;

    private string DecisionTopic => $"{UserProxyTopics.ActionDecision}.{_options.AgentName}";
    private string BroadcastTopic => $"{UserProxyTopics.UserResponse}.{_options.AgentName}";
    private string PointToPointTopic => $"{UserProxyTopics.UserResponse}.{_options.AgentName}.{_options.ProxyId}";

    [TestInitialize]
    public async Task Setup()
    {
        _publisher = new TrackingPublisher();
        _subscriber = new StubSubscriber();
        _frontend = new StubUserFrontend();
        _options = new UserProxyOptions { ProxyId = "test-proxy" };
        _service = new UserProxyService(_publisher, _subscriber, _frontend, _options, NullLogger<UserProxyService>.Instance);
        await _service.StartAsync(CancellationToken.None);
    }

    [TestCleanup]
    public async Task Cleanup() => await _service.StopAsync(CancellationToken.None);

    [TestMethod]
    public async Task Decision_GoesToTheAgentsDecisionTopic()
    {
        await _service.SendActionDecisionAsync(new PendingActionDecision
        {
            ActionId = "act-1", Approve = false, Reason = "wrong day", SessionId = "cli-session", UserId = "u",
        });

        var (topic, envelope) = _publisher.Published.Single();
        Assert.AreEqual(DecisionTopic, topic);
        var decision = envelope.GetPayload<PendingActionDecision>()!;
        Assert.AreEqual("act-1", decision.ActionId);
        Assert.IsFalse(decision.Approve);
        Assert.AreEqual("wrong day", decision.Reason);
    }

    [TestMethod]
    public async Task List_AsksTheAgent_AndReturnsItsCorrelatedReply()
    {
        var pending = _service.ListPendingActionsAsync(includeSettled: true, timeout: TimeSpan.FromSeconds(5));
        for (var i = 0; i < 200 && _publisher.Published.Count == 0; i++)
            await Task.Delay(10);
        var (topic, request) = _publisher.Published.Single();

        Assert.AreEqual(DecisionTopic, topic);
        Assert.AreEqual(PointToPointTopic, request.ReplyTo);
        Assert.IsTrue(request.GetPayload<PendingActionListRequest>()!.IncludeSettled);

        await _subscriber.GetHandlerForTopic(PointToPointTopic)!(new PendingActionListResponse
        {
            Actions = [Notice("act-1")],
        }.ToEnvelope(source: "agent", correlationId: request.CorrelationId), CancellationToken.None);

        Assert.AreEqual("act-1", (await pending)!.Actions.Single().ActionId);
        Assert.AreEqual(0, _frontend.DisplayedReplies.Count, "a list reply is not a chat message");
    }

    [TestMethod]
    public async Task List_ReturnsNull_WhenTheAgentDoesNotAnswer() =>
        Assert.IsNull(await _service.ListPendingActionsAsync(timeout: TimeSpan.FromMilliseconds(50)));

    [TestMethod]
    public async Task Notice_ReachesTheFrontend_NotTheChat()
    {
        await _subscriber.GetHandlerForTopic(BroadcastTopic)!(
            Notice("act-2").ToEnvelope<PendingActionNotice>(source: "agent"), CancellationToken.None);

        Assert.AreEqual("act-2", _frontend.PendingActions.Single().ActionId);
        Assert.AreEqual(0, _frontend.DisplayedReplies.Count);
    }

    [TestMethod]
    public async Task Notice_IsRaisedForOneShotCommands_AndAnEditTravelsInTheDecision()
    {
        var heard = new List<PendingActionNotice>();
        _service.PendingActionNoticed += heard.Add;

        await _subscriber.GetHandlerForTopic(BroadcastTopic)!(
            (Notice("act-3") with { EditError = "nope", AnswersSession = "cli-session" })
                .ToEnvelope<PendingActionNotice>(source: "agent"), CancellationToken.None);
        await _service.SendActionDecisionAsync(new PendingActionDecision
        {
            ActionId = "act-3", Approve = true, ArgumentsJson = """{"title":"x"}""", SessionId = "cli-session", UserId = "u",
        });

        Assert.AreEqual("nope", heard.Single().EditError);
        Assert.AreEqual("""{"title":"x"}""", _publisher.Published.Single().Envelope.GetPayload<PendingActionDecision>()!.ArgumentsJson);
    }

    private static PendingActionNotice Notice(string id) => new()
    {
        ActionId = id,
        State = PendingActionState.Pending,
        ToolName = "create_event (via mcp_invoke_tool)",
        Target = "calendar",
        Summary = "create_event on calendar: title=Lunch",
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(24),
    };

    // ── Notifications (#896) ────────────────────────────────────────────────

    [TestMethod]
    public async Task Notification_ReachesTheFrontend_NotTheChat()
    {
        var handler = _subscriber.GetHandlerForTopic($"{UserProxyTopics.Notification}.{_options.AgentName}");
        Assert.IsNotNull(handler, "the proxy subscribes to the agent's notifications");

        var result = await handler(new UserNotification
        {
            NotificationId = "ntf-1", Title = "Build failed", Body = "main is red", Targets = ["discord"],
        }.ToEnvelope<UserNotification>(source: "agent"), CancellationToken.None);

        Assert.AreEqual(MessageResult.Ack, result);
        for (var i = 0; i < 200 && _frontend.Notifications.Count == 0; i++)
            await Task.Delay(10);
        var notification = _frontend.Notifications.Single();
        Assert.AreEqual("ntf-1", notification.NotificationId);
        Assert.IsTrue(notification.IsTargeted("Discord"));
        Assert.AreEqual(0, _frontend.DisplayedReplies.Count);
    }

    [TestMethod]
    public async Task NotificationReceipt_GoesToTheAgentsReceiptTopic()
    {
        await _service.SendNotificationReceiptAsync(new UserNotificationReceipt
        {
            NotificationId = "ntf-1", Sink = "discord", Delivered = true,
        });

        var (topic, envelope) = _publisher.Published.Single();
        Assert.AreEqual($"{UserProxyTopics.NotificationReceipt}.{_options.AgentName}", topic);
        Assert.AreEqual("discord", envelope.GetPayload<UserNotificationReceipt>()!.Sink);
    }
}
