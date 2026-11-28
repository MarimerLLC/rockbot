using static RockBot.UserProxy.ChatState.Tests.ChatEventFixtures;

namespace RockBot.UserProxy.ChatState.Tests;

/// <summary>#872: an MCP server's link card — added once, closed by its status, kept across a reload.</summary>
[TestClass]
public class McpUrlPromptReducerTests
{
    private static McpUrlPrompt Prompt(string id) => new()
    {
        ElicitationId = id,
        Server = "foragent",
        Url = "https://login.example.test/takeover",
        Message = "Sign in to LinkedIn.",
        Host = "login.example.test",
    };

    private static McpUrlPromptReceived Received(string id, double atSeconds) =>
        new(Reply("foragent needs you to finish a step in its browser: Sign in to LinkedIn. Open: https://login.example.test/takeover",
            agentName: "mcp-bridge"), Prompt(id)) { Timestamp = At(atSeconds) };

    private static McpUrlPromptStatusChanged Completed(string id, double atSeconds) =>
        new(new McpUrlPromptStatus { SessionId = Session, ElicitationId = id, State = McpUrlPromptState.Completed })
        {
            Timestamp = At(atSeconds),
        };

    [TestMethod]
    public void ALink_AddsACard_WithoutEndingTheTurn()
    {
        var state = ChatReducer.Replay(
        [
            new TurnStarted("turn-1") { Timestamp = At(0) },
            Received("e1", atSeconds: 1),
        ]);

        var card = state.Messages.Single();
        Assert.AreEqual(MessageCategory.McpUrlPrompt, card.Category);
        Assert.AreEqual("e1", card.UrlPrompt?.ElicitationId);
        Assert.IsFalse(card.UrlPromptCompleted);
        Assert.IsTrue(state.IsBusy(At(2)), "the turn that asked is still running");
    }

    [TestMethod]
    public void TheSameLinkTwice_IsShownOnce()
    {
        var state = ChatReducer.Reduce(ChatViewState.Empty, Received("e1", 0));

        Assert.IsFalse(ChatReducer.Apply(state, Received("e1", 1)).Accepted);
    }

    [TestMethod]
    public void Completion_ClosesTheCard_AndAnUnknownIdIsIgnored()
    {
        var state = ChatReducer.Reduce(ChatViewState.Empty, Received("e1", 0));

        Assert.IsFalse(ChatReducer.Apply(state, Completed("e9", 1)).Accepted);
        var done = ChatReducer.Reduce(state, Completed("e1", 1));

        Assert.IsTrue(done.FindUrlPrompt("e1")!.UrlPromptCompleted);
        Assert.IsFalse(ChatReducer.Apply(done, Completed("e1", 2)).Accepted, "already closed");
    }

    [TestMethod]
    public void AnUnreadablePrompt_ShowsThePlainTextWithTheLink()
    {
        var state = ChatReducer.Reduce(ChatViewState.Empty,
            new McpUrlPromptReceived(Reply("Open: https://login.example.test/takeover"), Prompt: null) { Timestamp = At(0) });

        var card = state.Messages.Single();
        Assert.IsNull(card.UrlPrompt);
        StringAssert.Contains(card.Content, "https://login.example.test/takeover");
    }

    [TestMethod]
    public void AnOpenCard_SurvivesAHistoryReload_AndADoneOneDoesNot()
    {
        var before = ChatReducer.Replay(
        [
            Received("open", 1),
            Received("done", 2),
            Completed("done", 3),
        ]);

        var loaded = ChatReducer.Reduce(before, new HistoryLoaded(
        [
            new ConversationHistoryTurn { Role = "user", Content = "post it", Timestamp = At(0) },
        ], Session) { Timestamp = At(10), IdPrefix = "h" });

        Assert.IsNotNull(loaded.FindUrlPrompt("open"), "a link lives in no history; the reload keeps it");
        Assert.IsNull(loaded.FindUrlPrompt("done"));
    }
}
