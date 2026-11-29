using System.Net;
using System.Text;
using System.Text.Json;

namespace RockBot.UserProxy.AgUi.Tests;

/// <summary>
/// Pending approvals over AG-UI (#871): listed by <c>GET /approvals</c>, decided by
/// <c>POST /approvals/{id}/approve|reject</c>, and announced on the notify stream as
/// <c>rockbot.pending_action</c> — to the conversation's threads, or to every thread for an
/// approval from a scheduled or patrol run.
/// </summary>
[TestClass]
public sealed class AgUiApprovalEndpointTests
{
    private const string Thread = "agui-session";

    private AgUiTestHost _host = null!;
    private HttpClient _client = null!;
    private FakeAgent _agent = null!;

    [TestInitialize]
    public async Task Init()
    {
        _host = new AgUiTestHost();
        _client = _host.CreateClient();
        _agent = await FakeAgent.StartAsync(_host);
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await _agent.DisposeAsync();
        _client.Dispose();
        await _host.DisposeAsync();
    }

    private static PendingActionNotice Notice(string? sessionId = Thread, string state = PendingActionState.Pending) => new()
    {
        ActionId = "act-1",
        State = state,
        ToolName = "create_event (via mcp_invoke_tool)",
        Target = "calendar",
        Summary = "create_event on calendar: title=Lunch",
        SessionId = sessionId,
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(24),
    };

    [TestMethod]
    public async Task List_ReturnsTheAgentsPendingActions()
    {
        _agent.PendingActions = new PendingActionListResponse { Actions = [Notice()] };

        using var response = await _client.GetAsync("/approvals?all=true");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("act-1", body.RootElement.GetProperty("actions")[0].GetProperty("actionId").GetString());
        Assert.IsTrue((await _agent.ReceivedAsync<PendingActionListRequest>()).IncludeSettled);
    }

    [TestMethod]
    public async Task Approve_SendsTheDecisionForTheThread()
    {
        using var response = await _client.PostAsync("/approvals/act-1/approve",
            new StringContent($$"""{"threadId":"{{Thread}}"}""", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
        var decision = await _agent.ReceivedAsync<PendingActionDecision>();
        Assert.AreEqual("act-1", decision.ActionId);
        Assert.IsTrue(decision.Approve);
        Assert.AreEqual(Thread, decision.SessionId);
        Assert.IsNull(decision.Reason);
    }

    [TestMethod]
    public async Task Approve_WithArguments_SendsTheEdit()
    {
        using var response = await _client.PostAsync("/approvals/act-1/approve",
            new StringContent($$$"""{"threadId":"{{{Thread}}}","arguments":{"title":"Lunch","start":"12:30"}}""", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(body.RootElement.GetProperty("edited").GetBoolean());
        var decision = await _agent.ReceivedAsync<PendingActionDecision>();
        Assert.IsTrue(decision.Approve);
        using var sent = JsonDocument.Parse(decision.ArgumentsJson!);
        Assert.AreEqual("12:30", sent.RootElement.GetProperty("start").GetString());
    }

    [TestMethod]
    public async Task Approve_WithArgumentsNotAnObject_IsABadRequest()
    {
        using var response = await _client.PostAsync("/approvals/act-1/approve",
            new StringContent($$"""{"threadId":"{{Thread}}","arguments":"{\"title\":\"x\"}"}""", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, _agent.Received<PendingActionDecision>().Count);
    }

    [TestMethod]
    public async Task Reject_IgnoresArguments()
    {
        using var response = await _client.PostAsync("/approvals/act-1/reject",
            new StringContent($$$"""{"threadId":"{{{Thread}}}","arguments":{"title":"x"}}""", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
        Assert.IsNull((await _agent.ReceivedAsync<PendingActionDecision>()).ArgumentsJson);
    }

    [TestMethod]
    public async Task ARefusedEdit_GoesOnlyToTheThreadThatSentIt()
    {
        using var stream = await NotifyStream.OpenAsync(_client, Thread);
        await stream.ReadConnectedAsync();

        // A background action (no session) would go to every thread; its refused edit answers one.
        await _agent.BroadcastAsync(Notice(sessionId: null) with { EditError = "Required argument(s) missing: start.", AnswersSession = Thread });

        var frame = await stream.ReadAsync();
        Assert.AreEqual("Required argument(s) missing: start.", frame.Value.GetProperty("editError").GetString());
    }

    [TestMethod]
    public async Task Reject_CarriesTheReason_AndTheOnlyThreadNeedNotBeNamed()
    {
        using var response = await _client.PostAsync("/approvals/act-1/reject",
            new StringContent("""{"reason":"wrong day"}""", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
        var decision = await _agent.ReceivedAsync<PendingActionDecision>();
        Assert.IsFalse(decision.Approve);
        Assert.AreEqual("wrong day", decision.Reason);
        Assert.AreEqual(Thread, decision.SessionId);
    }

    [TestMethod]
    public async Task Decide_OnAThreadNotAllowed_IsForbidden()
    {
        using var response = await _client.PostAsync("/approvals/act-1/approve",
            new StringContent("""{"threadId":"someone-else"}""", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.AreEqual(0, _agent.Received<PendingActionDecision>().Count);
    }

    [TestMethod]
    [DataRow(Thread)]
    [DataRow(null)]
    public async Task Notice_IsOnTheNotifyStream(string? sessionId)
    {
        using var stream = await NotifyStream.OpenAsync(_client, Thread);
        await stream.ReadConnectedAsync();

        await _agent.BroadcastAsync(Notice(sessionId));

        var frame = await stream.ReadAsync();
        Assert.AreEqual(TurnEventMapper.CustomNames.PendingAction, frame.Name);
        Assert.AreEqual("act-1", frame.Value.GetProperty("actionId").GetString());
        Assert.AreEqual(PendingActionState.Pending, frame.Value.GetProperty("state").GetString());
    }
}
