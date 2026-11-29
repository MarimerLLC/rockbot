using static RockBot.UserProxy.ChatState.Tests.ChatEventFixtures;

namespace RockBot.UserProxy.ChatState.Tests;

/// <summary>#872: an MCP server's link card — added once, closed by its status, kept across a reload.</summary>
[TestClass]
public class McpUrlPromptReducerTests
{
    private static McpUrlPrompt Prompt(string id, string server = "foragent", double? expiresAtSeconds = null) => new()
    {
        ElicitationId = id,
        Server = server,
        Url = "https://login.example.test/takeover",
        Message = "Sign in to LinkedIn.",
        Host = "login.example.test",
        ExpiresAt = expiresAtSeconds is { } s ? new DateTimeOffset(At(s)) : null,
    };

    private static McpUrlPromptReceived Received(string id, double atSeconds, string server = "foragent", double? expiresAtSeconds = null) =>
        new(Reply("foragent needs you to finish a step in its browser: Sign in to LinkedIn. Open: https://login.example.test/takeover",
            agentName: "mcp-bridge"), Prompt(id, server, expiresAtSeconds)) { Timestamp = At(atSeconds) };

    private static McpUrlPromptStatusChanged Completed(string id, double atSeconds, string? server = null) =>
        new(new McpUrlPromptStatus { SessionId = Session, ElicitationId = id, Server = server, State = McpUrlPromptState.Completed })
        {
            Timestamp = At(atSeconds),
        };

    [TestMethod]
    public void AReusedId_GetsANewCard_OnceTheFirstIsDone()
    {
        var state = ChatReducer.Replay(
        [
            Received("e1", 0),
            Completed("e1", 1, "foragent"),
            Received("e1", 2),
        ]);

        var cards = state.Messages.Where(m => m.Category == MessageCategory.McpUrlPrompt).ToList();
        Assert.AreEqual(2, cards.Count, "the second step gets its own Open button");
        Assert.IsTrue(cards[0].UrlPromptCompleted);
        Assert.IsFalse(cards[1].UrlPromptCompleted);

        var done = ChatReducer.Reduce(state, Completed("e1", 3, "foragent"));
        Assert.IsTrue(done.Messages.Where(m => m.Category == MessageCategory.McpUrlPrompt).All(m => m.UrlPromptCompleted));
    }

    [TestMethod]
    public void TwoServersSharingAnId_KeepSeparateCards()
    {
        var state = ChatReducer.Replay(
        [
            Received("e1", 0, server: "foragent"),
            Received("e1", 1, server: "other"),
            Completed("e1", 2, server: "foragent"),
        ]);

        Assert.IsTrue(state.FindUrlPrompt("e1", "foragent")!.UrlPromptCompleted);
        Assert.IsFalse(state.FindUrlPrompt("e1", "other")!.UrlPromptCompleted, "another server's status doesn't close it");
    }

    [TestMethod]
    public void AnExpiredCard_IsDroppedOnReload_AndItsIdCanBeShownAgain()
    {
        var state = ChatReducer.Replay(
        [
            Received("old", 0, expiresAtSeconds: 60),
            Received("fresh", 1, expiresAtSeconds: 3600),
        ]);

        Assert.IsFalse(state.FindUrlPrompt("old")!.IsUrlPromptOpen(new DateTimeOffset(At(61))));

        var again = ChatReducer.Apply(state, Received("old", 120, expiresAtSeconds: 3600));
        Assert.IsTrue(again.Accepted, "the expired card no longer holds the id");

        var loaded = ChatReducer.Reduce(state, new HistoryLoaded([], Session) { Timestamp = At(120), IdPrefix = "h" });
        Assert.IsNull(loaded.FindUrlPrompt("old"), "an expired link goes on reload");
        Assert.IsNotNull(loaded.FindUrlPrompt("fresh"));
    }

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
