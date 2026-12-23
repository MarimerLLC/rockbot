using Microsoft.Extensions.AI;
using RockBot.Kernel.Store;

namespace RockBot.Kernel.Tests;

/// <summary>Titles for untitled conversations: when a model is asked, and what may be saved.</summary>
[TestClass]
public sealed class TitlerTests
{
    // Two models, so the turn's scripted replies and the titles' can't take each other's: the
    // stream answers the turn, the plain call answers the title.
    private sealed class SplitClient(ScriptedChatClient turns, ScriptedChatClient titles) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            titles.GetResponseAsync(messages, options, cancellationToken);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            turns.GetStreamingResponseAsync(messages, options, cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private readonly ScriptedChatClient _turns = new ScriptedChatClient().ReplyText("one").ReplyText("two").ReplyText("three").ReplyText("four").ReplyText("five");
    private readonly ScriptedChatClient _titles = new();

    private Task<KernelFixture> FixtureAsync(KernelOptions? options = null, ModelPrice? price = null) =>
        new KernelFixture(client: new SplitClient(_turns, _titles), options: options, price: price, titles: true).InitAsync();

    private static async Task SendAsync(KernelFixture fx, string text, string kind = "user", string sessionKind = "user")
    {
        await fx.Store.GetOrCreateSessionAsync("s1", sessionKind, "test");
        await fx.Runner.SubmitAsync("s1", kind, text, CancellationToken.None);
        await fx.Runner.IdleAsync("s1");
        await fx.Titler.IdleAsync();
    }

    private static async Task<string?> TitleAsync(KernelFixture fx) => (await fx.Store.GetSessionAsync("s1"))!.Title;

    [TestMethod]
    public async Task TheFirstMessage_NamesTheConversation_Once()
    {
        _titles.ReplyText("\"Trip to Oslo.\"");
        using var fx = await FixtureAsync();

        await SendAsync(fx, "Help me plan a trip to Oslo");
        await SendAsync(fx, "In May");

        Assert.AreEqual("Trip to Oslo", await TitleAsync(fx));
        Assert.HasCount(1, _titles.Requests, "a titled conversation is not titled again");
        StringAssert.Contains(_titles.Requests[0][1].Text, "Help me plan a trip to Oslo");
        Assert.HasCount(4, await fx.Store.GetMessagesAsync("s1"), "the title call leaves nothing in the history");
    }

    [TestMethod]
    public async Task WithNoTopicYet_TheNextMessageTriesAgain_WithBoth()
    {
        _titles.ReplyText("NONE").ReplyText("Tax return");
        using var fx = await FixtureAsync();

        await SendAsync(fx, "hi");
        Assert.IsNull(await TitleAsync(fx));
        await SendAsync(fx, "Help with my tax return");

        Assert.AreEqual("Tax return", await TitleAsync(fx));
        StringAssert.Contains(_titles.Requests[1][1].Text, "hi\n\nHelp with my tax return");
    }

    [TestMethod]
    public async Task AfterThreeTries_ItStops_FailedCallsIncluded_AndTheTurnsGoOn()
    {
        _titles.ReplyText("NONE").ReplyText("NONE"); // the third call fails: the script is empty
        using var fx = await FixtureAsync();

        for (var i = 0; i < 4; i++)
            await SendAsync(fx, $"message {i}");

        Assert.HasCount(3, _titles.Requests);
        Assert.IsNull(await TitleAsync(fx));
        Assert.AreEqual("four", (await fx.Store.GetMessagesAsync("s1"))[^1].Message.Text);
    }

    [TestMethod]
    public async Task ATitleTypedWhileTheCallRuns_Wins()
    {
        var asked = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        _titles.ReplyText("Model's title");
        _titles.Before = () => { asked.SetResult(); return release.Task; };
        using var fx = await FixtureAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");

        await fx.Runner.SubmitAsync("s1", "user", "something", CancellationToken.None);
        await asked.Task;
        await fx.Runner.IdleAsync("s1");
        Assert.AreEqual("one", (await fx.Store.GetMessagesAsync("s1"))[^1].Message.Text, "the reply doesn't wait for the title");
        await fx.Store.SetSessionTitleAsync("s1", "Mine");
        release.SetResult();
        await fx.Titler.IdleAsync();

        Assert.AreEqual("Mine", await TitleAsync(fx));
    }

    [TestMethod]
    public async Task AClearedTitle_IsMadeAnewOnTheNextMessage()
    {
        _titles.ReplyText("First title").ReplyText("Second title");
        using var fx = await FixtureAsync();
        await SendAsync(fx, "something");

        await fx.Store.SetSessionTitleAsync("s1", null);
        await SendAsync(fx, "more");

        Assert.AreEqual("Second title", await TitleAsync(fx));
    }

    [TestMethod]
    public async Task ASchedulesSession_IsNamedFromItsPrompt_AndAPeerAgentsIsNot()
    {
        _titles.ReplyText("Morning mail summary");
        using var fx = await FixtureAsync();
        await SendAsync(fx, "Summarize my mail", InputKinds.Schedule, SessionKinds.Schedule);
        Assert.AreEqual("Morning mail summary", await TitleAsync(fx));

        await fx.Store.GetOrCreateSessionAsync("a2a-1", SessionKinds.A2A, "test");
        await fx.Runner.SubmitAsync("a2a-1", InputKinds.A2ARequest, "do this", CancellationToken.None);
        await fx.Runner.IdleAsync("a2a-1");
        await fx.Titler.IdleAsync();

        Assert.HasCount(1, _titles.Requests);
    }

    [TestMethod]
    public async Task AnEventThatIsNoRequest_UsesNoTry()
    {
        _titles.ReplyText("NONE");
        using var fx = await FixtureAsync();

        await SendAsync(fx, "hi");
        await SendAsync(fx, "Background run r1 finished.", InputKinds.RunResult);

        Assert.HasCount(1, _titles.Requests);
    }

    [TestMethod]
    public async Task ItsCostIsRecorded_AndPastTheDailyCapAPricedModelIsNotAsked()
    {
        _titles.Reply(new TextContent("NONE"), new UsageContent(new UsageDetails { InputTokenCount = 2_000, OutputTokenCount = 0 }));
        using var fx = await FixtureAsync(
            new KernelOptions { HomeTimeZone = "UTC", MaxSpendPerDay = 0.01, DefaultModel = "test" }, new ModelPrice(10, 10));

        await SendAsync(fx, "hi");
        await SendAsync(fx, "Help with my tax return");

        Assert.AreEqual(0.02, await fx.Store.GetSpendSinceAsync(DateTimeOffset.UnixEpoch), 1e-9);
        Assert.HasCount(1, _titles.Requests);
    }

    [TestMethod]
    public async Task TurnedOff_NothingIsAsked()
    {
        using var fx = await FixtureAsync(new KernelOptions { HomeTimeZone = "UTC", DefaultModel = "test", AutoTitles = false });

        await SendAsync(fx, "Help with my tax return");

        Assert.IsEmpty(_titles.Requests);
    }

    [TestMethod]
    [DataRow("Trip to Oslo", "Trip to Oslo")]
    [DataRow("  **Title: Trip to Oslo**\n", "Trip to Oslo")]
    [DataRow("Title: \u201CTrip to Oslo\u201D", "Trip to Oslo")]
    [DataRow("None.", null)]
    [DataRow("", null)]
    [DataRow("Sure! Here is a plan:\n1. Fly to Oslo", null)]
    public void AReply_IsCleaned_OrRefused(string reply, string? title) => Assert.AreEqual(title, Titler.Clean(reply));

    [TestMethod]
    public void AReplyTooLongForATitle_IsRefused() => Assert.IsNull(Titler.Clean(new string('x', KernelStore.MaxTitleChars + 1)));
}
