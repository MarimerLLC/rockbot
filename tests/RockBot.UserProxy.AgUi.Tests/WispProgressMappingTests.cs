using System.Text.Json;
using AGUI.Abstractions;
using RockBot.UserProxy.AgUi;

namespace RockBot.UserProxy.AgUi.Tests;

/// <summary>
/// A wisp's steps over AG-UI (#933): each step's call is started once, its re-reported item count
/// is progress text, and its plan is kept under its own key. Its own start and finish are custom
/// events on the same thread (#947), including a quick wisp's finish with no start before it.
/// </summary>
[TestClass]
public sealed class WispProgressMappingTests
{
    private static AgentReply Reply(string content, ToolCallInfo call) => new()
    {
        Content = content,
        SessionId = "agui-session",
        AgentName = "wisp-0123456789a",
        IsFinal = false,
        ToolCall = call,
        Source = ReplySource.Wisp("wisp-0123456789a"),
    };

    private static readonly ToolCallInfo Fetch = new()
    {
        ToolCallId = "wisp-0123456789a:fetch", ToolCallName = "fetch", Phase = ToolCallPhase.Started, ArgsSummary = "web_browse",
    };

    [TestMethod]
    public void AStepsRepeatedStart_IsProgressText_NotASecondToolCallStart()
    {
        var mapper = new TurnEventMapper("agui-session", "run-1");

        var first = mapper.Progress(Reply("fetch: web_browse", Fetch), "notify-progress-wisp-0123456789a");
        var again = mapper.Progress(Reply("fetch: item 12 of 40 · 1 failed", Fetch), "notify-progress-wisp-0123456789a");
        var done = mapper.Progress(Reply("fetch finished", Fetch with { Phase = ToolCallPhase.Finished, Result = "item 40 of 40 · 1 failed" }),
            "notify-progress-wisp-0123456789a");
        var restarted = mapper.Progress(Reply("fetch: web_browse", Fetch), "notify-progress-wisp-0123456789a");

        Assert.IsInstanceOfType<ToolCallStartEvent>(first[0]);
        var snapshot = (ActivitySnapshotEvent)again.Single();
        StringAssert.Contains(snapshot.Content.GetProperty("text").GetString(), "item 12 of 40");
        Assert.IsInstanceOfType<ToolCallResultEvent>(done.Single());
        Assert.IsInstanceOfType<ToolCallStartEvent>(restarted[0], "a call that finished may start again under the same id");
    }

    private static WispStarted Started(string wispId = "wisp-0123456789a") => new()
    {
        WispId = wispId,
        BatchId = "batch-7",
        ThreadId = "agui-session",
        Description = "Summarize the unread mail",
        StartedByKind = "schedule",
        StartedByName = "morning-mail",
        ParentToolCallId = "c9",
        StepCount = 3,
        StartedAt = DateTimeOffset.Parse("2026-11-14T09:00:00Z"),
    };

    private static WispFinished Finished(string wispId = "wisp-0123456789a") => new()
    {
        WispId = wispId,
        BatchId = "batch-7",
        ThreadId = "agui-session",
        Description = "Summarize the unread mail",
        StartedByKind = "schedule",
        StartedByName = "morning-mail",
        ParentToolCallId = "c9",
        StepCount = 3,
        Succeeded = false,
        StepsCompleted = 1,
        DurationMs = 3200,
        FailedStepId = "fetch",
        FailureCategory = "Timeout",
        FailedToolName = "web_browse",
        Error = "timed out after 30 s",
        GuardSkippedSteps = ["send"],
        ForEach = [new WispForEachTally { StepId = "fetch", Total = 40, Succeeded = 38, Failed = 1, Skipped = 1 }],
        StartedAt = DateTimeOffset.Parse("2026-11-14T09:00:00Z"),
        FinishedAt = DateTimeOffset.Parse("2026-11-14T09:00:03Z"),
    };

    /// <summary>The <c>value</c> of a <c>CUSTOM</c> event.</summary>
    private static JsonElement Value(BaseEvent e) => ((CustomEvent)e).Value!.Value;

    [TestMethod]
    public void AWispStarted_IsACustomEventNamingTheBatchAndWhoStartedIt()
    {
        var started = Started();

        var e = new TurnEventMapper("agui-session", "run-1").WispStarted(started);

        Assert.IsInstanceOfType<CustomEvent>(e);
        Assert.AreEqual(TurnEventMapper.CustomNames.WispStarted, ((CustomEvent)e).Name);
        Assert.AreEqual("rockbot.wisp.started", ((CustomEvent)e).Name);
        Assert.AreEqual(started.StartedAt.ToUnixTimeMilliseconds(), e.Timestamp);

        var value = Value(e);
        Assert.AreEqual("wisp-0123456789a", value.GetProperty("wispId").GetString());
        Assert.AreEqual("batch-7", value.GetProperty("batchId").GetString());
        Assert.AreEqual("Summarize the unread mail", value.GetProperty("description").GetString());
        Assert.AreEqual("schedule", value.GetProperty("startedByKind").GetString());
        Assert.AreEqual("morning-mail", value.GetProperty("startedByName").GetString());
        Assert.AreEqual("c9", value.GetProperty("parentToolCallId").GetString());
        Assert.AreEqual(3, value.GetProperty("stepCount").GetInt32());
        Assert.IsFalse(value.TryGetProperty("savedFrom", out _), "a null field is left out");
    }

    [TestMethod]
    public void AWispFinished_SaysHowItEnded_WithTheTalliesOfEachForEachStep()
    {
        var finished = Finished();

        var e = new TurnEventMapper("agui-session", "run-1").WispFinished(finished);

        Assert.AreEqual(TurnEventMapper.CustomNames.WispFinished, ((CustomEvent)e).Name);
        Assert.AreEqual("rockbot.wisp.finished", ((CustomEvent)e).Name);
        Assert.AreEqual(finished.FinishedAt.ToUnixTimeMilliseconds(), e.Timestamp);

        var value = Value(e);
        Assert.AreEqual("wisp-0123456789a", value.GetProperty("wispId").GetString());
        Assert.AreEqual("batch-7", value.GetProperty("batchId").GetString());
        Assert.IsFalse(value.GetProperty("succeeded").GetBoolean());
        Assert.AreEqual(1, value.GetProperty("stepsCompleted").GetInt32());
        Assert.AreEqual(3200, value.GetProperty("durationMs").GetInt32());
        Assert.AreEqual("fetch", value.GetProperty("failedStepId").GetString());
        Assert.AreEqual("Timeout", value.GetProperty("failureCategory").GetString());
        Assert.AreEqual("web_browse", value.GetProperty("failedToolName").GetString());
        Assert.AreEqual("timed out after 30 s", value.GetProperty("error").GetString());
        Assert.AreEqual("send", value.GetProperty("guardSkippedSteps")[0].GetString());
        var tally = value.GetProperty("forEach")[0];
        Assert.AreEqual(("fetch", 40, 38, 1), (tally.GetProperty("stepId").GetString(), tally.GetProperty("total").GetInt32(),
            tally.GetProperty("succeeded").GetInt32(), tally.GetProperty("failed").GetInt32()));
    }

    [TestMethod]
    public void AQuickWispsFinish_MapsOnItsOwn_WithNothingBeforeIt()
    {
        // Under a second, so no WispStarted was ever sent: the finish carries everything anyway.
        var mapper = new TurnEventMapper("agui-session", "run-1");
        var finished = new WispFinished
        {
            WispId = "wisp-quick",
            BatchId = "batch-7",
            ThreadId = "agui-session",
            Description = "Summarize the unread mail",
            StartedByKind = "user",
            StepCount = 3,
            Succeeded = true,
            StepsCompleted = 3,
            DurationMs = 400,
            StartedAt = DateTimeOffset.Parse("2026-11-14T09:00:00Z"),
            FinishedAt = DateTimeOffset.Parse("2026-11-14T09:00:00Z"),
        };

        // No plan was ever kept for it, so the finish is the only event.
        var events = NotifyEvents.WispFinished(mapper, finished).ToList();

        var e = events.Single();
        Assert.AreEqual(TurnEventMapper.CustomNames.WispFinished, ((CustomEvent)e).Name);
        var value = Value(e);
        Assert.AreEqual("wisp-quick", value.GetProperty("wispId").GetString());
        Assert.IsTrue(value.GetProperty("succeeded").GetBoolean());
        Assert.AreEqual(400, value.GetProperty("durationMs").GetInt32());
        Assert.IsFalse(value.TryGetProperty("failedStepId", out _));
        Assert.IsFalse(value.TryGetProperty("forEach", out _));
    }

    [TestMethod]
    public void AWispsPlan_IsKeyedByItsId_AndForgotten()
    {
        var mapper = new TurnEventMapper("agui-session", "run-1");
        mapper.PlanSnapshot(new PlanSnapshot
        {
            ThreadId = "agui-session",
            Source = ReplySource.Wisp("wisp-0123456789a"),
            Items = [new PlanItem { Id = "fetch", Description = "fetch · web_browse", Status = "in_progress" }],
        });

        var state = (StateSnapshotEvent)mapper.ForgetPlan("wisp-0123456789a")!;

        Assert.IsNotNull(state, "the wisp's list was kept under its id, not the primary key");
        Assert.IsNull(mapper.ForgetPlan("wisp-0123456789a"));
    }
}
