using RockBot.UserProxy.Blazor.Services;
using RockBot.UserProxy.ChatState;

namespace RockBot.UserProxy.Blazor.Tests;

/// <summary>How the activity panel's Wisps tab groups and words wisps, and links them to other cards (#933).</summary>
[TestClass]
public sealed class WispActivityViewTests
{
    private static readonly DateTime T0 = new(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);

    private static WispRunStarted Started(string id, string batch, string? kind = "user", string? name = null, double at = 0, string? retryOf = null) =>
        new(new WispStarted
        {
            WispId = id, BatchId = batch, ThreadId = "blazor-session", Description = $"wisp {id}",
            StartedByKind = kind, StartedByName = name, RetryOf = retryOf, StepCount = 2, StartedAt = T0.AddSeconds(at),
        }) { Timestamp = T0.AddSeconds(at), MessageId = $"log-{id}" };

    private static WispRunFinished Finished(string id, string batch, bool ok = true, string? kind = "user", string? name = null, double at = 5, string? retryOf = null) =>
        new(new WispFinished
        {
            WispId = id, BatchId = batch, ThreadId = "blazor-session", Description = $"wisp {id}",
            StartedByKind = kind, StartedByName = name, RetryOf = retryOf, StepCount = 2,
            Succeeded = ok, StepsCompleted = ok ? 2 : 1, DurationMs = 4200,
            FailedStepId = ok ? null : "fetch", FailureCategory = ok ? null : "Timeout", FailedToolName = ok ? null : "web_browse",
            GuardSkippedSteps = ["notify"],
            ForEach = [new WispForEachTally { StepId = "fetch", Total = 40, Succeeded = 38, Failed = 2 }],
            StartedAt = T0, FinishedAt = T0.AddSeconds(at),
        }) { Timestamp = T0.AddSeconds(at) };

    private static ActivityDigest Digest(params ChatEvent[] events) =>
        ActivityDigest.From(ChatReducer.Replay(events), T0.AddSeconds(30), maxFinished: 10);

    [TestMethod]
    public void Batches_GroupWispsFromOneCall_RunningFirst()
    {
        var digest = Digest(
            Started("wisp-a", "batch-1"), Started("wisp-b", "batch-1"), Started("wisp-c", "batch-1"),
            Finished("wisp-b", "batch-1", ok: false),
            Started("wisp-d", "batch-2"), Finished("wisp-d", "batch-2"));

        var (running, finished) = WispActivityView.Batches(digest.Wisps);

        var batch = running.Single();
        Assert.AreEqual(3, batch.Items.Count, "a batch stays together while any of it runs");
        Assert.AreEqual("batch of 3 · 2 running · 1 failed", batch.Header);
        Assert.AreEqual("wisp-d", finished.Single().Items.Single().AgentName, "a batch of one is a plain card");
    }

    [TestMethod]
    public void ABatchsHeader_CountsTheWholeBatch_NotJustTheMembersStillListed()
    {
        // Ten wisps, nine finished (two failed), one still running; the digest keeps two finished.
        var events = new List<ChatEvent>();
        for (var i = 0; i < 10; i++)
            events.Add(Started($"wisp-{i}", "batch-1", at: i));
        for (var i = 0; i < 9; i++)
            events.Add(Finished($"wisp-{i}", "batch-1", ok: i >= 2, at: 20 + i));
        var digest = ActivityDigest.From(ChatReducer.Replay(events), T0.AddSeconds(60), maxFinished: 2);

        var batch = WispActivityView.Batches(digest.Wisps, digest.WispBatches).Running.Single();

        Assert.AreEqual(3, batch.Items.Count);
        Assert.AreEqual("batch of 10 · 1 running · 2 failed", batch.Header);
    }

    [TestMethod]
    [DataRow("user", null, "Started by RockBot in this chat")]
    [DataRow("schedule", "morning-brief", "Started by schedule morning-brief")]
    [DataRow("gate", "morning-brief", "Gate of schedule morning-brief")]
    [DataRow("subagent", "abc123", "Started by subagent abc123")]
    [DataRow("worker", "def456", "Started by worker def456")]
    [DataRow(null, null, null)]
    public void StartedBy_SaysWhatStartedIt(string? kind, string? name, string? expected)
    {
        var view = new WispRunView { WispId = "w", BatchId = "b", Description = "d", StartedByKind = kind, StartedByName = name };

        Assert.AreEqual(expected, WispActivityView.StartedBy(view));
    }

    [TestMethod]
    public void ARetryLinksRun_ReachesTheCardsItem()
    {
        // #949: the link rides the events into the digest, so the card can offer it — linked while
        // the run it retries is still listed, plain text once the panel has trimmed it away.
        var digest = Digest(
            Started("wisp-a", "batch-1"), Finished("wisp-a", "batch-1", ok: false, at: 5),
            Started("wisp-b", "batch-2", retryOf: "wisp-a"), Finished("wisp-b", "batch-2", retryOf: "wisp-a", at: 10));

        var retry = digest.Wisps.Finished.Single(i => i.Wisp?.WispId == "wisp-b");
        Assert.AreEqual("wisp-a", retry.Wisp?.RetryOf);

        // Both runs are still listed, so the panel links the retry back to the run it retries.
        // A logged wisp is listed under its log's id; the wisp id is what ties them.
        Assert.IsNotNull(digest.Wisps.Finished.Concat(digest.Wisps.Running)
            .FirstOrDefault(i => string.Equals(i.Wisp?.WispId ?? i.AgentName, retry.Wisp!.RetryOf, StringComparison.Ordinal)));
    }

    [TestMethod]
    public void ASubagentsWisps_LinkBothWays()
    {
        var digest = Digest(
            Started("wisp-a", "batch-1", "subagent", "abc123"),
            Started("wisp-b", "batch-2", "worker", "def456"),
            Started("wisp-c", "batch-3"));

        var subagentWisp = digest.Wisps.Running.Single(i => i.AgentName == "wisp-a");
        Assert.AreEqual("subagent-abc123", WispActivityView.StartedByRunName(subagentWisp.Wisp));
        Assert.AreEqual("worker-def456", WispActivityView.StartedByRunName(digest.Wisps.Running.Single(i => i.AgentName == "wisp-b").Wisp));
        Assert.IsNull(WispActivityView.StartedByRunName(digest.Wisps.Running.Single(i => i.AgentName == "wisp-c").Wisp));

        Assert.AreEqual("wisp-a", WispActivityView.StartedByRun(digest, "subagent-abc123").Single().AgentName);
        Assert.AreEqual(0, WispActivityView.StartedByRun(digest, "subagent-zzz").Count);
    }

    [TestMethod]
    public void GateAndDreamWisps_AlsoBelongOnBackgroundTasks()
    {
        var digest = Digest(
            Started("wisp-gate", "batch-1", "gate", "morning-brief"),
            Finished("wisp-dream", "batch-2", kind: "dream"),
            Started("wisp-user", "batch-3"));

        var background = WispActivityView.Background(digest);

        Assert.AreEqual("wisp-gate", background.Running.Single().AgentName);
        Assert.AreEqual("wisp-dream", background.Finished.Single().AgentName);
    }

    [TestMethod]
    public void FinishedDetails_ListTheFailingToolSkipsItemsAndLength()
    {
        var digest = Digest(Started("wisp-a", "batch-1"), Finished("wisp-a", "batch-1", ok: false));
        var wisp = digest.Wisps.Finished.Single().Wisp!;

        CollectionAssert.AreEqual(
            new[] { "Failing tool: web_browse", "Skipped by when: notify", "fetch: 38 of 40 ok · 2 failed", "1 of 2 steps · 4.2 s" },
            WispActivityView.FinishedDetails(wisp.Finished).ToArray());
        Assert.AreEqual(0, WispActivityView.FinishedDetails(null).Count);
    }
}
