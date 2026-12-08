using RockBot.Host;

namespace RockBot.A2A.Tests;

[TestClass]
public class LateA2ANotificationHandlerTests
{
    private static LateA2ANotificationMessage Message(string? instructions = null) => new(
        PrimarySessionId: "session/c1",
        SubagentRunId: "abc",
        SubagentName: "subagent-abc",
        PeerAgent: LateA2ANotificationMessage.McpPeerPrefix + "scheduler",
        Kind: NotificationKind.Result,
        WorkingMemoryKey: "session/c1/notifications/mcp/w_1/result",
        Instructions: instructions);

    [TestMethod]
    public void Message_WithOnlyTheOldName_HasNoRunId()
    {
        // #920: the field was "subagentTaskId" before the subagent's id became its run id; #929
        // stopped reading the old name.
        var envelope = RockBot.Messaging.MessageEnvelope.Create(
            typeof(LateA2ANotificationMessage).FullName!,
            System.Text.Encoding.UTF8.GetBytes("""
                {"primarySessionId":"session/c1","subagentTaskId":"abc","subagentName":"subagent-abc",
                 "peerAgent":"foragent","kind":0,"workingMemoryKey":"session/c1/notifications/x"}
                """),
            "older-build");

        var message = RockBot.Messaging.MessageEnvelopeExtensions.GetPayload<LateA2ANotificationMessage>(envelope)!;

        Assert.IsTrue(string.IsNullOrEmpty(message.SubagentRunId), message.SubagentRunId);
    }

    [TestMethod]
    public void Message_IsWrittenAsRunIdOnly()
    {
        var envelope = RockBot.Messaging.MessageEnvelopeExtensions.ToEnvelope(Message(), source: "test");

        using var json = System.Text.Json.JsonDocument.Parse(envelope.Body);
        Assert.AreEqual("abc", json.RootElement.GetProperty("subagentRunId").GetString());
        Assert.IsFalse(json.RootElement.TryGetProperty("subagentTaskId", out _));
    }

    [TestMethod]
    public void TheTurn_PointsToTheWorkingMemoryPayload()
    {
        var turn = LateA2ANotificationHandler.SyntheticTurn(Message());

        StringAssert.StartsWith(turn, "A late result arrived from MCP server 'scheduler' (a background task) for your completed subagent 'subagent-abc'.");
        StringAssert.Contains(turn, "working memory at 'session/c1/notifications/mcp/w_1/result'");
        StringAssert.EndsWith(turn, "so the context is not opaque.");
    }

    [TestMethod]
    public void TheSendersInstructions_FollowTheTurn()
    {
        const string instructions = "[rockbot] The change is to x.\n\nThe user's instructions for this watch:\n> Finalize it.";

        var turn = LateA2ANotificationHandler.SyntheticTurn(Message(instructions));

        StringAssert.EndsWith(turn, "so the context is not opaque.\n\n" + instructions);
        StringAssert.Contains(turn, "act on it as the instructions below say");
        Assert.IsFalse(turn.Contains("decide whether to act on it"), "that would undercut the user's instructions");
    }

    [TestMethod]
    public void WithoutInstructions_TheAgentDecidesWhetherToAct()
    {
        StringAssert.Contains(LateA2ANotificationHandler.SyntheticTurn(Message()), "decide whether to act on it");
    }

    [TestMethod]
    [DataRow(true, DisplayName = "watch")]
    [DataRow(false, DisplayName = "other")]
    public void TheFoldedTurnAndItsReply_FollowExcludeFromLearning(bool exclude)
    {
        var message = Message() with { ExcludeFromLearning = exclude };
        var reply = new RockBot.UserProxy.AgentReply
        {
            Content = "The poll has a new vote.",
            SessionId = "c1",
            AgentName = "RockBot",
            IsFinal = true,
            MessageId = "m1",
        };

        var user = LateA2ANotificationHandler.UserTurn(message, "turn", origin: null);
        var assistant = LateA2ANotificationHandler.ReplyTurn(message, reply);

        Assert.AreEqual(exclude, user.ExcludeFromLearning);
        Assert.AreEqual(exclude, assistant.ExcludeFromLearning);
        Assert.AreEqual("assistant", assistant.Role);
        Assert.AreEqual(reply.Content, assistant.Content);
        Assert.AreEqual("RockBot", assistant.AgentName);
        Assert.AreEqual(message.PeerAgent, user.AgentName);
    }

    [TestMethod]
    public void BlankInstructions_AddNothing()
    {
        Assert.AreEqual(
            LateA2ANotificationHandler.SyntheticTurn(Message()),
            LateA2ANotificationHandler.SyntheticTurn(Message("  ")));
    }

    [TestMethod]
    public void GateScope_ForAFoldedWatchChange_IsLabelledByItsServer()
    {
        var scope = LateA2ANotificationHandler.GateScopeFor(
            Message() with { RunOrigin = "user-turn", ExcludeFromLearning = true });

        Assert.AreEqual(RunOrigin.UserTurn, scope!.Origin);
        Assert.AreEqual("watch scheduler", scope.RunLabel);
    }

    [TestMethod]
    public void GateScope_ForOtherLateWork_HasNoLabel()
    {
        Assert.IsNull(LateA2ANotificationHandler.GateScopeFor(Message()), "no origin carried: no scope, as before");
        Assert.IsNull(LateA2ANotificationHandler.GateScopeFor(
            Message() with { RunOrigin = "scheduled" })!.RunLabel);
        Assert.IsNull(LateA2ANotificationHandler.GateScopeFor(
            Message() with { PeerAgent = "research-agent", ExcludeFromLearning = true }));
    }
}
