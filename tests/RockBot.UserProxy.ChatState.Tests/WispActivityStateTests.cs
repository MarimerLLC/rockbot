using static RockBot.UserProxy.ChatState.Tests.ChatEventFixtures;

namespace RockBot.UserProxy.ChatState.Tests;

/// <summary>
/// Running wisps in the chat state and the activity digest (#933): a wisp's log opens on its start,
/// its steps land in it as tool-call cards, its step list is its plan, and its end closes it.
/// </summary>
[TestClass]
public sealed class WispActivityStateTests
{
    private const string WispId = "wisp-0123456789a";

    private static WispRunStarted Started(double at, string wispId = WispId, string batch = "batch-1", string? retryOf = null) =>
        new(new WispStarted
        {
            WispId = wispId, BatchId = batch, ThreadId = Session, Description = "check mail",
            SavedFrom = "mail/unread.json", StartedByKind = "subagent", StartedByName = "abc",
            RetryOf = retryOf, StepCount = 2, StartedAt = At(at),
        }) { Timestamp = At(at), MessageId = $"log-{wispId}" };

    private static WispRunFinished Finished(double at, bool succeeded = true, string wispId = WispId, string? retryOf = null) =>
        new(new WispFinished
        {
            WispId = wispId, BatchId = "batch-1", ThreadId = Session, Description = "check mail", StepCount = 2,
            Succeeded = succeeded, StepsCompleted = succeeded ? 2 : 1, DurationMs = 3200,
            FailedStepId = succeeded ? null : "fetch", FailureCategory = succeeded ? null : "Timeout",
            Error = succeeded ? null : "the server took too long",
            RetryOf = retryOf,
            StartedAt = At(0), FinishedAt = At(at),
        }) { Timestamp = At(at), MessageId = $"done-{wispId}" };

    private static ToolCallReported Card(string step, string phase, double at) =>
        new(MessageCategory.WispActivity, WispId,
            new ToolCallInfo { ToolCallId = $"{WispId}:{step}", ToolCallName = step, Phase = phase, ArgsSummary = "mail__search_messages" },
            $"{step} {phase}") { Timestamp = At(at) };

    private static PlanSnapshotReceived Plan(double at, string firstStatus = PlanItemStatus.InProgress) =>
        new(new PlanSnapshot
        {
            ThreadId = Session,
            Source = ReplySource.Wisp(WispId),
            Items =
            [
                new PlanItem { Id = "search", Description = "search · mail__search_messages", Status = firstStatus },
                new PlanItem { Id = "fetch", Description = "fetch · web_browse", Status = PlanItemStatus.Pending },
            ],
        }) { Timestamp = At(at) };

    [TestMethod]
    public void AWispReply_IsWispActivity()
    {
        Assert.AreEqual(MessageCategory.WispActivity, ReplyCategories.FromSource(ReplySource.Wisp(WispId), Session, isFinal: false));
        Assert.AreEqual(WispId, ChatReducer.LogAgentName(ReplySource.Wisp(WispId), "anything"),
            "the log is named by the wisp id, which already reads wisp-…");
        Assert.AreEqual(WispId, PlanItemStatus.KeyFor(ReplySource.Wisp(WispId)));
    }

    [TestMethod]
    public void ARetryRun_KeepsTheRunItRetriesInState()
    {
        // #949: the link survives start and end, so the panel can offer it once the run is over.
        var running = ChatReducer.Replay([Started(0, retryOf: "wisp-failed00000")]);
        Assert.AreEqual("wisp-failed00000", running.Wisps[WispId].RetryOf);

        var done = ChatReducer.Replay([Started(0, retryOf: "wisp-failed00000"), Finished(2, retryOf: "wisp-failed00000")]);
        Assert.AreEqual("wisp-failed00000", done.Wisps[WispId].RetryOf);
    }

    [TestMethod]
    public void StartedThenFinished_OpensAndClosesItsLog_WithItsStepsAndPlan()
    {
        var running = ChatReducer.Replay([Started(0), Plan(1), Card("search", ToolCallPhase.Started, 2)]);

        var item = ActivityDigest.From(running, At(3)).Wisps.Running.Single();
        Assert.AreEqual(ActivityKind.Wisp, item.Kind);
        Assert.AreEqual("mail/unread.json", item.DisplayName, "a saved wisp is named by its saved name");
        Assert.AreEqual("batch-1", item.Wisp?.BatchId);
        Assert.AreEqual("subagent", item.Wisp?.StartedByKind);
        Assert.AreEqual("search · mail__search_messages", item.Plan?.CurrentItem?.Description);
        Assert.AreEqual(1, item.Log!.ActivityLogEntries.Count(e => e.ToolCall is not null));
        Assert.AreEqual(WispId, running.ActiveStatusIndicators.Single().AgentName);

        var done = ChatReducer.Replay([Started(0), Plan(1), Card("search", ToolCallPhase.Started, 2), Finished(4)]);
        var finished = ActivityDigest.From(done, At(5)).Wisps.Finished.Single();
        Assert.IsFalse(finished.IsRunning);
        Assert.AreEqual("Finished in 3.2 s", finished.Status);
        Assert.IsFalse(done.Plans.ContainsKey(WispId), "its plan goes with it");
        Assert.IsTrue(done.Wisps[WispId].Finished!.Succeeded);
    }

    [TestMethod]
    public void AQuickWispsEnd_IsAmongTheRecentlyFinished_WithoutATranscriptMessage()
    {
        var state = ChatReducer.Replay([Finished(1, succeeded: false)]);

        var digest = ActivityDigest.From(state, At(2));
        Assert.AreEqual(0, digest.Wisps.Running.Count);
        var item = digest.Wisps.Finished.Single();
        Assert.AreEqual("Failed at fetch (Timeout): the server took too long", item.Status);
        Assert.AreEqual("check mail", item.DisplayName);
        Assert.AreEqual(WispId, item.Wisp?.WispId);
        Assert.AreEqual(0, state.Messages.Count, "quick lookups and gate runs don't pile up in the transcript");
    }

    [TestMethod]
    public void LateReports_ForAFinishedWisp_DontReopenItsLog()
    {
        var state = ChatReducer.Replay([Started(0), Finished(2), Card("fetch", ToolCallPhase.Finished, 3), Started(4)]);

        Assert.AreEqual(0, ActivityDigest.From(state, At(5)).Wisps.Running.Count);
        Assert.AreEqual(1, state.Messages.Count(m => m.Category == MessageCategory.WispActivity));
    }

    [TestMethod]
    public void AWispsPlan_DoesntReplaceTheUsersPlan()
    {
        var state = ChatReducer.Replay(
        [
            new TurnStarted("turn-1") { Timestamp = At(0) },
            new PlanSnapshotReceived(new PlanSnapshot
            {
                ThreadId = Session, RunId = "turn-1", Source = ReplySource.Primary,
                Items = [new PlanItem { Id = "1", Description = "answer", Status = PlanItemStatus.InProgress }],
            }) { Timestamp = At(1) },
            Started(2),
            Plan(3),
        ]);

        Assert.AreEqual("answer", state.Plans[ReplySourceKind.Primary].Items.Single().Description);
        Assert.AreEqual(2, state.Plans[WispId].Items.Count);
    }

    [TestMethod]
    public void ActiveStatusReconciled_KeepsRunningWisps_AndClosesOnesThatEnded()
    {
        var other = "wisp-ffffffffff0";
        var state = ChatReducer.Replay([Started(0), Started(1, other)]);

        state = ChatReducer.Apply(state, new ActiveStatusReconciled(new ActiveStatusResponse
        {
            Subagents = [],
            IsProcessing = false,
            Work =
            [
                new ActiveWorkItem { RunId = WispId, Kind = ReplySourceKind.Wisp, Description = "check mail", StartedAt = At(0), BatchId = "batch-1" },
                new ActiveWorkItem { RunId = "wisp-new000000", Kind = ReplySourceKind.Wisp, Description = "a wisp this view missed", StartedAt = At(2) },
            ],
        }) { Timestamp = At(3) }).State;

        var running = ActivityDigest.From(state, At(4)).Wisps.Running.Select(i => i.AgentName).ToList();
        CollectionAssert.AreEquivalent(new[] { WispId, "wisp-new000000" }, running,
            "the listed wisps run, one is seeded, and the one no longer listed is closed");
        Assert.AreEqual(0, ActivityDigest.From(state, At(4)).Subagents.Running.Count, "a wisp isn't shown as a subagent");
        Assert.AreEqual("wisp-new000000", state.Wisps["wisp-new000000"].BatchId, "seeded with its own id when the agent gave no batch");
    }

    [TestMethod]
    public void AfterAReload_ReconciledWisps_KeepTheirBatch()
    {
        // #933: the view didn't see these wisps start; the status snapshot still says which batch.
        var state = ChatReducer.Apply(ChatViewState.Empty, new ActiveStatusReconciled(new ActiveStatusResponse
        {
            Subagents = [],
            IsProcessing = false,
            Work =
            [
                new ActiveWorkItem { RunId = "wisp-a", Kind = ReplySourceKind.Wisp, Description = "first", StartedAt = At(0), BatchId = "batch-9" },
                new ActiveWorkItem { RunId = "wisp-b", Kind = ReplySourceKind.Wisp, Description = "second", StartedAt = At(0), BatchId = "batch-9" },
            ],
        }) { Timestamp = At(1) }).State;

        var digest = ActivityDigest.From(state, At(2));
        Assert.IsTrue(digest.Wisps.Running.All(i => i.Wisp?.BatchId == "batch-9"));
        Assert.AreEqual(2, digest.WispBatches["batch-9"].Total);
    }
}
