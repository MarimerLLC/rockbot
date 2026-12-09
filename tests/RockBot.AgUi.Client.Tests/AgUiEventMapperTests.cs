using System.Text.Json;
using AGUI.Abstractions;
using RockBot.UserProxy;
using RockBot.UserProxy.AgUi;
using RockBot.UserProxy.ChatState;

namespace RockBot.AgUi.Client.Tests;

/// <summary>
/// The AG-UI-event to chat-event mapping, over recorded streams: the chat events each produces,
/// and the chat a view ends up with when <see cref="ChatReducer"/> folds them.
/// </summary>
[TestClass]
public sealed class AgUiEventMapperTests
{
    private const string Thread = Recorded.Thread;

    private static async Task<List<ChatEvent>> MapAsync(AgUiEventMapper mapper, string sse)
    {
        var mapped = new List<ChatEvent>();
        foreach (var e in await Recorded.EventsAsync(sse))
            mapped.AddRange(mapper.Map(e));
        return mapped;
    }

    /// <summary>The chat after a turn: what the client applies when it sends, then the run's own events.</summary>
    private static async Task<(List<ChatEvent> Events, ChatViewState State)> RunAsync(
        string runId, string text, string sse, ChatViewState? from = null)
    {
        var mapper = AgUiEventMapper.ForRun(Thread, runId);
        var events = await MapAsync(mapper, sse);
        events.AddRange(mapper.StreamEnded());
        var state = ChatReducer.Replay([.. AgUiEventMapper.BeginTurn(Thread, runId, text, "me"), .. events], from);
        return (events, state);
    }

    // ── A run ────────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task Run_WithAToolCallAndAPlan_MapsToTheTurnsChatEvents()
    {
        var (events, _) = await RunAsync("run-1", "Hello", Recorded.RunWithToolCallAndPlan);

        CollectionAssert.AreEqual(
            new[]
            {
                typeof(TurnHeartbeat),            // rockbot.agent_run_started
                typeof(TurnProgress),             // ACTIVITY_SNAPSHOT
                typeof(PlanSnapshotReceived), // STATE_SNAPSHOT
                typeof(ToolCallReported),         // TOOL_CALL_START
                typeof(ToolCallReported),         // TOOL_CALL_ARGS: the same call, with its arguments
                typeof(ToolCallReported),         // TOOL_CALL_RESULT
                typeof(PlanDeltaReceived),    // STATE_DELTA replace
                typeof(PlanDeltaReceived),    // STATE_DELTA add
                typeof(TurnEnded),                // the reply, its attachments and RUN_FINISHED, as one event
            },
            events.Select(e => e.GetType()).ToArray());

        var progress = events.OfType<TurnProgress>().Single();
        Assert.AreEqual("run-1", progress.TurnId);
        Assert.AreEqual("Thinking…", progress.Content);

        var snapshot = events.OfType<PlanSnapshotReceived>().Single().Snapshot;
        Assert.AreEqual(ReplySourceKind.Primary, snapshot.Source.Kind);
        Assert.AreEqual("run-1", snapshot.RunId, "the chat state only shows a primary plan that names its run");
        Assert.AreEqual(2, snapshot.Items.Count);

        var calls = events.OfType<ToolCallReported>().ToList();
        Assert.IsTrue(calls.All(c => c is { Category: MessageCategory.PrimaryProgress, AgentName: null }));
        Assert.IsTrue(calls.All(c => c.ToolCall is { ToolCallId: "call-633ad0ef", ToolCallName: "web_search" }));
        Assert.AreEqual(ToolCallPhase.Started, calls[0].ToolCall.Phase);
        Assert.AreEqual("query: Hello", calls[1].ToolCall.ArgsSummary);
        Assert.AreEqual(ToolCallPhase.Finished, calls[2].ToolCall.Phase);
        Assert.AreEqual("3 results", calls[2].ToolCall.Result);
        Assert.AreEqual(150, calls[2].ToolCall.DurationMs);

        var deltas = events.OfType<PlanDeltaReceived>().Select(d => d.Delta).ToList();
        Assert.AreEqual(("1", "completed"), (deltas[0].Item.Id, deltas[0].Item.Status));
        Assert.AreEqual(("3", "pending"), (deltas[1].Item.Id, deltas[1].Item.Status));
        Assert.IsTrue(deltas.All(d => d.RunId == "run-1"));

        var ended = events.OfType<TurnEnded>().Single();
        Assert.AreEqual(TurnOutcome.Completed, ended.Outcome);
        Assert.AreEqual("run-1", ended.TurnId);
        Assert.AreEqual("2f3dead3", ended.MessageId, "the chat message keeps the AG-UI message id, which feedback would name");
        Assert.AreEqual("Echo: Hello", ended.Reply!.Content);
        Assert.AreEqual("RockBot", ended.Reply.AgentName);
        Assert.AreEqual("charts/q3 sales.png", ended.Reply.Attachments!.Single().Path);

        // Events carry the time the proxy stamped, so a recording always maps the same way.
        Assert.AreEqual(DateTimeOffset.FromUnixTimeMilliseconds(1794689046329).UtcDateTime, ended.Timestamp);
    }

    [TestMethod]
    public async Task Run_WithAToolCallAndAPlan_ReducesToTheChatAViewShows()
    {
        var (_, state) = await RunAsync("run-1", "Hello", Recorded.RunWithToolCallAndPlan);

        Assert.IsNull(state.CurrentTurn, "the run ended, so the chat is no longer busy");
        Assert.IsFalse(state.HasOpenActivityLog);

        CollectionAssert.AreEqual(
            new[] { MessageCategory.UserInput, MessageCategory.PrimaryProgress, MessageCategory.PrimaryFinal },
            state.Messages.Select(m => m.Category).ToArray());

        var log = state.Messages[1];
        Assert.IsTrue(log.IsActivityLog);
        Assert.AreEqual(2, log.ActivityLogEntries.Count, "the progress line, and one entry for the tool call's three reports");
        var call = log.ActivityLogEntries[1].ToolCall!;
        Assert.AreEqual(ToolCallPhase.Finished, call.Phase);
        Assert.AreEqual("query: Hello", call.ArgsSummary, "the arguments from the call's start are kept on its result");
        Assert.AreEqual("web_search finished (150 ms)", log.ActivityLogEntries[1].Content);

        var plan = state.Plans[ReplySourceKind.Primary];
        CollectionAssert.AreEqual(
            new[] { "1:completed", "2:pending", "3:pending" },
            plan.Items.Select(i => $"{i.Id}:{i.Status}").ToArray());

        var reply = state.Messages[2];
        Assert.AreEqual("Echo: Hello", reply.Content);
        Assert.AreEqual("image/png", reply.Attachments!.Single().Mime);
    }

    // ── Plans, under the state key "plans" ────────────────────────────────────

    [TestMethod]
    public void Plan_FromTheProxy_IsReadFromPlans()
    {
        var proxy = new RockBot.UserProxy.AgUi.TurnEventMapper(Thread, "run-1");
        var mapper = AgUiEventMapper.ForRun(Thread, "run-1");
        mapper.Map(new RunStartedEvent { ThreadId = Thread, RunId = "run-1" });

        var set = mapper.Map(proxy.PlanSnapshot(new PlanSnapshot
        {
            ThreadId = Thread, RunId = "run-1", Source = ReplySource.Primary,
            Items = [PlanStep("1", "pending"), PlanStep("2", "pending")],
        }));
        var done = mapper.Map(proxy.PlanDelta(new PlanDelta
        {
            ThreadId = Thread, RunId = "run-1", Source = ReplySource.Primary, Item = PlanStep("1", "completed"),
        }));

        Assert.AreEqual(2, set.OfType<PlanSnapshotReceived>().Single().Snapshot.Items.Count);
        Assert.AreEqual("completed", done.OfType<PlanDeltaReceived>().Single().Delta.Item.Status);
    }

    [TestMethod]
    public void Plan_UnderAnotherStateKey_IsIgnored()
    {
        // #931: "taskLists" was the key before #921; the client reads "plans" only.
        var mapper = AgUiEventMapper.ForRun(Thread, "run-1");
        mapper.Map(new RunStartedEvent { ThreadId = Thread, RunId = "run-1" });

        var set = mapper.Map(new StateSnapshotEvent
        {
            Snapshot = JsonDocument.Parse("""{"taskLists":{"primary":[{"id":"1","description":"Read","status":"pending"}]}}""").RootElement.Clone(),
        });
        var done = mapper.Map(new StateDeltaEvent
        {
            Delta = JsonDocument.Parse("""[{"op":"replace","path":"/taskLists/primary/0","value":{"id":"1","description":"Read","status":"completed"}}]""").RootElement.Clone(),
        });

        Assert.AreEqual(0, set.OfType<PlanSnapshotReceived>().Count());
        Assert.AreEqual(0, done.OfType<PlanDeltaReceived>().Count());
    }

    private static PlanItem PlanStep(string id, string status) => new() { Id = id, Description = "Step " + id, Status = status };

    [TestMethod]
    public async Task Run_RemembersTheUrlOfEachAttachment()
    {
        var mapper = AgUiEventMapper.ForRun(Thread, "run-1");
        await MapAsync(mapper, Recorded.RunWithToolCallAndPlan);

        Assert.AreEqual("/attachments/charts/q3%20sales.png", mapper.AttachmentUrls["charts/q3 sales.png"]);
    }

    [TestMethod]
    public async Task Run_ThatTheProxyStoppedWaitingFor_EndsAsTimedOut_AndTheLateReplyArrivesOnTheNotifyStream()
    {
        var mapper = AgUiEventMapper.ForRun(Thread, "run-silent");
        var run = await MapAsync(mapper, Recorded.RunThatTimedOut);

        var ended = (TurnEnded)run.Single();
        Assert.AreEqual(TurnOutcome.TimedOut, ended.Outcome);
        Assert.IsTrue(mapper.ReplyPending);

        var state = ChatReducer.Replay([.. AgUiEventMapper.BeginTurn(Thread, "run-silent", "silent", "me"), .. run]);
        Assert.IsNull(state.CurrentTurn, "the user can type again");
        Assert.AreEqual("No reply received (timeout)", state.Messages[^1].Content);

        // The session tells the notify mapper which run that was; the stream's plan for it
        // is keyed "primary" and doesn't say.
        var notify = AgUiEventMapper.ForNotify(Thread);
        notify.LateRunId = "run-silent";
        var late = await MapAsync(notify, Recorded.NotifyLateReply);

        CollectionAssert.AreEqual(
            new[]
            {
                typeof(TurnHeartbeat), typeof(PlanSnapshotReceived), typeof(TurnHeartbeat),
                typeof(ReplyReceived), typeof(LateRunFinished),
            },
            late.Select(e => e.GetType()).ToArray());
        Assert.AreEqual("run-silent", late.OfType<PlanSnapshotReceived>().Single().Snapshot.RunId);

        var working = ChatReducer.Replay(late.Take(3), state);
        Assert.AreEqual("Reading the report", working.ThinkingMessage, "the agent is still at it, and says what it is doing");
        Assert.AreEqual(1, working.Plans[ReplySourceKind.Primary].Items.Count);

        var done = ChatReducer.Replay(late.Skip(3), working);
        Assert.IsNull(done.ThinkingMessage);
        var reply = done.Messages[^1];
        Assert.AreEqual(MessageCategory.PrimaryFinal, reply.Category);
        Assert.AreEqual("Sorry for the wait. Here it is.", reply.Content);
        Assert.AreEqual("late-1", reply.MessageId);
    }

    [TestMethod]
    [DataRow("agent_lost", TurnOutcome.AgentLost, "Lost contact with the agent: gone")]
    [DataRow("error", TurnOutcome.AgentError, "Error: gone")]
    [DataRow("proxy_stopping", TurnOutcome.Failed, "Error: gone")]
    [DataRow("interrupts_pending", TurnOutcome.Failed, "Error: gone")]
    public void RunError_EndsTheTurn_WithTheOutcomeItsCodeMeans(string code, TurnOutcome outcome, string shown)
    {
        var mapper = AgUiEventMapper.ForRun(Thread, "run-1");
        var ended = (TurnEnded)mapper.Map(new RunErrorEvent { Code = code, Message = "gone" }).Single();

        Assert.AreEqual(outcome, ended.Outcome);
        var state = ChatReducer.Replay([.. AgUiEventMapper.BeginTurn(Thread, "run-1", "Hi", "me"), ended]);
        Assert.IsNull(state.CurrentTurn);
        Assert.AreEqual(shown, state.Messages[^1].Content);
        Assert.IsTrue(state.Messages[^1].IsError);
    }

    [TestMethod]
    public void RunFinished_Cancelled_EndsTheTurnAsCancelled()
    {
        var mapper = AgUiEventMapper.ForRun(Thread, "run-1");
        var ended = (TurnEnded)mapper.Map(new RunFinishedEvent
        {
            ThreadId = Thread, RunId = "run-1", Outcome = new RunFinishedCancelledOutcome(),
        }).Single();

        Assert.AreEqual(TurnOutcome.Cancelled, ended.Outcome);
    }

    [TestMethod]
    public void ARunWhoseStreamEndsWithoutATerminalEvent_FailsTheTurn_SoTheChatIsNotLeftBusy()
    {
        var mapper = AgUiEventMapper.ForRun(Thread, "run-1");
        mapper.Map(new RunStartedEvent { ThreadId = Thread, RunId = "run-1" });

        var ended = (TurnEnded)mapper.StreamEnded().Single();

        Assert.AreEqual(TurnOutcome.Failed, ended.Outcome);
        var state = ChatReducer.Replay([.. AgUiEventMapper.BeginTurn(Thread, "run-1", "Hi", "me"), ended]);
        Assert.IsNull(state.CurrentTurn);
        Assert.AreEqual(0, mapper.StreamEnded().Count, "only once");
    }

    [TestMethod]
    public async Task ARunThatEnded_MapsNothingMore()
    {
        var mapper = AgUiEventMapper.ForRun(Thread, "run-1");
        await MapAsync(mapper, Recorded.RunWithToolCallAndPlan);

        Assert.IsTrue(mapper.Ended);
        Assert.AreEqual(0, mapper.StreamEnded().Count);
        Assert.AreEqual(0, mapper.Map(new RunErrorEvent { Code = "error", Message = "late" }).Count);
    }

    // ── The notify stream ────────────────────────────────────────────────────

    [TestMethod]
    public async Task Notify_ASubagentsLifeAndAScheduledReport_MapToChatEvents()
    {
        var mapper = AgUiEventMapper.ForNotify(Thread);
        mapper.PrimaryAgentName = "RockBot";
        var events = await MapAsync(mapper, Recorded.NotifySubagentAndScheduledReply);

        CollectionAssert.AreEqual(
            new[]
            {
                typeof(ActivityReported),         // the subagent's progress
                typeof(SubagentRunStarted),
                typeof(PlanSnapshotReceived), // its plan
                typeof(ActivityReported),         // content.done: its log closes
                typeof(ReplyReceived),            // its result
                typeof(SubagentRunFinished),
                typeof(ReplyReceived),            // the schedule's report
            },
            events.Select(e => e.GetType()).ToArray());

        var progress = (ActivityReported)events[0];
        Assert.AreEqual(MessageCategory.SubagentActivity, progress.Category);
        Assert.AreEqual("subagent-t36d90f", progress.AgentName);
        Assert.AreEqual("Reading the price list", progress.Content);
        Assert.IsFalse(progress.IsCompletion);

        var started = ((SubagentRunStarted)events[1]).Started;
        Assert.AreEqual(("t36d90f", "subagent", "Research the vendors"), (started.SubagentRunId, started.Kind, started.Description));

        var list = ((PlanSnapshotReceived)events[2]).Snapshot;
        Assert.AreEqual((ReplySourceKind.Subagent, "t36d90f"), (list.Source.Kind, list.Source.RunId));

        Assert.IsTrue(((ActivityReported)events[3]).IsCompletion);

        var result = (ReplyReceived)events[4];
        Assert.AreEqual(MessageCategory.SubagentActivity, result.Category);
        Assert.AreEqual("subagent-t36d90f", result.Reply.AgentName);
        Assert.AreEqual("Vendor B is the cheapest by 12%.", result.Reply.Content,
            "work that started on this thread through this channel gets no origin line");
        Assert.AreEqual("Hello notify", result.Reply.Origin!.PromptSummary);

        Assert.AreEqual(SubagentOutcome.Success, ((SubagentRunFinished)events[5]).Finished.Outcome);

        var report = (ReplyReceived)events[6];
        Assert.AreEqual(MessageCategory.ScheduledUser, report.Category);
        Assert.AreEqual("scheduled", report.Reply.SessionId);
        Assert.AreEqual("scheduler", report.Reply.Origin!.Channel);
        StringAssert.StartsWith(report.Reply.Content, "> ↳ Re: \"Daily summary\"\n> started ");
        StringAssert.Contains(report.Reply.Content, " from scheduler · ");
        StringAssert.EndsWith(report.Reply.Content, "\n\n**Daily summary.** Nothing needs your attention today.");
    }

    [TestMethod]
    public async Task Notify_ASubagentsLifeAndAScheduledReport_ReduceToClosedLogsAndTwoMessages()
    {
        var mapper = AgUiEventMapper.ForNotify(Thread);
        mapper.PrimaryAgentName = "RockBot";
        var events = await MapAsync(mapper, Recorded.NotifySubagentAndScheduledReply);

        // While the subagent works: an open log (the header's indicator) and its plan.
        var working = ChatReducer.Replay(events.Take(3));
        var indicator = working.ActiveStatusIndicators.Single();
        Assert.AreEqual("subagent-t36d90f", indicator.AgentName);
        Assert.AreEqual("Compare prices", working.Plans["t36d90f"].CurrentItem!.Description);

        var state = ChatReducer.Replay(events);
        Assert.AreEqual(0, state.ActiveStatusIndicators.Count, "nothing is left spinning");
        Assert.IsFalse(state.HasOpenActivityLog);
        Assert.AreEqual(0, state.Plans.Count, "the finished subagent's plan goes with it");

        CollectionAssert.AreEqual(
            new[] { MessageCategory.SubagentActivity, MessageCategory.SubagentActivity, MessageCategory.ScheduledUser },
            state.Messages.Select(m => m.Category).ToArray());
        Assert.IsTrue(state.Messages[0].IsActivityLog);
        Assert.AreEqual(1, state.Messages[0].ActivityLogEntries.Count(e => e.Content == "Reading the price list"));
        Assert.AreEqual("Vendor B is the cheapest by 12%.", state.Messages[1].Content);
        Assert.AreEqual("cd433eaf", state.Messages[1].MessageId);
        Assert.IsTrue(state.Messages[2].IsExpanded, "the user's own schedule is shown open");
    }

    [TestMethod]
    [DataRow("scheduled", "scheduled", MessageCategory.ScheduledUser)]
    [DataRow("scheduled", "scheduled-system", MessageCategory.ScheduledSystem)]
    [DataRow("a2a", "a2a-inbound/ctx-1", MessageCategory.A2AActivity)]
    [DataRow("a2a", "agui-session", MessageCategory.PrimaryFinal)]
    [DataRow("primary", "agui-session", MessageCategory.PrimaryFinal)]
    [DataRow("bridge", "agui-session", MessageCategory.PrimaryFinal)]
    public void Notify_AReplysCategory_ComesFromItsSourceAndItsSession(string kind, string session, MessageCategory expected)
    {
        var mapper = AgUiEventMapper.ForNotify(Thread);
        var events = new List<ChatEvent>();
        var origin = JsonSerializer.Serialize(new { messageId = "m1", sessionId = session, source = new { kind } });
        foreach (var e in Message("m1", "Hello", origin))
            events.AddRange(mapper.Map(e));

        var reply = (ReplyReceived)events.Single();
        Assert.AreEqual(expected, reply.Category);
        Assert.AreEqual(session, reply.Reply.SessionId);
    }

    [TestMethod]
    public void Notify_AMessageWithoutItsOrigin_IsStillDelivered_WhenTheNextEventArrives()
    {
        var mapper = AgUiEventMapper.ForNotify(Thread);
        var events = new List<ChatEvent>();
        foreach (var e in Message("m1", "Hello", origin: null))
            events.AddRange(mapper.Map(e));
        Assert.AreEqual(0, events.Count, "held, in case attachments or an origin follow");

        events.AddRange(mapper.Map(Custom(RockBotEvents.Error, """{"message":"The bus dropped."}""")));

        Assert.AreEqual("Hello", ((ReplyReceived)events[0]).Reply.Content);
        Assert.AreEqual("The bus dropped.", ((ErrorReported)events[1]).Message);
    }

    [TestMethod]
    public void Notify_AnotherAgentsProgress_IsA2AActivity_AndThePrimaryAgentsIsItsOwn()
    {
        var mapper = AgUiEventMapper.ForNotify(Thread);
        mapper.PrimaryAgentName = "RockBot";

        var remote = (ActivityReported)mapper.Map(Activity("notify-progress-ResearchAgent", "ResearchAgent", "Searching")).Single();
        Assert.AreEqual((MessageCategory.A2AActivity, "ResearchAgent"), (remote.Category, remote.AgentName));

        // A run this client gave up on: the agent's own progress, in the one primary log.
        var own = (ActivityReported)mapper.Map(Activity("notify-progress-RockBot", "RockBot", "Still reading")).Single();
        Assert.AreEqual((MessageCategory.PrimaryProgress, null), (own.Category, own.AgentName));
    }

    [TestMethod]
    public void Notify_AWorkersProgress_GoesToTheLogItsLifecycleEventsNamed()
    {
        var mapper = AgUiEventMapper.ForNotify(Thread);
        var started = (SubagentRunStarted)mapper.Map(new SubagentStartedEvent
        {
            SubagentRunId = "w1", Name = "worker", Description = "Fetch the page",
        }).Single();
        Assert.AreEqual(ReplySourceKind.Worker, started.Started.Kind, "without rawEvent the kind is the event's name");

        var call = (ToolCallReported)mapper.Map(new ToolCallStartEvent
        {
            ToolCallId = "c9", ToolCallName = "fetch", SubagentRunId = "w1",
        }).Single();
        Assert.AreEqual((MessageCategory.SubagentActivity, "worker-w1"), (call.Category, call.AgentName));

        var failed = (SubagentRunFinished)mapper.Map(new SubagentErrorEvent
        {
            SubagentRunId = "w1", Code = "timeout", Message = "took too long",
        }).Single();
        Assert.AreEqual(("worker", "timeout", "took too long"), (failed.Finished.Kind, failed.Finished.Outcome, failed.Finished.Error));
    }

    [TestMethod]
    public void Notify_AFailedToolCall_CarriesItsError()
    {
        var mapper = AgUiEventMapper.ForNotify(Thread);
        mapper.Map(new ToolCallStartEvent { ToolCallId = "c1", ToolCallName = "fetch", SubagentRunId = "t1" });

        var failed = (ToolCallReported)mapper.Map(new ToolCallResultEvent
        {
            MessageId = "r1", ToolCallId = "c1", Content = "404", SubagentRunId = "t1",
            Metadata = JsonSerializer.SerializeToElement(new { rockbot = new { failed = true, durationMs = 20 } }),
        }).Single();

        Assert.AreEqual(ToolCallPhase.Failed, failed.ToolCall.Phase);
        Assert.AreEqual("404", failed.ToolCall.Error);
        Assert.AreEqual("fetch failed: 404", failed.Content);
    }

    [TestMethod]
    public void ABatchToolsOutcomeAndNestedCalls_RoundTripThroughAgUi()
    {
        // #933: the proxy puts them in the result's metadata; the client reads them back.
        var proxy = new RockBot.UserProxy.AgUi.TurnEventMapper(Thread, "run-1");
        var mapper = AgUiEventMapper.ForRun(Thread, "run-1");
        mapper.Map(new RunStartedEvent { ThreadId = Thread, RunId = "run-1" });
        var call = new ToolCallInfo { ToolCallId = "c1", ToolCallName = "spawn_wisps", Phase = ToolCallPhase.Started };
        foreach (var e in proxy.Progress(Reply(call)))
            mapper.Map(e);

        var finished = call with
        {
            Phase = ToolCallPhase.Finished, Result = "PARTIAL FAILURE", DurationMs = 2100,
            Detail = "6 of 7 wisps failed",
            NestedCalls = ["calendar-mcp__create_event ok (wisp w1 step create)", "calendar-mcp__create_event FAILED (wisp w2 step create)"],
            NestedCallCount = 7,
            NestedFailedCount = 6,
        };
        var reported = proxy.Progress(Reply(finished)).SelectMany(mapper.Map).OfType<ToolCallReported>().Single();

        Assert.AreEqual("6 of 7 wisps failed", reported.ToolCall.Detail);
        CollectionAssert.AreEqual(finished.NestedCalls.ToArray(), reported.ToolCall.NestedCalls!.ToArray());
        Assert.AreEqual((7, 6), (reported.ToolCall.NestedCallCount, reported.ToolCall.NestedFailedCount));

        static AgentReply Reply(ToolCallInfo info) => new()
        {
            Content = info.ToolCallName, SessionId = Thread, AgentName = "RockBot", IsFinal = false, ToolCall = info,
        };
    }

    [TestMethod]
    public void Notify_TheStreamsOwnAndUncoveredEvents_MapToNothing()
    {
        var mapper = AgUiEventMapper.ForNotify(Thread);

        Assert.AreEqual(0, mapper.Map(Custom(RockBotEvents.Connected, """{"threadId":"agui-session"}""")).Count);
        Assert.AreEqual(0, mapper.Map(Custom(RockBotEvents.Resync, """{"reason":"expired"}""")).Count);
        Assert.AreEqual(0, mapper.Map(Custom(RockBotEvents.McpSignInStatus, """{"serverName":"x","state":"required"}""")).Count);
        Assert.AreEqual(0, mapper.Map(Custom("rockbot.something_new", "{}")).Count);
    }

    [TestMethod]
    public void Notify_StatusEvents_MapToTheirChatEvents()
    {
        var mapper = AgUiEventMapper.ForNotify(Thread);
        mapper.AgentVersion = "1.4.0";

        var named = (AgentInfoReceived)mapper.Map(Custom(RockBotEvents.AgentName, """{"agentName":"DockerBot"}""")).Single();
        Assert.AreEqual(("DockerBot", "1.4.0"), (named.Name, named.Version));
        Assert.AreEqual("DockerBot", mapper.PrimaryAgentName);

        Assert.IsInstanceOfType<ConversationCleared>(
            mapper.Map(Custom(RockBotEvents.ContextCleared, """{"threadId":"agui-session"}""")).Single());

        var work = (ActiveStatusReconciled)mapper.Map(Custom(RockBotEvents.ActiveWork, """{"work":[]}""")).Single();
        Assert.IsFalse(work.Status.IsProcessing);
        Assert.AreEqual(0, work.Status.Work!.Count);

        var finished = (LateRunFinished)mapper.Map(Custom(RockBotEvents.RunFinished, """{"runId":"r1","outcome":"error","error":"x"}""")).Single();
        Assert.AreEqual(("r1", "error"), (finished.TurnId, finished.Outcome));
    }

    // ── Wisps ────────────────────────────────────────────────────────────────

    private const string WispStartedValue = """
        {"wispId":"wisp-9eaa","batchId":"batch-7","threadId":"agui-session","description":"Summarize the unread mail",
         "savedFrom":"mail/summary.json","startedByKind":"schedule","startedByName":"morning-mail",
         "parentToolCallId":"c9","stepCount":3,"startedAt":"2026-11-14T09:00:00+00:00"}
        """;

    private const string WispFinishedValue = """
        {"wispId":"wisp-9eaa","batchId":"batch-7","threadId":"agui-session","description":"Summarize the unread mail",
         "startedByKind":"schedule","startedByName":"morning-mail","parentToolCallId":"c9","stepCount":3,
         "succeeded":false,"stepsCompleted":1,"durationMs":3200,"failedStepId":"fetch","failureCategory":"Timeout",
         "failedToolName":"web_browse","error":"timed out after 30 s","guardSkippedSteps":["send"],
         "forEach":[{"stepId":"fetch","total":40,"succeeded":38,"failed":1,"skipped":1}],
         "startedAt":"2026-11-14T09:00:00+00:00","finishedAt":"2026-11-14T09:00:03+00:00"}
        """;

    /// <summary>A quick wisp: it ran for under a second, so only its finish arrives.</summary>
    private const string QuickWispFinishedValue = """
        {"wispId":"wisp-quick","batchId":"batch-7","threadId":"agui-session","description":"Quick lookup",
         "stepCount":1,"succeeded":true,"stepsCompleted":1,"durationMs":400,
         "startedAt":"2026-11-14T09:05:00+00:00","finishedAt":"2026-11-14T09:05:00.400+00:00"}
        """;

    [TestMethod]
    public void Notify_AWispsLifeAndAQuickWisp_MapToWispRuns()
    {
        var mapper = AgUiEventMapper.ForNotify(Thread);

        var started = (WispRunStarted)mapper.Map(Custom(RockBotEvents.WispStarted, WispStartedValue)).Single();
        Assert.AreEqual(("wisp-9eaa", "batch-7", "mail/summary.json", "morning-mail"),
            (started.Started.WispId, started.Started.BatchId, started.Started.SavedFrom, started.Started.StartedByName));

        var finished = (WispRunFinished)mapper.Map(Custom(RockBotEvents.WispFinished, WispFinishedValue)).Single();
        Assert.IsFalse(finished.Finished.Succeeded);
        Assert.AreEqual((3200, "fetch", "Timeout"), (finished.Finished.DurationMs, finished.Finished.FailedStepId, finished.Finished.FailureCategory));
        Assert.AreEqual(40, finished.Finished.ForEach!.Single().Total);

        // The start and the finish fold into one entry of the activity panel's wisps.
        var state = ChatReducer.Replay([started, finished]);
        var wisp = state.Wisps["wisp-9eaa"];
        Assert.AreEqual(("wisp-9eaa", "batch-7"), (wisp.WispId, wisp.BatchId));
        Assert.IsNotNull(wisp.Finished);
        Assert.AreEqual("Failed at fetch (Timeout): timed out after 30 s", WispRunView.Summary(wisp.Finished!));
    }

    [TestMethod]
    public void Notify_AQuickWispsFinish_MakesTheRunOnItsOwn()
    {
        var mapper = AgUiEventMapper.ForNotify(Thread);

        var finished = (WispRunFinished)mapper.Map(Custom(RockBotEvents.WispFinished, QuickWispFinishedValue)).Single();

        Assert.IsTrue(finished.Finished.Succeeded);
        var state = ChatReducer.Replay([finished]);
        var wisp = state.Wisps["wisp-quick"];
        Assert.AreEqual("Quick lookup", wisp.Description);
        Assert.AreEqual("Finished in 400 ms", WispRunView.Summary(wisp.Finished!));
        Assert.AreEqual(0, state.Messages.Count(e => e.Category == MessageCategory.WispActivity),
            "a wisp too quick to flash a card does not add one");
    }

    // ── MCP questions ────────────────────────────────────────────────────────

    [TestMethod]
    public async Task AQuestionInARun_ThenItsAnswerOnTheNotifyStream_ShowAFormThatOpensAndCloses()
    {
        var (run, asked) = await RunAsync("run-2", "Book it", Recorded.RunWithQuestion);

        var question = run.OfType<McpQuestionReceived>().Single();
        Assert.AreEqual("q-bde073c5", question.Form!.QuestionId);
        Assert.AreEqual("scheduler", question.Form.ServerName);
        CollectionAssert.AreEqual(
            new[] { "tz:string", "length:single-select", "notify:boolean" },
            question.Form.Fields.Select(f => $"{f.Name}:{f.Kind}").ToArray());
        Assert.IsTrue(question.Form.Fields[0].Required);
        Assert.AreEqual("One hour", question.Form.Fields[1].Options![1].Label);
        Assert.AreEqual("\"30\"", question.Form.Fields[1].Default);
        Assert.AreEqual("scheduler asks: Which time zone should the meeting be in?", question.Reply.Content);
        Assert.AreEqual(McpQuestionForm.ContentType, question.Reply.ContentType);

        // The run ends plainly in custom mode: the form is open and the user can keep chatting.
        Assert.IsNull(asked.CurrentTurn);
        var form = asked.FindQuestion("q-bde073c5")!;
        Assert.AreEqual(MessageCategory.McpQuestion, form.Category);
        Assert.IsTrue(form.IsQuestionOpen(DateTimeOffset.UtcNow));
        Assert.AreEqual(MessageCategory.PrimaryFinal, asked.Messages[^1].Category);

        // The user submits; the status and the agent's reply arrive on the notify stream.
        var at = new DateTime(2026, 11, 14, 21, 0, 0, DateTimeKind.Utc);
        var submitted = ChatReducer.Reduce(asked, new McpAnswerSubmitted("q-bde073c5") { Timestamp = at });
        Assert.IsTrue(submitted.IsBusy(at), "busy until the agent's follow-up arrives");

        var notify = await MapAsync(AgUiEventMapper.ForNotify(Thread), Recorded.NotifyQuestionAnswered);
        CollectionAssert.AreEqual(
            new[] { typeof(McpQuestionStatusChanged), typeof(ReplyReceived) },
            notify.Select(e => e.GetType()).ToArray());
        Assert.AreEqual("q-bde073c5", ((ReplyReceived)notify[1]).Reply.FollowsQuestionId);

        var answered = ChatReducer.Replay(notify, submitted);
        var closed = answered.FindQuestion("q-bde073c5")!;
        Assert.AreEqual(McpQuestionState.Answered, closed.QuestionState);
        Assert.AreEqual("user", closed.QuestionAnsweredBy);
        Assert.IsFalse(closed.IsSubmitting);
        Assert.IsFalse(answered.IsBusy(at), "the follow-up ended the wait");
        Assert.AreEqual("Booked for Brussels time.", answered.Messages[^1].Content);
    }

    [TestMethod]
    public void AQuestionListedByTheQuestionsEndpoint_IsTheSameChatEvent()
    {
        using var value = JsonDocument.Parse(Recorded.QuestionValue);

        var question = AgUiEventMapper.Question(value.RootElement)!;

        Assert.AreEqual("q-bde073c5", question.Form!.QuestionId);
        Assert.AreEqual("agui-session", question.Reply.SessionId);
    }

    [TestMethod]
    public void AQuestionWhoseFormCantBeRead_IsShownAsItsText()
    {
        using var value = JsonDocument.Parse("""{"sessionId":"agui-session","agentName":"mcp-bridge","form":{"fields":"?"},"text":"scheduler asks: which one?"}""");

        var question = AgUiEventMapper.Question(value.RootElement)!;

        Assert.IsNull(question.Form);
        Assert.AreEqual("scheduler asks: which one?", question.Reply.Content);
    }

    // ── History ──────────────────────────────────────────────────────────────

    [TestMethod]
    public void History_ReplacesTheTranscript_AndKeepsAttachmentUrls()
    {
        using var snapshot = JsonDocument.Parse(Recorded.History);
        var urls = new Dictionary<string, string>();

        var loaded = AgUiEventMapper.History(snapshot.RootElement, Thread, urls);
        var state = ChatReducer.Replay([new AgentInfoReceived("RockBot", "demo"), loaded with { IdPrefix = "h" }]);

        Assert.AreEqual(2, state.Messages.Count);
        Assert.IsTrue(state.Messages[0].IsFromUser);
        Assert.AreEqual("an image please", state.Messages[0].Content);
        Assert.AreEqual(new DateTime(2026, 11, 14, 20, 44, 6, DateTimeKind.Utc).Date, state.Messages[0].Timestamp.Date);
        Assert.AreEqual("RockBot", state.Messages[1].AgentName);
        Assert.AreEqual("demo-fd34.png", state.Messages[1].Attachments!.Single().Path);
        Assert.AreEqual("/attachments/demo-fd34.png", urls["demo-fd34.png"]);
    }

    [TestMethod]
    public void History_LeavesOutSystemTurns_AndShowsAStoredSubagentResultAsTheSubagents()
    {
        using var snapshot = JsonDocument.Parse("""
            {"type":"MESSAGES_SNAPSHOT","messages":[
              {"id":"t-0","role":"user","content":"Research the vendors","metadata":{"rockbot":{"timestamp":"2026-11-14T09:00:00+00:00"}}},
              {"id":"t-1","role":"user","content":"[Subagent task t1 completed]: Vendor B","metadata":{"rockbot":{"timestamp":"2026-11-14T09:01:00+00:00","agentName":"subagent-t1"}}},
              {"id":"t-2","role":"system","content":"[Consolidate the findings]","metadata":{"rockbot":{"timestamp":"2026-11-14T09:01:01+00:00"}}},
              {"id":"t-3","role":"assistant","name":"RockBot","content":"Vendor B is cheapest.","metadata":{"rockbot":{"timestamp":"2026-11-14T09:01:05+00:00","agentName":"RockBot"}}}]}
            """);

        var state = ChatReducer.Replay(
            [new AgentInfoReceived("RockBot", "1.4.0"), AgUiEventMapper.History(snapshot.RootElement, Thread)]);

        CollectionAssert.AreEqual(
            new[] { MessageCategory.UserInput, MessageCategory.SubagentActivity, MessageCategory.PrimaryFinal },
            state.Messages.Select(m => m.Category).ToArray());
        Assert.IsFalse(state.Messages[1].IsFromUser, "a result the agent stored as its own input is not the user's words");
        Assert.IsFalse(state.Messages.Any(m => m.Content.Contains("Consolidate")), "a prompt the agent wrote to itself is not shown");
    }

    [TestMethod]
    public void History_RestoresIdsSessionsAndAnchors()
    {
        // #809: what a reply's rockbot.origin carried live is in its history metadata.
        using var snapshot = JsonDocument.Parse("""
            {"type":"MESSAGES_SNAPSHOT","messages":[
              {"id":"turn-a","role":"user","content":"hello","metadata":{"rockbot":{"timestamp":"2026-11-14T09:00:00+00:00","sessionId":"agui-session"}}},
              {"id":"turn-b","role":"assistant","name":"RockBot","content":"Nothing needs your attention today.","metadata":{"rockbot":{"timestamp":"2026-11-14T09:05:00+00:00","agentName":"RockBot","sessionId":"scheduled","origin":{"channel":"scheduler","promptSummary":"Daily summary","startedAt":"2026-11-14T09:00:00+00:00","sessionId":"scheduled"},"source":{"kind":"scheduled"}}}}]}
            """);
        var clock = new FixedClock(DateTimeOffset.Parse("2026-11-14T09:10:00Z"));

        var loaded = AgUiEventMapper.History(snapshot.RootElement, Thread, clock: clock);
        var state = ChatReducer.Replay([new AgentInfoReceived("RockBot", "1.4.0"), loaded]);

        CollectionAssert.AreEqual(new[] { "turn-a", "turn-b" }, state.Messages.Select(m => m.MessageId).ToArray());
        var report = state.Messages[1];
        Assert.AreEqual(MessageCategory.ScheduledUser, report.Category);
        Assert.AreEqual("scheduled", report.SessionId);
        StringAssert.StartsWith(report.Content, "> ↳ Re: \"Daily summary\"");
        StringAssert.Contains(report.Content, "from scheduler · 10m ago");
        StringAssert.EndsWith(report.Content, "\n\nNothing needs your attention today.");
        Assert.AreEqual("hello", state.Messages[0].Content, "a turn without an origin has no anchor");
    }

    // ── The proxy's vocabulary ───────────────────────────────────────────────

    /// <summary>
    /// The client repeats the proxy's event names (the library that defines them can't be
    /// referenced from a browser app). This fails when the proxy gains or renames one.
    /// </summary>
    [TestMethod]
    public async Task AnMcpLink_BecomesACard_AndItsStatusClosesIt()
    {
        const string sse = """
            id: 7a1-1
            data: {"type":"CUSTOM","name":"rockbot.mcp_url","value":{"sessionId":"agui-session","agentName":"mcp-bridge","prompt":{"elicitationId":"e1","server":"foragent","url":"https://login.example.test/t","message":"Sign in.","host":"login.example.test"},"text":"foragent needs you to finish a step in its browser: Sign in. Open: https://login.example.test/t"},"timestamp":1794689047000}

            id: 7a1-2
            data: {"type":"CUSTOM","name":"rockbot.mcp_url_status","value":{"sessionId":"agui-session","elicitationId":"e1","state":"completed"},"timestamp":1794689048000}


            """;

        var events = await MapAsync(AgUiEventMapper.ForNotify(Thread), sse);

        CollectionAssert.AreEqual(new[] { typeof(McpUrlPromptReceived), typeof(McpUrlPromptStatusChanged) },
            events.Select(e => e.GetType()).ToArray());
        var state = ChatReducer.Replay(events);
        var card = state.FindUrlPrompt("e1")!;
        Assert.AreEqual("https://login.example.test/t", card.UrlPrompt!.Url);
        Assert.IsTrue(card.UrlPromptCompleted);
    }

    [TestMethod]
    public void TheClientsEventNames_AreTheProxys()
    {
        static Dictionary<string, string> Constants(Type type) => type
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .ToDictionary(f => f.Name, f => (string)f.GetRawConstantValue()!);

        var proxy = Constants(typeof(TurnEventMapper.CustomNames));
        var client = Constants(typeof(RockBotEvents));

        foreach (var (name, value) in proxy)
        {
            // Only the CLI emits this one (a file it sent); the proxy never does.
            if (name == nameof(TurnEventMapper.CustomNames.AttachmentSent))
                continue;
            Assert.IsTrue(client.TryGetValue(name, out var mine), $"RockBotEvents has no {name}");
            Assert.AreEqual(value, mine, name);
        }

        Assert.AreEqual(TurnEventMapper.ProgressActivityType, RockBotEvents.ProgressActivityType);
        Assert.AreEqual(TurnEventMapper.PrimaryPlanKey, RockBotEvents.PrimaryPlanKey);
        Assert.AreEqual(TurnEventMapper.ErrorCodes.AgentLost, RockBotEvents.ErrorCodes.AgentLost);
        Assert.AreEqual(TurnEventMapper.ErrorCodes.Error, RockBotEvents.ErrorCodes.Error);
        Assert.AreEqual(RockBot.Host.WellKnownSessions.ScheduledSystem, RockBotEvents.Sessions.ScheduledSystem);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static CustomEvent Custom(string name, string value) =>
        new() { Name = name, Value = JsonDocument.Parse(value).RootElement.Clone() };

    private static ActivitySnapshotEvent Activity(string id, string agentName, string text) => new()
    {
        MessageId = id,
        ActivityType = RockBotEvents.ProgressActivityType,
        Content = JsonSerializer.SerializeToElement(new { agentName, text }),
        Replace = true,
    };

    private static IEnumerable<BaseEvent> Message(string id, string text, string? origin)
    {
        yield return new TextMessageStartEvent { MessageId = id, Role = "assistant", Name = "RockBot" };
        yield return new TextMessageContentEvent { MessageId = id, Delta = text };
        yield return new TextMessageEndEvent { MessageId = id };
        if (origin is not null)
            yield return Custom(RockBotEvents.Origin, origin);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
