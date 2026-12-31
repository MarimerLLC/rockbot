using Microsoft.Extensions.AI;

namespace RockBot.Kernel.Tests;

/// <summary>
/// The summary call walks the same chain as a model step: the same retries and waits, the same
/// shared holds and spend cap, the same fallbacks — and none of it reaches the run.
/// </summary>
[TestClass]
public sealed class CompactionFallbackTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 19, 15, 0, 0, TimeSpan.Zero);

    private static KernelOptions Options(int retries = 2, double maxSpend = 10, double retryDelaySeconds = 0.001) => new()
    {
        HomeTimeZone = "America/Chicago", DefaultModel = "test", MaxIterationsPerRun = 10,
        ModelRetries = retries, ModelRetryDelaySeconds = retryDelaySeconds, MaxSpendPerDay = maxSpend,
    };

    private static ModelCallException Status(int status, string body = "") =>
        new(status, null, $"The model provider answered {status}: {body}");

    private static AIContent[] Answer(string text) =>
        [new TextContent(text), new UsageContent(new UsageDetails { InputTokenCount = 100, OutputTokenCount = 10 })];

    /// <summary>
    /// A kernel on a session whose history is past the compaction threshold, with one question left
    /// to answer: the summary calls are the ones that matter here, the steps only answer.
    /// </summary>
    private static async Task<KernelFixture> Fixture(
        Model primary, Model backup, KernelOptions? options = null, TimeProvider? time = null,
        ModelPrice? backupPrice = null, int backupWindow = 100_000)
    {
        var fx = await new KernelFixture(options: options ?? Options(), time: time, models: new ModelCatalog(
        [
            new ModelEntry("test", primary, 3_000, Fallbacks: ["backup"]),
            new ModelEntry("backup", backup, backupWindow, backupPrice),
        ])).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        for (var i = 0; i < 4; i++)
            await fx.Store.AppendMessagesAsync("s1", [new ChatMessage(ChatRole.User, new string('u', 900)),
                new ChatMessage(ChatRole.Assistant, new string('a', 900))]);
        await fx.Store.EnqueueAsync("s1", "user", "what color?");
        return fx;
    }

    private static Task<TurnResult> RunAsync(KernelFixture fx) => fx.Loop.RunTurnAsync("s1", fx.Collect, CancellationToken.None);

    [TestMethod]
    public async Task ATransientError_IsRetriedOnTheSameModel_BeforeSummarizing()
    {
        var primary = new Model().Fail(Status(503));
        primary.Summary.Reply(Answer("SUMMARY: the user likes blue."));
        primary.Steps.ReplyText("Blue.");
        var backup = new Model();
        using var fx = await Fixture(primary, backup);

        var result = await RunAsync(fx);

        Assert.AreEqual("Blue.", result.Reply);
        Assert.AreEqual("SUMMARY: the user likes blue.", (await fx.Store.GetSessionAsync("s1"))!.Summary);
        Assert.AreEqual(2, primary.SummaryCalls, "the first try and one retry");
        Assert.AreEqual(0, backup.SummaryCalls);
        Assert.IsEmpty(fx.Events.OfType<ModelFallback>());
    }

    [TestMethod]
    public async Task AFallback_Summarizes_WhenTheSessionsModelIsDown()
    {
        var primary = new Model().Fail(Status(529, "overloaded_error")).Fail(Status(503)).Fail(Status(502));
        primary.Steps.ReplyText("Blue.");
        var backup = new Model();
        backup.Summary.Reply(Answer("SUMMARY: written by the backup."));
        using var fx = await Fixture(primary, backup);

        var result = await RunAsync(fx);

        Assert.AreEqual("Blue.", result.Reply);
        Assert.AreEqual("SUMMARY: written by the backup.", (await fx.Store.GetSessionAsync("s1"))!.Summary);
        Assert.AreEqual(3, primary.SummaryCalls, "the first try and two retries");
        Assert.AreEqual(1, backup.SummaryCalls);
    }

    [TestMethod]
    public async Task ASummaryByAFallback_IsRecordedUnderTheModelThatAnswered()
    {
        var primary = new Model().Fail(Status(503)).Fail(Status(503)).Fail(Status(503));
        primary.Steps.ReplyText("Blue.");
        var backup = new Model();
        backup.Summary.Reply(Answer("SUMMARY: written by the backup."));
        using var fx = await Fixture(primary, backup);

        await RunAsync(fx);

        var row = (await fx.Store.GetUsageTotalsAsync(Start.AddYears(-1), byModel: true)).Single();
        Assert.AreEqual(("backup", 1L, 1L), (row.Model, row.Calls, row.FallbackCalls), "one call, standing in for another model");
        Assert.AreEqual("test", (await fx.Store.GetSessionAsync("s1"))!.Model, "the session keeps its alias");
    }

    [TestMethod]
    public async Task AFallbackWithTooSmallAContextWindow_IsSkipped_ForTheSummary()
    {
        var primary = new Model().Fail(Status(503)).Fail(Status(503)).Fail(Status(503));
        primary.Steps.ReplyText("Blue.");
        var backup = new Model();
        backup.Summary.Reply(Answer("SUMMARY: no room here."));
        using var fx = await Fixture(primary, backup, backupWindow: 10);

        var result = await RunAsync(fx);

        Assert.AreEqual("Blue.", result.Reply, "the run goes on");
        Assert.AreEqual(0, backup.SummaryCalls, "the summary itself is past its context window");
        Assert.IsNull((await fx.Store.GetSessionAsync("s1"))!.Summary);
    }

    [TestMethod]
    public async Task APricedFallback_IsSkipped_WhenTheSpendCapStopsItsSummary()
    {
        var primary = new Model().Fail(Status(503)).Fail(Status(503)).Fail(Status(503));
        primary.Steps.ReplyText("Blue.");
        var backup = new Model();
        backup.Summary.Reply(Answer("SUMMARY: expensive."));
        using var fx = await Fixture(primary, backup, Options(maxSpend: 0), backupPrice: new ModelPrice(1, 1));

        await RunAsync(fx);

        Assert.AreEqual(0, backup.SummaryCalls, "the daily spend cap stops a priced fallback");
        Assert.IsNull((await fx.Store.GetSessionAsync("s1"))!.Summary);
    }

    [TestMethod]
    public async Task AnUnknownError_InASummary_TriesNoOtherModel()
    {
        var primary = new Model().Fail(Status(400, "prompt is too long: 250000 tokens > 200000 maximum"));
        primary.Steps.ReplyText("Blue.");
        var backup = new Model();
        backup.Summary.Reply(Answer("SUMMARY: never asked for."));
        using var fx = await Fixture(primary, backup);

        var result = await RunAsync(fx);

        Assert.AreEqual("Blue.", result.Reply, "the run goes on");
        Assert.AreEqual(1, primary.SummaryCalls);
        Assert.AreEqual(0, backup.SummaryCalls, "another model would fail the same way");
        Assert.IsNull((await fx.Store.GetSessionAsync("s1"))!.Summary);
    }

    [TestMethod]
    public async Task AnEmptySummary_IsNotRetried()
    {
        var primary = new Model();
        primary.Summary.Reply([new UsageContent(new UsageDetails { InputTokenCount = 10, OutputTokenCount = 1 })]);
        primary.Steps.ReplyText("Blue.");
        var backup = new Model();
        backup.Summary.Reply(Answer("SUMMARY: never asked for."));
        using var fx = await Fixture(primary, backup);

        var result = await RunAsync(fx);

        Assert.AreEqual("Blue.", result.Reply);
        Assert.AreEqual(1, primary.SummaryCalls, "an empty summary is not a failure to try again");
        Assert.AreEqual(0, backup.SummaryCalls);
        Assert.IsNull((await fx.Store.GetSessionAsync("s1"))!.Summary);
    }

    [TestMethod]
    public async Task AHeldModel_IsNotCalledToSummarize()
    {
        var primary = new Model();
        primary.Summary.Reply(Answer("SUMMARY: never asked for."));
        var backup = new Model();
        backup.Steps.ReplyText("Blue.");
        backup.Summary.Reply(Answer("SUMMARY: written by the backup."));
        using var fx = await Fixture(primary, backup, time: new ManualTime(Start));
        fx.Loop.Health.Hold("test", TimeSpan.FromMinutes(5), "unavailable");

        await RunAsync(fx);

        Assert.AreEqual(0, primary.SummaryCalls, "the model is held out of its chain");
        Assert.AreEqual(1, backup.SummaryCalls);
        Assert.AreEqual("SUMMARY: written by the backup.", (await fx.Store.GetSessionAsync("s1"))!.Summary);
    }

    [TestMethod]
    public async Task ARefusedKey_InASummary_HoldsTheModelOutOfItsChain()
    {
        var primary = new Model().Fail(Status(401, "invalid x-api-key"));
        var backup = new Model();
        backup.Summary.Reply(Answer("SUMMARY: written by the backup."));
        backup.Steps.ReplyText("Blue."); // the model is held by then, so the step goes to the backup too
        using var fx = await Fixture(primary, backup, time: new ManualTime(Start));

        Assert.AreEqual("Blue.", (await RunAsync(fx)).Reply);

        Assert.AreEqual("refused by the provider (key or model id)", fx.Loop.Health.Held("test"), "the hold is the one every session reads");
        Assert.AreEqual(1, backup.SummaryCalls);
    }

    [TestMethod]
    public async Task AFallbackSummary_IsInvisible_InTheRunsEventsAndOutcome()
    {
        var primary = new Model().Fail(Status(503)).Fail(Status(503)).Fail(Status(503));
        primary.Steps.ReplyText("Blue.");
        var backup = new Model();
        backup.Summary.Reply(Answer("SUMMARY: written by the backup."));
        using var fx = await Fixture(primary, backup);

        var result = await RunAsync(fx);

        Assert.AreEqual(1, backup.SummaryCalls, "the backup did stand in");
        Assert.IsEmpty(fx.Events.OfType<ModelFallback>(), "no event for a summary that stood in");
        Assert.HasCount(1, fx.Events.OfType<TextDelta>());
        Assert.AreEqual("Blue.", fx.Events.OfType<TextDelta>().Single().Text, "the summary is never shown as text");
        Assert.IsNull(result.Fallback, "the outcome says nothing about the model that stood in");
        Assert.AreEqual("Blue.", result.Outcome);
    }

    [TestMethod]
    public async Task WhenEveryModelFails_TheHistoryIsLeftAsItWas_AndTheRunAnswers()
    {
        var primary = new Model().Fail(Status(503)).Fail(Status(503)).Fail(Status(503));
        primary.Steps.ReplyText("Blue.");
        var backup = new Model().Fail(Status(503)).Fail(Status(503)).Fail(Status(503));
        using var fx = await Fixture(primary, backup);

        var result = await RunAsync(fx);

        Assert.AreEqual("Blue.", result.Reply);
        Assert.IsNull(result.Error);
        Assert.IsNull((await fx.Store.GetSessionAsync("s1"))!.Summary);
        var all = await fx.Store.GetMessagesAsync("s1", includeCompacted: true);
        Assert.HasCount(10, all, "nothing was compacted away");
        Assert.IsFalse(all.Any(m => m.Compacted));
        Assert.AreEqual(3, primary.SummaryCalls);
        Assert.AreEqual(3, backup.SummaryCalls);
    }

    [TestMethod]
    public async Task ACancelledRun_StopsAtOnce_InItsWaitBetweenTries()
    {
        var stop = new CancellationTokenSource();
        var primary = new Model().Fail(Status(503), stop.Cancel);
        primary.Steps.ReplyText("Blue.");
        var backup = new Model();
        backup.Summary.Reply(Answer("SUMMARY: never."));
        // A long wait between the tries: the stop lands inside it, and nothing waits it out.
        using var fx = await Fixture(primary, backup, Options(retryDelaySeconds: 30), time: new ManualTime(Start));

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await fx.Loop.RunTurnAsync("s1", fx.Collect, stop.Token));

        Assert.AreEqual(1, primary.SummaryCalls, "no retry and no fallback: the run stopped");
        Assert.AreEqual(0, backup.SummaryCalls);
        Assert.IsNull((await fx.Store.GetSessionAsync("s1"))!.Summary);
    }

    /// <summary>
    /// A model as the compaction tests need one: its steps stream from <see cref="Steps"/>, its
    /// summaries come from <see cref="Summary"/>, and the failures queued in <see cref="Fail"/> are
    /// thrown by the summary calls only, as a model that answers steps but is down for summaries.
    /// </summary>
    private sealed class Model : IChatClient
    {
        private readonly Queue<(Exception Failure, Action? WhenCalled)> _failures = new();

        public ScriptedChatClient Steps { get; } = new();

        public ScriptedChatClient Summary { get; } = new();

        public int SummaryCalls { get; private set; }

        public Model Fail(Exception failure, Action? whenCalled = null)
        {
            _failures.Enqueue((failure, whenCalled));
            return this;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            SummaryCalls++;
            if (_failures.Count > 0)
            {
                var (failure, whenCalled) = _failures.Dequeue();
                whenCalled?.Invoke();
                throw failure;
            }
            return Summary.GetResponseAsync(messages, options, cancellationToken);
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Steps.GetStreamingResponseAsync(messages, options, cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
