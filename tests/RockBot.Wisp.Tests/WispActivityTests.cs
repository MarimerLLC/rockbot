using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using RockBot.Host;
using RockBot.Messaging;
using RockBot.Tools;
using RockBot.UserProxy;
using RockBot.Wisp;

namespace RockBot.Wisp.Tests;

/// <summary>
/// Running wisps reported to the UI (#933): announced after a second with their step list as a
/// plan, each step a tool-call card, the end as an event; quick wisps send only their end; and
/// nothing carries a step's values.
/// </summary>
[TestClass]
public sealed class WispActivityTests
{
    private const string Secret = "secret-value-42";
    private static readonly DateTimeOffset Start = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private FakeTimeProvider _clock = null!;
    private RecordingPublisher _publisher = null!;
    private RecordingEvents _events = null!;
    private WispActivityReporter _reporter = null!;

    [TestInitialize]
    public void Init()
    {
        _clock = new FakeTimeProvider(Start);
        _publisher = new RecordingPublisher();
        _events = new RecordingEvents();
        _reporter = new WispActivityReporter(_publisher, _events, new AgentIdentity("RockBot"),
            NullLogger<WispActivityReporter>.Instance, _clock);
    }

    private static ToolProgressContext UserTurn() => new()
    {
        SessionId = "blazor-session",
        AgentName = "RockBot",
        ReplyTo = "user.response.proxy-1",
        CorrelationId = "turn-1",
        Source = ReplySource.Primary,
        EventsEnabled = true,
    };

    private static readonly WispStep Search = new()
    {
        Id = "search",
        Mode = StepMode.Direct,
        Gateway = GatewayType.Mcp,
        Server = "mail",
        Tool = "search_messages",
        Params = JsonDocument.Parse($$"""{"q":"{{Secret}}"}""").RootElement.Clone(),
    };

    private static readonly WispStep Fetch = new()
    {
        Id = "fetch",
        Mode = StepMode.Direct,
        Gateway = GatewayType.Web,
        Tool = "web_browse",
        ForEach = "{{steps.search.result}}",
    };

    private static readonly WispStep Count = new() { Id = "count", Mode = StepMode.Set };

    private static WispDefinition Definition() => new() { Description = "check mail", Steps = [Search, Fetch, Count] };

    private static WispStepResult Ok(WispStep step, int index) =>
        new() { StepId = step.Id, StepIndex = index, IsSuccess = true, Content = Secret, Duration = TimeSpan.FromMilliseconds(40) };

    private static WispExecutionResult Result(WispDefinition definition, bool success, params WispStepResult[] steps) => new()
    {
        WispId = "wisp-0123456789a",
        IsSuccess = success,
        StepResults = steps,
        Duration = TimeSpan.FromMilliseconds(1500),
        Definition = definition,
    };

    [TestMethod]
    public void WithNoRunToReportTo_NothingIsStarted()
    {
        Assert.IsNull(ToolProgressNotifier.Current);
        Assert.IsNull(_reporter.Begin(Definition(), "wisp-0123456789a", "batch-1", null, null));
        Assert.AreEqual(0, _reporter.ListActive().Count);
    }

    [TestMethod]
    public async Task AQuickWisp_SendsOnlyItsEnd()
    {
        var definition = Definition();
        using (ToolProgressNotifier.SetContext(UserTurn()))
        {
            var run = _reporter.Begin(definition, "wisp-0123456789a", "batch-1", null, new WispStartedBy(WispStartedBy.User))!;
            run.StepStarted(0, Search);
            run.StepFinished(0, Search, Ok(Search, 0), TimeSpan.FromMilliseconds(40));
            _clock.Advance(TimeSpan.FromMilliseconds(500));
            await run.FinishAsync(Result(definition, true, Ok(Search, 0)));
        }
        _clock.Advance(TimeSpan.FromSeconds(5));

        var finished = (WispFinished)_events.Events.Single();
        Assert.AreEqual("wisp-0123456789a", finished.WispId);
        Assert.AreEqual("batch-1", finished.BatchId);
        Assert.AreEqual("blazor-session", finished.ThreadId);
        Assert.AreEqual("user", finished.StartedByKind);
        Assert.IsTrue(finished.Succeeded);
        Assert.AreEqual(0, _publisher.Published.Count, "no step cards for a wisp the UI was never shown");
        Assert.AreEqual(0, _reporter.ListActive().Count);
    }

    [TestMethod]
    public async Task ARetryRun_CarriesItsLinkOnStartAndEnd()
    {
        var definition = Definition();
        using (ToolProgressNotifier.SetContext(UserTurn()))
        {
            var run = _reporter.Begin(definition, "wisp-0123456789a", "batch-1", null,
                new WispStartedBy(WispStartedBy.User), "wisp-failed00000")!;
            _clock.Advance(WispActivityReporter.AnnounceAfter);
            run.StepStarted(0, Search);
            run.StepFinished(0, Search, Ok(Search, 0), TimeSpan.FromMilliseconds(40));
            await run.FinishAsync(Result(definition, true, Ok(Search, 0)));
        }
        _clock.Advance(TimeSpan.FromSeconds(5));

        // #949: the run it retries rides along on both events, so the UI can link them.
        Assert.AreEqual("wisp-failed00000", ((WispStarted)_events.Events.OfType<WispStarted>().Single()).RetryOf);
        Assert.AreEqual("wisp-failed00000", ((WispFinished)_events.Events.OfType<WispFinished>().Single()).RetryOf);
    }

    [TestMethod]
    public async Task ARunThatRetriesNothing_CarriesNoLink()
    {
        var definition = Definition();
        using (ToolProgressNotifier.SetContext(UserTurn()))
        {
            var run = _reporter.Begin(definition, "wisp-0123456789a", "batch-1", null,
                new WispStartedBy(WispStartedBy.User))!;
            _clock.Advance(WispActivityReporter.AnnounceAfter);
            await run.FinishAsync(Result(definition, true));
        }
        _clock.Advance(TimeSpan.FromSeconds(5));

        Assert.IsNull(((WispStarted)_events.Events.OfType<WispStarted>().Single()).RetryOf);
        Assert.IsNull(((WispFinished)_events.Events.OfType<WispFinished>().Single()).RetryOf);
    }

    [TestMethod]
    public async Task ARetryLinkSettledAtTheEnd_RidesOnTheEndEvent()
    {
        var definition = Definition();
        using (ToolProgressNotifier.SetContext(UserTurn()))
        {
            var run = _reporter.Begin(definition, "wisp-0123456789a", "batch-1", null,
                new WispStartedBy(WispStartedBy.User))!; // spawned without a link of its own
            _clock.Advance(WispActivityReporter.AnnounceAfter);
            // The end knows better: the run succeeded as a retry of a recent failure (#949).
            await run.FinishAsync(Result(definition, true), retryOf: "wisp-failed00000");
        }
        _clock.Advance(TimeSpan.FromSeconds(5));

        // The start could not have known the inferred link; the end carries the settled one.
        Assert.IsNull(((WispStarted)_events.Events.OfType<WispStarted>().Single()).RetryOf);
        Assert.AreEqual("wisp-failed00000", ((WispFinished)_events.Events.OfType<WispFinished>().Single()).RetryOf);
    }

    [TestMethod]
    public async Task ALongerWisp_IsAnnouncedWithItsPlan_ThenItsStepsAndItsEnd()
    {
        var definition = Definition();
        using (ToolProgressNotifier.SetContext(UserTurn()))
        {
            var run = _reporter.Begin(definition, "wisp-0123456789a", "batch-1", "mail/unread.json", new WispStartedBy(WispStartedBy.User))!;
            run.StepStarted(0, Search);                                   // held until the announcement
            _clock.Advance(WispActivityReporter.AnnounceAfter);
            Assert.AreEqual("wisp-0123456789a", _reporter.ListActive().Single().RunId);

            run.StepFinished(0, Search, Ok(Search, 0), TimeSpan.FromMilliseconds(1200));
            run.StepStarted(1, Fetch);
            run.StepFinished(1, Fetch, Ok(Fetch, 1) with { ItemOutcome = new ForEachItemOutcome(3, 2, 1, 0, [2], true) },
                TimeSpan.FromMilliseconds(300));
            run.StepStarted(2, Count);
            run.StepFinished(2, Count, Ok(Count, 2), TimeSpan.Zero);
            await run.FinishAsync(Result(definition, true, Ok(Search, 0), Ok(Fetch, 1), Ok(Count, 2)));
        }

        var events = _events.Events;
        Assert.IsInstanceOfType<WispStarted>(events[0]);
        var plan = (PlanSnapshot)events[1];
        Assert.AreEqual(ReplySourceKind.Wisp, plan.Source.Kind);
        Assert.AreEqual("wisp-0123456789a", plan.Source.RunId);
        CollectionAssert.AreEqual(new[] { "search · mail__search_messages", "fetch · web_browse", "count" },
            plan.Items.Select(i => i.Description).ToArray());
        // The snapshot and every delta read the statuses as they are when sent, so none goes backwards.
        Assert.AreNotEqual("pending", plan.Items[0].Status, "the step was already running when the wisp was announced");
        Assert.AreEqual("completed", events.OfType<PlanDelta>().Last(d => d.Item.Id == "search").Item.Status);
        Assert.IsInstanceOfType<WispFinished>(events[^1]);
        Assert.IsTrue(events.OfType<PlanDelta>().Any(d => d.Item.Id == "count" && d.Item.Status == "completed"));

        var cards = _publisher.Replies.Select(r => r.ToolCall!).ToList();
        Assert.IsTrue(_publisher.Replies.All(r => r.Source?.Kind == ReplySourceKind.Wisp && r.AgentName == "wisp-0123456789a"
                                                 && r.SessionId == "blazor-session" && !r.IsFinal));
        Assert.IsTrue(_publisher.Topics.All(t => t == "user.response.RockBot"), "uncorrelated, like a subagent's progress");
        CollectionAssert.AreEqual(
            new[] { "search:started", "search:finished", "fetch:started", "fetch:finished" },
            cards.Select(c => $"{c.ToolCallName}:{c.Phase}").ToArray(), "a Set step has no card");
        Assert.AreEqual("mail__search_messages", cards[0].ArgsSummary);
        Assert.AreEqual("wisp-0123456789a:fetch", cards[3].ToolCallId);
        Assert.AreEqual("item 3 of 3 · 1 failed", cards[3].Result);
    }

    [TestMethod]
    public async Task ForEachProgress_IsCoalesced()
    {
        var definition = Definition();
        using (ToolProgressNotifier.SetContext(UserTurn()))
        {
            var run = _reporter.Begin(definition, "wisp-0123456789a", "batch-1", null, null)!;
            _clock.Advance(WispActivityReporter.AnnounceAfter + WispActivityReporter.ItemProgressInterval);
            for (var i = 0; i < 40; i++)
            {
                run.ItemDone("fetch", 40, failed: i == 3);
                if (i % 10 == 9)
                    _clock.Advance(TimeSpan.FromSeconds(1));
            }
            await run.FinishAsync(Result(definition, true));
        }

        var updates = _publisher.Replies.Where(r => r.ToolCall?.ToolCallName == "fetch").Select(r => r.Content).ToList();
        Assert.IsTrue(updates.Count is >= 1 and <= 3, $"at most one update per 2 s: {string.Join(" | ", updates)}");
        Assert.AreEqual("fetch: item 1 of 40", updates[0]);
        Assert.IsTrue(updates.Skip(1).All(u => u.Contains("· 1 failed", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task NothingSent_CarriesAStepsValues()
    {
        var definition = Definition();
        using (ToolProgressNotifier.SetContext(UserTurn()))
        {
            var run = _reporter.Begin(definition, "wisp-0123456789a", "batch-1", null, null)!;
            _clock.Advance(WispActivityReporter.AnnounceAfter);
            run.StepStarted(0, Search);
            var failed = new WispStepResult
            {
                StepId = "search", StepIndex = 0, IsSuccess = false, Duration = TimeSpan.FromSeconds(1),
                Error = new WispStepError { Category = FailureCategory.External, Message = new string('x', 500) },
            };
            run.StepFinished(0, Search, failed, TimeSpan.FromSeconds(1));
            await run.FinishAsync(Result(definition, false, failed));
        }

        var everything = string.Join("\n", _publisher.Bodies.Concat(_events.Events.Select(e => JsonSerializer.Serialize(e, e.GetType()))));
        Assert.IsFalse(everything.Contains(Secret, StringComparison.Ordinal), everything);
        var finished = _events.Events.OfType<WispFinished>().Single();
        Assert.AreEqual(WispFinished.MaxErrorChars, finished.Error!.Length, "the error is cut short");
        Assert.AreEqual("search", finished.FailedStepId);
        Assert.AreEqual("External", finished.FailureCategory);
    }

    [TestMethod]
    public async Task AStepWhoseFailureSkipToHandles_IsNotAFailedCard()
    {
        var guarded = Search with { OnFailure = new OnFailureAction { Action = "skip_to", SkipTo = "count" } };
        var definition = new WispDefinition { Description = "check mail", Steps = [guarded, Fetch, Count] };
        var failed = new WispStepResult
        {
            StepId = "search", StepIndex = 0, IsSuccess = false, Duration = TimeSpan.FromSeconds(1),
            Error = new WispStepError { Category = FailureCategory.External, Message = "offline" },
        };
        using (ToolProgressNotifier.SetContext(UserTurn()))
        {
            var run = _reporter.Begin(definition, "wisp-0123456789a", "batch-1", null, null)!;
            _clock.Advance(WispActivityReporter.AnnounceAfter);
            run.StepFinished(0, guarded, failed, TimeSpan.FromSeconds(1));
            run.StepSkipped(1);
            await run.FinishAsync(Result(definition, true, failed with { FailureHandled = true }));
        }

        var card = _publisher.Replies.Single().ToolCall!;
        Assert.AreEqual(ToolCallPhase.Finished, card.Phase, "on_failure handled it; the wisp went on");
        Assert.AreEqual("failed, handled by on_failure", card.Result);
        Assert.IsTrue(_events.Events.OfType<PlanDelta>().Any(d => d.Item.Id == "fetch" && d.Item.Status == "completed"),
            "the step skip_to passed over isn't left pending");
    }

    [TestMethod]
    public async Task AnLlmStep_AnnouncesTheWispAtOnce()
    {
        // Its own tool calls report as the wisp's straight away, so the UI must know the wisp first.
        var think = new WispStep { Id = "think", Mode = StepMode.Llm, Prompt = "summarize" };
        var definition = new WispDefinition { Description = "summarize mail", Steps = [think] };
        using (ToolProgressNotifier.SetContext(UserTurn()))
        {
            var run = _reporter.Begin(definition, "wisp-0123456789a", "batch-1", null, null)!;
            run.StepStarted(0, think);
            Assert.IsTrue(run.Announced, "no waiting for the timer");
            await run.FinishAsync(Result(definition, true));
        }

        Assert.IsInstanceOfType<WispStarted>(_events.Events[0]);
        Assert.AreEqual("LLM step", _publisher.Replies.First().ToolCall!.ArgsSummary);
    }

    [TestMethod]
    public void Scope_ReportsTheWispsOwnToolCallsAsTheWisps_AndRestoresTheCaller()
    {
        var caller = UserTurn();
        using (ToolProgressNotifier.SetContext(caller))
        {
            var run = _reporter.Begin(Definition(), "wisp-0123456789a", "batch-1", null, null)!;
            using (run.Scope())
            {
                var inside = ToolProgressNotifier.Current!;
                Assert.AreEqual(ReplySourceKind.Wisp, inside.EffectiveSource.Kind);
                Assert.AreEqual("wisp-0123456789a", inside.AgentName);
                Assert.IsNull(inside.CorrelationId, "so an LLM step's plan_set doesn't replace the caller's plan");
                Assert.AreEqual("blazor-session", inside.EffectiveThreadId);
                Assert.AreSame(run, WispRunContext.Current);
            }
            Assert.AreSame(caller, ToolProgressNotifier.Current);
            Assert.IsNull(WispRunContext.Current);
        }
    }

    [TestMethod]
    public async Task SpawnWisps_ReportsTheWispItRuns()
    {
        // The executor's hooks, end to end: a step that takes longer than the announcement delay.
        var registry = new FakeToolRegistry();
        var memory = new FakeWorkingMemory();
        var options = new WispOptions();
        registry.Register(new ToolRegistration { Name = "web_search", Description = "Search", Source = "web" },
            new DelegateToolExecutor(_ =>
            {
                _clock.Advance(TimeSpan.FromSeconds(2));
                return Task.FromResult(new ToolInvokeResponse { ToolCallId = "c", ToolName = "web_search", Content = "results" });
            }));
        var wispExecutor = new WispExecutor(registry, memory, agentLoopRunner: null!, options, NullLogger<WispExecutor>.Instance);
        var spawn = new SpawnWispsExecutor(wispExecutor, executionLog: null, feedbackStore: null, memory, options,
            NullLogger<SpawnWispsExecutor>.Instance, activity: _reporter);

        using (ToolProgressNotifier.SetContext(UserTurn()))
        {
            var response = await spawn.ExecuteAsync(new ToolInvokeRequest
            {
                ToolCallId = "tc-1",
                ToolName = "spawn_wisps",
                Arguments = """{"definitions":[{"description":"find things","steps":[{"id":"search","mode":"Direct","gateway":"Web","tool":"web_search","params":{"query":"q"}}]}]}""",
                SessionId = "session/blazor-session",
            }, CancellationToken.None);
            Assert.IsFalse(response.IsError, response.Content);
        }

        var started = _events.Events.OfType<WispStarted>().Single();
        Assert.AreEqual("find things", started.Description);
        Assert.AreEqual("user", started.StartedByKind);
        var finished = _events.Events.OfType<WispFinished>().Single();
        Assert.AreEqual(started.WispId, finished.WispId);
        Assert.IsTrue(finished.Succeeded);
        CollectionAssert.AreEqual(new[] { "started", "finished" },
            _publisher.Replies.Select(r => r.ToolCall!.Phase).ToArray(), "the held start, then the finish");
        Assert.AreEqual(0, _reporter.ListActive().Count, "it's forgotten once it ends");
    }

    // ── A2A input rounds (#948) ─────────────────────────────────────────────

    private static readonly WispStep Ask = new()
    {
        Id = "ask",
        Mode = StepMode.Direct,
        Gateway = GatewayType.A2A,
        Agent = "researcher",
    };

    [TestMethod]
    public async Task AnAgentAskingForInput_UpdatesTheStepCardAndPlanUntilItIsAnswered()
    {
        var definition = new WispDefinition { Description = "ask", Steps = [Ask] };
        using (ToolProgressNotifier.SetContext(UserTurn()))
        {
            var run = _reporter.Begin(definition, "wisp-0123456789a", "batch-1", null, null)!;
            _clock.Advance(WispActivityReporter.AnnounceAfter);
            run.StepStarted(0, Ask);
            run.A2AReportHandler(0, Ask)("task-1", "researcher", 1, A2AInputRequiredState.Waiting, "Which quarter?");
            run.A2AReportHandler(0, Ask)("task-1", "researcher", 1, A2AInputRequiredState.Answered, null);
            run.StepFinished(0, Ask, Ok(Ask, 0), TimeSpan.FromMilliseconds(40));
            await run.FinishAsync(Result(definition, true, Ok(Ask, 0)));
        }

        var cards = _publisher.Replies.Select(r => r.ToolCall!).ToList();
        CollectionAssert.AreEqual(
            new[] { "ask:started", "ask:started", "ask:started", "ask:finished" },
            cards.Select(c => $"{c.ToolCallName}:{c.Phase}").ToArray());
        Assert.IsTrue(cards.Take(3).All(c => c.ToolCallId == "wisp-0123456789a:ask"), "one card, updated in place");
        Assert.AreEqual("waiting for researcher", cards[0].ArgsSummary);
        Assert.AreEqual("waiting for input: Which quarter?", cards[1].ArgsSummary);
        Assert.AreEqual("waiting for researcher", cards[2].ArgsSummary, "answered: back to waiting for the agent");
        Assert.AreEqual("ask: waiting for input: Which quarter?", _publisher.Replies[1].Content);
        CollectionAssert.AreEqual(
            new[]
            {
                "ask · waiting for researcher",
                "ask · waiting for input: Which quarter?",
                "ask · waiting for researcher",
                "ask · waiting for researcher",
            },
            _events.Events.OfType<PlanDelta>().Where(d => d.Item.Id == "ask").Select(d => d.Item.Description).ToArray(),
            "the plan's step text reads as waiting too, and reverts");
    }

    [TestMethod]
    public async Task ARoundQueuedBehindAnother_ShowsTheQuestionItWaitsOn()
    {
        var definition = new WispDefinition { Description = "ask", Steps = [Ask] };
        using (ToolProgressNotifier.SetContext(UserTurn()))
        {
            var run = _reporter.Begin(definition, "wisp-0123456789a", "batch-1", null, null)!;
            _clock.Advance(WispActivityReporter.AnnounceAfter);
            run.StepStarted(0, Ask);
            run.A2AReportHandler(0, Ask)("task-1", "researcher", 1, A2AInputRequiredState.QueuedBehindRound, "Which quarter?");
            await run.FinishAsync(Result(definition, true, Ok(Ask, 0)));
        }

        var card = _publisher.Replies.Last().ToolCall!;
        Assert.AreEqual("queued for input: Which quarter?", card.ArgsSummary);
    }

    [TestMethod]
    public async Task AnAgentsQuestion_IsCutShort()
    {
        var definition = new WispDefinition { Description = "ask", Steps = [Ask] };
        using (ToolProgressNotifier.SetContext(UserTurn()))
        {
            var run = _reporter.Begin(definition, "wisp-0123456789a", "batch-1", null, null)!;
            _clock.Advance(WispActivityReporter.AnnounceAfter);
            run.StepStarted(0, Ask);
            run.A2AReportHandler(0, Ask)("task-1", "researcher", 1, A2AInputRequiredState.Waiting, new string('q', 500));
            await run.FinishAsync(Result(definition, true, Ok(Ask, 0)));
        }

        var summary = _publisher.Replies.Last().ToolCall!.ArgsSummary!;
        Assert.AreEqual("waiting for input: " + new string('q', WispFinished.MaxErrorChars - 1) + "…", summary,
            "the question is cut as #933 cuts everything else");
    }

    [TestMethod]
    public async Task AnAgentAskingForInput_AfterItsStepFinished_IsDropped()
    {
        // #948: a step can time out while its agent call is still pending; the queue transport
        // then answers the task later. The late report must not reopen the finished step's card
        // or plan item — the check and the send happen under one lock, in that order.
        var definition = new WispDefinition { Description = "ask", Steps = [Ask] };
        using (ToolProgressNotifier.SetContext(UserTurn()))
        {
            var run = _reporter.Begin(definition, "wisp-0123456789a", "batch-1", null, null)!;
            _clock.Advance(WispActivityReporter.AnnounceAfter);
            run.StepStarted(0, Ask);
            run.A2AReportHandler(0, Ask)("task-1", "researcher", 1, A2AInputRequiredState.Waiting, "Which quarter?");
            run.StepFinished(0, Ask, Ok(Ask, 0), TimeSpan.FromMilliseconds(40));
            // After the step ended: the round answers, and another task asks.
            run.A2AReportHandler(0, Ask)("task-1", "researcher", 1, A2AInputRequiredState.Answered, null);
            run.A2AReportHandler(0, Ask)("task-2", "researcher", 2, A2AInputRequiredState.Waiting, "Too late?");
            await run.FinishAsync(Result(definition, true, Ok(Ask, 0)));
        }

        var cards = _publisher.Replies.Select(r => r.ToolCall!).ToList();
        CollectionAssert.AreEqual(new[] { "ask:started", "ask:started", "ask:finished" },
            cards.Select(c => $"{c.ToolCallName}:{c.Phase}").ToArray(),
            "the late reports send nothing: the step is finished");
        Assert.AreEqual("waiting for input: Which quarter?", cards[1].ArgsSummary);
        Assert.AreEqual("completed", _events.Events.OfType<PlanDelta>().Last(d => d.Item.Id == "ask").Item.Status,
            "the plan item stays completed");
    }

    [TestMethod]
    public async Task ConcurrentRoundsFromDifferentTasks_KeepTheirWaitsApart()
    {
        // #948: one step can have several tasks outstanding at once (parallel calls, for_each
        // items); their rounds are told apart by the task id. The card shows one wait — the most
        // recently reported Waiting round — with the count of the others, and reverts as they
        // answer one by one.
        var definition = new WispDefinition { Description = "ask", Steps = [Ask] };
        using (ToolProgressNotifier.SetContext(UserTurn()))
        {
            var run = _reporter.Begin(definition, "wisp-0123456789a", "batch-1", null, null)!;
            _clock.Advance(WispActivityReporter.AnnounceAfter);
            run.StepStarted(0, Ask);
            run.A2AReportHandler(0, Ask)("task-1", "researcher", 1, A2AInputRequiredState.Waiting, "Which quarter?");
            run.A2AReportHandler(0, Ask)("task-2", "researcher", 1, A2AInputRequiredState.QueuedBehindRound, "And which year?");
            run.A2AReportHandler(0, Ask)("task-3", "researcher", 1, A2AInputRequiredState.Waiting, "Which month?");
            run.A2AReportHandler(0, Ask)("task-1", "researcher", 1, A2AInputRequiredState.Answered, null);
            run.A2AReportHandler(0, Ask)("task-3", "researcher", 1, A2AInputRequiredState.Answered, null);
            run.A2AReportHandler(0, Ask)("task-2", "researcher", 1, A2AInputRequiredState.Answered, null);
            run.StepFinished(0, Ask, Ok(Ask, 0), TimeSpan.FromMilliseconds(40));
            await run.FinishAsync(Result(definition, true, Ok(Ask, 0)));
        }

        var summaries = _publisher.Replies.Select(r => r.ToolCall!).Skip(1).Take(6).Select(c => c.ArgsSummary).ToList();
        CollectionAssert.AreEqual(
            new[]
            {
                "waiting for input: Which quarter?",
                "waiting for input: Which quarter? (+1 more)",
                "waiting for input: Which month? (+2 more)",
                "waiting for input: Which month? (+1 more)",
                "queued for input: And which year?",
                "waiting for researcher",
            },
            summaries,
            "one wait shown, the others counted; the last answer reverts the step");
    }

    [TestMethod]
    public async Task AnItemDone_KeepsTheStepsWaitOnItsCard()
    {
        // #948: a for_each item finishing must not hide another item's wait: the card keeps
        // reading as waiting while any round of the step is outstanding.
        var askEach = Ask with { Id = "ask_each", ForEach = "{{steps.search.result}}" };
        var definition = new WispDefinition { Description = "ask", Steps = [askEach] };
        using (ToolProgressNotifier.SetContext(UserTurn()))
        {
            var run = _reporter.Begin(definition, "wisp-0123456789a", "batch-1", null, null)!;
            _clock.Advance(WispActivityReporter.AnnounceAfter);
            run.StepStarted(0, askEach);
            run.A2AReportHandler(0, askEach)("task-1", "researcher", 1, A2AInputRequiredState.Waiting, "Which quarter?");
            _clock.Advance(WispActivityReporter.ItemProgressInterval);
            run.ItemDone("ask_each", 40, failed: false);
            await run.FinishAsync(Result(definition, true, Ok(askEach, 0)));
        }

        var item = _publisher.Replies.Last();
        Assert.AreEqual("ask_each", item.ToolCall!.ToolCallName);
        Assert.AreEqual("waiting for input: Which quarter?", item.ToolCall.ArgsSummary);
        Assert.AreEqual("ask_each: item 1 of 40", item.Content);
    }

    [TestMethod]
    public async Task AnInputReport_KeepsAForEachStepsItemCount()
    {
        // #948: a for_each step's card keeps the item count ItemDone sent while its agents ask
        // for input; the wait is the card's summary only, and reverts to what the step does
        // when the round answers.
        var askEach = Ask with { Id = "ask_each", ForEach = "{{steps.search.result}}" };
        var definition = new WispDefinition { Description = "ask", Steps = [askEach] };
        using (ToolProgressNotifier.SetContext(UserTurn()))
        {
            var run = _reporter.Begin(definition, "wisp-0123456789a", "batch-1", null, null)!;
            _clock.Advance(WispActivityReporter.AnnounceAfter);
            run.StepStarted(0, askEach);
            _clock.Advance(WispActivityReporter.ItemProgressInterval);
            run.ItemDone("ask_each", 40, failed: false);
            run.A2AReportHandler(0, askEach)("task-1", "researcher", 1, A2AInputRequiredState.Waiting, "Which quarter?");
            run.A2AReportHandler(0, askEach)("task-1", "researcher", 1, A2AInputRequiredState.Answered, null);
            await run.FinishAsync(Result(definition, true, Ok(askEach, 0)));
        }

        var updates = _publisher.Replies.Skip(1).ToList(); // past the start card
        CollectionAssert.AreEqual(
            new[] { "ask_each: item 1 of 40", "ask_each: item 1 of 40", "ask_each: item 1 of 40" },
            updates.Select(r => r.Content).ToArray(),
            "the item count survives the wait and the answer");
        CollectionAssert.AreEqual(
            new[] { "waiting for researcher", "waiting for input: Which quarter?", "waiting for researcher" },
            updates.Select(r => r.ToolCall!.ArgsSummary).ToArray(),
            "the wait is the summary, and reverts");
    }

    [TestMethod]
    public async Task SpawnWisps_CountsTheRoundsWithoutAUiToReportTo()
    {
        // #948: the count lives on the execution, not on the run reporting it (#933): a headless
        // wisp — no ToolProgressNotifier context, no activity reporter — still records its
        // rounds. Two rounds: task-1's (queued then waiting, one round) and task-2's; the
        // answers are not rounds of their own.
        var registry = new FakeToolRegistry();
        registry.Register(new ToolRegistration { Name = "web_search", Description = "Ask", Source = "web" },
            new DelegateToolExecutor(_ =>
            {
                var handler = A2AInputRequiredReport.CurrentHandler;
                handler?.Invoke("task-1", "researcher", 1, A2AInputRequiredState.QueuedBehindRound, "Which quarter?");
                handler?.Invoke("task-1", "researcher", 1, A2AInputRequiredState.Waiting, "Which quarter?");
                handler?.Invoke("task-1", "researcher", 1, A2AInputRequiredState.Answered, null);
                handler?.Invoke("task-2", "researcher", 1, A2AInputRequiredState.Waiting, "And which year?");
                handler?.Invoke("task-2", "researcher", 1, A2AInputRequiredState.Answered, null);
                return Task.FromResult(new ToolInvokeResponse { ToolCallId = "c", ToolName = "web_search", Content = "ok" });
            }));
        var memory = new FakeWorkingMemory();
        var options = new WispOptions();
        var log = new FakeWispExecutionLog();
        var spawn = new SpawnWispsExecutor(new WispExecutor(registry, memory, agentLoopRunner: null!, options,
            NullLogger<WispExecutor>.Instance), log, feedbackStore: null, memory, options,
            NullLogger<SpawnWispsExecutor>.Instance); // no activity reporter: headless

        Assert.IsNull(ToolProgressNotifier.Current, "headless: no UI context on this flow");
        var response = await spawn.ExecuteAsync(new ToolInvokeRequest
        {
            ToolCallId = "tc-1",
            ToolName = "spawn_wisps",
            Arguments = """{"definitions":[{"description":"ask","steps":[{"id":"ask","mode":"Direct","gateway":"Web","tool":"web_search","params":{"q":"q"}}]}]}""",
            SessionId = "session/blazor-session",
        }, CancellationToken.None);
        Assert.IsFalse(response.IsError, response.Content);

        var record = await SingleRecordAsync(log);
        Assert.AreEqual(2, record.InputRounds);
    }

    [TestMethod]
    public async Task TheRoundsTheExecutionCounted_AreReportedOnTheEnd()
    {
        // #948: the count lives on the execution (WispInputRoundTally), not on the run reporting
        // it (#933); the end just carries it. Two rounds here: one answered, one entered and
        // queued — the answers are not rounds of their own.
        var definition = new WispDefinition { Description = "ask", Steps = [Ask] };
        using (ToolProgressNotifier.SetContext(UserTurn()))
        {
            var run = _reporter.Begin(definition, "wisp-0123456789a", "batch-1", null, null)!;
            _clock.Advance(WispActivityReporter.AnnounceAfter);
            run.StepStarted(0, Ask);
            await run.FinishAsync(Result(definition, true, Ok(Ask, 0)) with { InputRounds = 2 });
        }

        Assert.AreEqual(2, _events.Events.OfType<WispFinished>().Single().InputRounds);
    }

    [TestMethod]
    public void TheTally_CountsDistinctRounds_AndIgnoresAnswers()
    {
        // #948: a round counts on its first report that is not Answered — queued then waiting is
        // still one round, and the answer is not a round of its own.
        var tally = new WispInputRoundTally();
        tally.Record("task-1", 1, A2AInputRequiredState.QueuedBehindRound);
        tally.Record("task-1", 1, A2AInputRequiredState.Waiting);
        tally.Record("task-1", 1, A2AInputRequiredState.Answered);
        tally.Record("task-2", 1, A2AInputRequiredState.Waiting);
        Assert.AreEqual(2, tally.Count);
    }

    [TestMethod]
    public async Task SpawnWisps_AnAgentAskingForInputDuringAStep_UpdatesThatStepsCard()
    {
        // The executor's wiring end to end: the step's tool call — standing in for the agent's
        // question — reports through the handler the running step set.
        var registry = new FakeToolRegistry();
        var memory = new FakeWorkingMemory();
        var options = new WispOptions();
        registry.Register(new ToolRegistration { Name = "web_search", Description = "Ask", Source = "web" },
            new DelegateToolExecutor(_ =>
            {
                A2AInputRequiredReport.CurrentHandler?.Invoke("task-1", "researcher", 1, A2AInputRequiredState.Waiting, "Which quarter?");
                _clock.Advance(TimeSpan.FromSeconds(2)); // announce, flushing the held cards in order
                return Task.FromResult(new ToolInvokeResponse { ToolCallId = "c", ToolName = "web_search", Content = "ok" });
            }));
        var wispExecutor = new WispExecutor(registry, memory, agentLoopRunner: null!, options, NullLogger<WispExecutor>.Instance);
        var spawn = new SpawnWispsExecutor(wispExecutor, executionLog: null, feedbackStore: null, memory, options,
            NullLogger<SpawnWispsExecutor>.Instance, activity: _reporter);

        using (ToolProgressNotifier.SetContext(UserTurn()))
        {
            var response = await spawn.ExecuteAsync(new ToolInvokeRequest
            {
                ToolCallId = "tc-1",
                ToolName = "spawn_wisps",
                Arguments = """{"definitions":[{"description":"ask","steps":[{"id":"ask","mode":"Direct","gateway":"Web","tool":"web_search","params":{"q":"q"}}]}]}""",
                SessionId = "session/blazor-session",
            }, CancellationToken.None);
            Assert.IsFalse(response.IsError, response.Content);
        }

        var cards = _publisher.Replies.Select(r => r.ToolCall!).ToList();
        CollectionAssert.AreEqual(new[] { "ask:started", "ask:started", "ask:finished" },
            cards.Select(c => $"{c.ToolCallName}:{c.Phase}").ToArray());
        Assert.AreEqual("waiting for input: Which quarter?", cards[1].ArgsSummary);
        Assert.AreEqual(1, _events.Events.OfType<WispFinished>().Single().InputRounds);
    }

    [TestMethod]
    public async Task SpawnWisps_ARunThatThrows_StillCarriesTheRoundsItCounted()
    {
        // #948: the tally belongs to the caller, so a run that threw instead of returning still
        // reports the rounds its agents asked for before it threw. The step's tool reports one
        // round and returns ok; the throw comes from working memory after the step — shortening
        // a successful step's result TTL reads it, and that read is outside the step's own
        // failure handling, so the run throws from there.
        var registry = new FakeToolRegistry();
        registry.Register(new ToolRegistration { Name = "web_search", Description = "Ask", Source = "web" },
            new DelegateToolExecutor(_ =>
            {
                A2AInputRequiredReport.CurrentHandler?.Invoke("task-1", "researcher", 1, A2AInputRequiredState.Waiting, "Which quarter?");
                return Task.FromResult(new ToolInvokeResponse { ToolCallId = "c", ToolName = "web_search", Content = "ok" });
            }));
        var memory = new ThrowingListWorkingMemory();
        var options = new WispOptions();
        var spawn = new SpawnWispsExecutor(new WispExecutor(registry, memory, agentLoopRunner: null!, options,
            NullLogger<WispExecutor>.Instance), executionLog: null, feedbackStore: null, memory, options,
            NullLogger<SpawnWispsExecutor>.Instance, activity: _reporter);

        using (ToolProgressNotifier.SetContext(UserTurn()))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => spawn.ExecuteAsync(new ToolInvokeRequest
            {
                ToolCallId = "tc-1",
                ToolName = "spawn_wisps",
                Arguments = """{"definitions":[{"description":"ask","steps":[{"id":"ask","mode":"Direct","gateway":"Web","tool":"web_search","params":{"q":"q"}}]}]}""",
                SessionId = "session/blazor-session",
            }, CancellationToken.None));
        }

        var finished = _events.Events.OfType<WispFinished>().Single();
        Assert.IsFalse(finished.Succeeded);
        Assert.AreEqual(1, finished.InputRounds, "the round counted before the throw is carried on the end");
    }

    [TestMethod]
    public void TheInputReportHandler_Nests_TheInnermostReceives()
    {
        Assert.IsNull(A2AInputRequiredReport.CurrentHandler);
        var received = new List<(string Which, A2AInputRequiredState State)>();
        A2AInputRequiredReport.Handler outer = (_, _, _, state, _) => received.Add(("outer", state));
        A2AInputRequiredReport.Handler inner = (_, _, _, state, _) => received.Add(("inner", state));
        using (A2AInputRequiredReport.Begin(outer))
        {
            Assert.AreSame(outer, A2AInputRequiredReport.CurrentHandler);
            using (A2AInputRequiredReport.Begin(inner))
                A2AInputRequiredReport.CurrentHandler!("task-1", "researcher", 1, A2AInputRequiredState.Waiting, null);
            A2AInputRequiredReport.CurrentHandler!("task-1", "researcher", 1, A2AInputRequiredState.Answered, null);
        }
        Assert.IsNull(A2AInputRequiredReport.CurrentHandler, "the scope ends with the step");
        CollectionAssert.AreEqual(
            new[] { ("inner", A2AInputRequiredState.Waiting), ("outer", A2AInputRequiredState.Answered) }, received);
    }

    [TestMethod]
    public async Task SpawnWisps_AnAgentAskingForInput_RecordsTheRoundsOnItsExecutionRecord()
    {
        // #948: the rounds stay on the execution record, not only on the WispFinished summary, so
        // the run history and the dream pass can see a wisp that needed many of them. The stand-in
        // asks two questions in sequence; the answered reports are not rounds of their own.
        var registry = new FakeToolRegistry();
        registry.Register(new ToolRegistration { Name = "web_search", Description = "Ask", Source = "web" },
            new DelegateToolExecutor(_ =>
            {
                var handler = A2AInputRequiredReport.CurrentHandler;
                handler?.Invoke("task-1", "researcher", 1, A2AInputRequiredState.Waiting, "Which quarter?");
                handler?.Invoke("task-1", "researcher", 1, A2AInputRequiredState.Answered, null);
                handler?.Invoke("task-1", "researcher", 2, A2AInputRequiredState.Waiting, "And which year?");
                handler?.Invoke("task-1", "researcher", 2, A2AInputRequiredState.Answered, null);
                return Task.FromResult(new ToolInvokeResponse { ToolCallId = "c", ToolName = "web_search", Content = "ok" });
            }));
        var memory = new FakeWorkingMemory();
        var options = new WispOptions();
        var log = new FakeWispExecutionLog();
        var spawn = new SpawnWispsExecutor(new WispExecutor(registry, memory, agentLoopRunner: null!, options,
            NullLogger<WispExecutor>.Instance), log, feedbackStore: null, memory, options,
            NullLogger<SpawnWispsExecutor>.Instance, activity: _reporter);

        using (ToolProgressNotifier.SetContext(UserTurn()))
        {
            var response = await spawn.ExecuteAsync(new ToolInvokeRequest
            {
                ToolCallId = "tc-1",
                ToolName = "spawn_wisps",
                Arguments = """{"definitions":[{"description":"ask","steps":[{"id":"ask","mode":"Direct","gateway":"Web","tool":"web_search","params":{"q":"q"}}]}]}""",
                SessionId = "session/blazor-session",
            }, CancellationToken.None);
            Assert.IsFalse(response.IsError, response.Content);
        }

        var record = await SingleRecordAsync(log);
        Assert.AreEqual(2, record.InputRounds);

        // A wisp no agent asked for input records no rounds, not zero.
        var plainRegistry = new FakeToolRegistry();
        plainRegistry.Register(new ToolRegistration { Name = "web_search", Description = "Search", Source = "web" },
            new FakeToolExecutor("results"));
        var plainLog = new FakeWispExecutionLog();
        var plain = new SpawnWispsExecutor(new WispExecutor(plainRegistry, memory, agentLoopRunner: null!, options,
            NullLogger<WispExecutor>.Instance), plainLog, feedbackStore: null, memory, options,
            NullLogger<SpawnWispsExecutor>.Instance, activity: _reporter);

        using (ToolProgressNotifier.SetContext(UserTurn()))
        {
            var response = await plain.ExecuteAsync(new ToolInvokeRequest
            {
                ToolCallId = "tc-2",
                ToolName = "spawn_wisps",
                Arguments = """{"definitions":[{"description":"ask","steps":[{"id":"ask","mode":"Direct","gateway":"Web","tool":"web_search","params":{"q":"q"}}]}]}""",
                SessionId = "session/blazor-session",
            }, CancellationToken.None);
            Assert.IsFalse(response.IsError, response.Content);
        }

        var free = await SingleRecordAsync(plainLog);
        Assert.IsNull(free.InputRounds);
    }

    [TestMethod]
    public void InputRounds_RoundTrips_AndIsAbsentOnOlderRecords()
    {
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };
        var record = new WispExecutionRecord
        {
            WispId = "wisp-1",
            Description = "d",
            DefinitionHash = "h",
            Succeeded = true,
            StepCount = 1,
            StepsCompleted = 1,
            DurationMs = 5,
            Timestamp = DateTimeOffset.UtcNow,
        };

        var withoutJson = JsonSerializer.Serialize(record, jsonOptions);
        var withJson = JsonSerializer.Serialize(record with { InputRounds = 2 }, jsonOptions);
        const string olderLine = """{"wispId":"w","description":"d","definitionHash":"h","succeeded":true,"stepCount":1,"stepsCompleted":1,"durationMs":5,"timestamp":"2026-11-01T00:00:00+00:00"}""";

        Assert.IsFalse(withoutJson.Contains("inputRounds", StringComparison.Ordinal), "left out of the line when null");
        StringAssert.Contains(withJson, "\"inputRounds\":2");
        Assert.AreEqual(2, JsonSerializer.Deserialize<WispExecutionRecord>(withJson, jsonOptions)!.InputRounds);
        Assert.IsNull(JsonSerializer.Deserialize<WispExecutionRecord>(olderLine, jsonOptions)!.InputRounds);
    }

    /// <summary>The run is logged fire-and-forget, so wait for it.</summary>
    private static async Task<WispExecutionRecord> SingleRecordAsync(FakeWispExecutionLog log)
    {
        for (var i = 0; i < 100; i++)
        {
            lock (log.Records)
            {
                if (log.Records.Count > 0)
                    return log.Records.Single();
            }
            await Task.Delay(20);
        }
        Assert.Fail("The run was never logged");
        return null!;
    }

    // ── Fakes ───────────────────────────────────────────────────────────────

    private sealed class RecordingPublisher : IMessagePublisher
    {
        private readonly List<(string Topic, MessageEnvelope Envelope)> _published = [];

        public IReadOnlyList<(string Topic, MessageEnvelope Envelope)> Published { get { lock (_published) return [.. _published]; } }
        public IReadOnlyList<string> Topics => [.. Published.Select(p => p.Topic)];
        public IReadOnlyList<string> Bodies => [.. Published.Select(p => Encoding.UTF8.GetString(p.Envelope.Body.Span))];
        public IReadOnlyList<AgentReply> Replies => [.. Published.Select(p => p.Envelope.GetPayload<AgentReply>()!)];

        public Task PublishAsync(string topic, MessageEnvelope envelope, CancellationToken cancellationToken = default)
        {
            lock (_published) _published.Add((topic, envelope));
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingEvents : IAgentEventPublisher
    {
        private readonly List<object> _events = [];

        public IReadOnlyList<object> Events { get { lock (_events) return [.. _events]; } }

        public Task PublishForRunAsync<T>(T evt, ToolProgressContext context, CancellationToken ct = default) where T : class => Record(evt);
        public Task PublishForRunAsync<T>(T evt, CancellationToken ct = default) where T : class => Record(evt);
        public Task BroadcastAsync<T>(T evt, CancellationToken ct = default) where T : class => Record(evt);

        private Task Record(object evt)
        {
            lock (_events) _events.Add(evt);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Working memory whose ListAsync fails: shortening a successful step's result TTL reads it,
    /// and that read is outside the step's own failure handling — so a run throws from there.
    /// </summary>
    private sealed class ThrowingListWorkingMemory : IWorkingMemory
    {
        public Task SetAsync(string key, string value, TimeSpan? ttl = null,
            string? category = null, IReadOnlyList<string>? tags = null) => Task.CompletedTask;

        public Task<string?> GetAsync(string key) => Task.FromResult<string?>(null);

        public Task<IReadOnlyList<WorkingMemoryEntry>> ListAsync(string? prefix = null) =>
            throw new InvalidOperationException("working memory is down");

        public Task DeleteAsync(string key) => Task.CompletedTask;

        public Task ClearAsync(string? prefix = null) => Task.CompletedTask;

        public Task<IReadOnlyList<WorkingMemoryEntry>> SearchAsync(MemorySearchCriteria criteria, string? prefix = null) =>
            Task.FromResult<IReadOnlyList<WorkingMemoryEntry>>([]);
    }
}
