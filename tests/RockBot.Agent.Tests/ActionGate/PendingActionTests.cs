using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RockBot.Agent.ActionGate;
using RockBot.Agent.Tests.McpBridge;
using RockBot.Host;
using RockBot.Llm;
using RockBot.Memory;
using RockBot.Memory.Tests;
using RockBot.Messaging;
using RockBot.Skills;
using RockBot.Tools;
using RockBot.Tools.Mcp;
using RockBot.UserProxy;

namespace RockBot.Agent.Tests.ActionGate;

/// <summary>
/// #871 on the agent's side: a held call is stored and announced; Approve runs exactly the stored
/// call (same tool, same JSON, no model call in between) and relays the result; Reject, expiry and
/// a second decision are handled and reported; every outcome is audited.
/// </summary>
[TestClass]
public class PendingActionTests
{
    private const string AgentName = "TestBot";
    private const string Session = "blazor-session";
    private const string InvokeArgs =
        """{"server_name":"calendar","tool_name":"create_event","arguments":{"title":"Lunch with Ana","start":"2026-11-29T12:00"}}""";

    private string _dir = null!;
    private ManualClock _clock = null!;
    private PendingActionStore _store = null!;
    private PendingActionAuditLog _audit = null!;
    private TrackingPublisher _publisher = null!;
    private StubConversationMemory _conversation = null!;
    private List<string> _events = null!;
    private RecordingExecutor _executor = null!;
    private PendingActionService _service = null!;

    [TestInitialize]
    public void Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), "rockbot-pending-" + Guid.NewGuid().ToString("N"));
        _clock = new ManualClock(new DateTimeOffset(2026, 11, 28, 9, 0, 0, TimeSpan.Zero));
        _store = new PendingActionStore(Path.Combine(_dir, "pending.json"), NullLogger.Instance, _clock);
        _audit = new PendingActionAuditLog(Path.Combine(_dir, "audit.jsonl"));
        _publisher = new TrackingPublisher();
        _conversation = new StubConversationMemory();
        _events = [];
        _executor = new RecordingExecutor(_events);
        _service = new PendingActionService(_store, _audit, Executors(), _publisher, new AgentIdentity(AgentName),
            Options.Create(new AgentHostOptions()), NullLogger<PendingActionService>.Instance);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp */ }
    }

    // ── Queueing ────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task Enqueue_StoresAnnouncesAndAudits_AndAnIdenticalCallReusesIt()
    {
        var ticket = await _service.EnqueueAsync(Request());

        Assert.IsNotNull(ticket);
        Assert.IsFalse(ticket.Reused);
        Assert.AreEqual(_clock.GetUtcNow().AddHours(24), ticket.ExpiresAt);

        var stored = await _store.GetAsync(ticket.Id, default);
        Assert.AreEqual(InvokeArgs, stored!.ArgumentsJson, "stored byte for byte");
        Assert.AreEqual(Session, stored.SessionId);
        Assert.AreEqual("create_event on calendar: title=Lunch with Ana, start=2026-11-29T12:00", stored.Summary,
            "the summary is built from the stored arguments, the proxy's own envelope left out");

        var notice = Notices().Single();
        Assert.AreEqual(PendingActionState.Pending, notice.State);
        Assert.AreEqual(ticket.Id, notice.ActionId);
        Assert.AreEqual($"{UserProxyTopics.UserResponse}.{AgentName}", _publisher.Published.Single().Topic);

        var again = await _service.EnqueueAsync(Request());
        Assert.AreEqual(ticket.Id, again!.Id);
        Assert.IsTrue(again.Reused);
        Assert.AreEqual(1, Notices().Count, "a looping model doesn't stack cards");

        var changed = await _service.EnqueueAsync(Request(args: InvokeArgs.Replace("Lunch", "Dinner")));
        Assert.AreNotEqual(ticket.Id, changed!.Id, "a changed call is a new action");

        CollectionAssert.AreEqual(new[] { "pending", "reused", "pending" }, AuditEvents());
    }

    [TestMethod]
    public async Task Enqueue_OffersNewBackgroundActionsToThePush_Once()
    {
        // #881: a new action from a run no user is watching reaches the phone; a reused one doesn't again.
        var sender = new ApprovalPushTests.FakeNotificationPublisher();
        var push = ApprovalPushTests.NewService(_store, sender,
            new ApprovalPushOptions { Enabled = true, Topic = "approvals" }, _dir);
        var service = new PendingActionService(_store, _audit, Executors(), _publisher, new AgentIdentity(AgentName),
            Options.Create(new AgentHostOptions()), NullLogger<PendingActionService>.Instance, push);

        await service.EnqueueAsync(Request(origin: RunOrigin.Scheduled, session: "patrol/inbox"));
        await service.EnqueueAsync(Request(origin: RunOrigin.Scheduled, session: "patrol/inbox"));
        await service.EnqueueAsync(Request(origin: RunOrigin.UserTurn, args: InvokeArgs.Replace("Lunch", "Dinner")));
        _clock.Advance(TimeSpan.FromMinutes(1));
        await push.TickAsync(default);

        var message = sender.Sent.Single();
        Assert.AreEqual("RockBot needs your approval", message.Title, "one action: the reused call and the chat one don't count");
        StringAssert.Contains(message.Body, "From schedule inbox.");
    }

    [TestMethod]
    public async Task AuditLines_CarryTheCallsShape_ButNoArgumentValues()
    {
        await _service.EnqueueAsync(Request());

        var line = AuditLines().Single();
        Assert.AreEqual("create_event on calendar (title, start)", line.GetProperty("summary").GetString(),
            "#880: the dream quotes it as evidence");
        var raw = File.ReadAllText(_audit.FilePath);
        Assert.IsFalse(raw.Contains("Lunch with Ana", StringComparison.Ordinal), "the audit never records argument values");
    }

    [TestMethod]
    public async Task Enqueue_TheSameCallThroughTheProxyAndTheTypedWrapper_IsOneCard()
    {
        // Seen live: add_task through mcp_invoke_tool, then again through todo__add_task in the same turn.
        var directory = new FakeDirectory(new Dictionary<(string?, string), McpToolEntry>
        {
            [(null, "calendar__create_event")] = Entry("calendar", "create_event", "calendar__create_event", EventSchema),
        }, wrapperExecutor: _executor);
        var service = new PendingActionService(_store, _audit, new PendingActionExecutors(new ServiceCollection()
                .AddSingleton<IToolRegistry>(new Registry(_executor)).AddSingleton<IMcpToolDirectory>(directory).BuildServiceProvider()),
            _publisher, new AgentIdentity(AgentName), Options.Create(new AgentHostOptions()), NullLogger<PendingActionService>.Instance);

        var first = await service.EnqueueAsync(Request());
        var viaWrapper = await service.EnqueueAsync(Request(tool: "calendar__create_event",
            args: """{ "start": "2026-11-29T12:00", "title": "Lunch with Ana" }"""));

        Assert.AreEqual(first!.Id, viaWrapper!.Id, "the same change, whichever way it was called");
        Assert.IsTrue(viaWrapper.Reused);
        Assert.AreEqual(1, Notices().Count);

        var otherArgs = await service.EnqueueAsync(Request(tool: "calendar__create_event",
            args: """{"title":"Lunch with Ana","start":"2026-11-29T12:30"}"""));
        Assert.AreNotEqual(first.Id, otherArgs!.Id, "different arguments are a different change");
    }

    [TestMethod]
    public void SameCall_NeedsTheSameServerAndTool()
    {
        PendingAction Action(string tool, string effective, string target, string args) => new()
        {
            ToolName = tool, EffectiveToolName = effective, Target = target, ArgumentsJson = args,
        };
        var proxy = Action("mcp_invoke_tool", "add_task", "todo",
            """{"server_name":"todo","tool_name":"add_task","arguments":{"title":"x"}}""");

        Assert.IsTrue(PendingActionStore.IsSameCall(proxy, Action("todo__add_task", "add_task", "todo", """{"title":"x"}""")));
        Assert.IsFalse(PendingActionStore.IsSameCall(proxy, Action("work__add_task", "add_task", "work", """{"title":"x"}""")),
            "another server's tool of the same name");
        Assert.IsFalse(PendingActionStore.IsSameCall(proxy, Action("todo__delete_task", "delete_task", "todo", """{"title":"x"}""")));
    }

    [TestMethod]
    public async Task Validate_CatchesAMissingRequiredArgument_InEachSchemaKind()
    {
        const string eventSchema = """{"type":"object","properties":{"title":{"type":"string"},"start":{"type":"string"}},"required":["title","start"]}""";
        var directory = new FakeDirectory(new Dictionary<(string?, string), McpToolEntry>
        {
            [("calendar", "create_event")] = Entry("calendar", "create_event", "calendar__create_event", eventSchema),
            [(null, "calendar__create_event")] = Entry("calendar", "create_event", "calendar__create_event", eventSchema),
        });
        var registry = new Registry(_executor, new ToolRegistration
        {
            Name = "create_schedule", Description = "d", Source = "test",
            ParametersSchema = """{"type":"object","properties":{"name":{"type":"string"},"cron":{"type":"string"}},"required":["name","cron"]}""",
        });
        var executors = new PendingActionExecutors(new ServiceCollection()
            .AddSingleton<IToolRegistry>(registry).AddSingleton<IMcpToolDirectory>(directory).BuildServiceProvider());
        var service = new PendingActionService(_store, _audit, executors, _publisher, new AgentIdentity(AgentName),
            Options.Create(new AgentHostOptions()), NullLogger<PendingActionService>.Instance);

        // The generic proxy: checked against the downstream tool's schema, inner arguments as an object or a string.
        StringAssert.StartsWith(await service.ValidateAsync(Request(args: """{"server_name":"calendar","tool_name":"create_event","arguments":{"title":"Lunch"}}""")),
            "Not queued for the user's approval: 'create_event' was not called: required parameter(s) [start]");
        Assert.IsNull(await service.ValidateAsync(Request(args:
            """{"server_name":"calendar","tool_name":"create_event","arguments":"{\"title\":\"x\",\"start\":\"2026-12-01\"}"}""")));

        // A typed wrapper: its own schema.
        StringAssert.Contains(await service.ValidateAsync(Request(tool: "calendar__create_event", args: """{"start":"2026-12-01"}""")),
            "[title]");
        Assert.IsNull(await service.ValidateAsync(Request(tool: "calendar__create_event", args: """{"title":"x","start":"y"}""")));

        // A registry tool: its registration.
        StringAssert.Contains(await service.ValidateAsync(Request(tool: "create_schedule", args: """{"name":"n"}""")), "[cron]");

        // No schema known: nothing to say.
        Assert.IsNull(await service.ValidateAsync(Request(args:
            """{"server_name":"mail","tool_name":"send","arguments":{}}""")));
        Assert.AreEqual(0, (await _store.ListAsync(default)).Count, "validating queues nothing");
    }

    [TestMethod]
    public async Task Enqueue_ToolNothingCanReplay_IsNotQueued()
    {
        Assert.IsNull(await _service.EnqueueAsync(Request(tool: "native_send_sms")));
        Assert.AreEqual(0, Notices().Count);
    }

    [TestMethod]
    public async Task Enqueue_FromAPatrol_BelongsToNoThread()
    {
        var ticket = await _service.EnqueueAsync(Request(origin: RunOrigin.Scheduled, session: "patrol/morning"));
        var stored = await _store.GetAsync(ticket!.Id, default);
        Assert.IsNull(stored!.SessionId);
        Assert.AreEqual("patrol/morning", stored.RunSessionId);
        Assert.IsNull(Notices().Single().SessionId);
    }

    // ── Approve ─────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task Approve_RunsTheStoredCallVerbatim_BeforeAnyModelCall_ThenRelaysTheResult()
    {
        var ticket = await _service.EnqueueAsync(Request());
        var handler = Handler();

        await handler.ProcessAsync(Decision(ticket!.Id, approve: true), CancellationToken.None);

        var call = _executor.Calls.Single();
        Assert.AreEqual("mcp_invoke_tool", call.ToolName);
        Assert.AreEqual(InvokeArgs, call.Arguments, "exactly the queued JSON: no re-planning between approval and execution");
        Assert.AreEqual($"session/{Session}", call.SessionId);
        Assert.AreEqual(RunOrigin.UserTurn, _executor.ScopeSeen?.Origin, "the approved call runs with the user's authority");

        Assert.AreEqual("execute", _events.First(), "the call ran before the model saw anything");
        CollectionAssert.Contains(_events, "llm", "the result was relayed through a turn");

        var stored = await _store.GetAsync(ticket.Id, default);
        Assert.AreEqual(PendingActionState.Executed, stored!.State);
        Assert.AreEqual("blazor-user", stored.DecidedBy);
        StringAssert.StartsWith(stored.ResultPreview, "Created event");

        CollectionAssert.AreEqual(
            new[] { PendingActionState.Pending, PendingActionState.Approved, PendingActionState.Executed },
            Notices().Select(n => n.State).ToArray());

        var reply = Published<AgentReply>().Single();
        Assert.AreEqual(ticket.Id, reply.FollowsActionId);
        Assert.AreEqual(Session, reply.SessionId);

        var turns = await _conversation.GetTurnsAsync(Session);
        StringAssert.StartsWith(turns[0].Content, "[Approval] I approved the queued action");
        Assert.IsNull(turns[0].AgentName, "the user's own act");
        StringAssert.Contains(turns[1].Content, "It has already run: do not run it again");
        Assert.AreEqual(PendingActionDecisionHandler.GateTurnAgentName, turns[1].AgentName);

        CollectionAssert.AreEqual(new[] { "pending", "approved", "executed" }, AuditEvents());
    }

    [TestMethod]
    public async Task ASecondDecision_IsRefused_AndNothingRunsTwice()
    {
        var ticket = await _service.EnqueueAsync(Request());
        var handler = Handler();

        await handler.ProcessAsync(Decision(ticket!.Id, approve: true), CancellationToken.None);
        await handler.ProcessAsync(Decision(ticket.Id, approve: true), CancellationToken.None);
        await handler.ProcessAsync(Decision(ticket.Id, approve: false), CancellationToken.None);

        Assert.AreEqual(1, _executor.Calls.Count);
        var unavailable = Notices().Where(n => n.State == PendingActionState.Unavailable).ToList();
        Assert.AreEqual(2, unavailable.Count);
        StringAssert.Contains(unavailable[0].Message, "already executed");
    }

    [TestMethod]
    public async Task UnknownAction_IsReportedUnavailable()
    {
        await Handler().ProcessAsync(Decision("act-nope", approve: true), CancellationToken.None);
        Assert.AreEqual(0, _executor.Calls.Count);
        var notice = Notices().Single();
        Assert.AreEqual(PendingActionState.Unavailable, notice.State);
        Assert.AreEqual("act-nope", notice.ActionId);
    }

    [TestMethod]
    public async Task ApprovedCallThatFails_IsReportedFailed()
    {
        _executor.Fail = true;
        var ticket = await _service.EnqueueAsync(Request());
        await Handler().ProcessAsync(Decision(ticket!.Id, approve: true), CancellationToken.None);

        Assert.AreEqual(PendingActionState.Failed, (await _store.GetAsync(ticket.Id, default))!.State);
        Assert.AreEqual(PendingActionState.Failed, Notices().Last().State);
        StringAssert.Contains((await _conversation.GetTurnsAsync(Session))[1].Content, "It failed.");
    }

    [TestMethod]
    public async Task ABackgroundAction_ReportsInTheSessionItWasApprovedFrom()
    {
        var ticket = await _service.EnqueueAsync(Request(origin: RunOrigin.Scheduled, session: "patrol/morning"));
        await Handler().ProcessAsync(Decision(ticket!.Id, approve: true, session: "cli-session"), CancellationToken.None);

        Assert.AreEqual("session/cli-session", _executor.Calls.Single().SessionId);
        Assert.AreEqual("cli-session", Published<AgentReply>().Single().SessionId);
    }

    // ── Reject and expiry ───────────────────────────────────────────────────

    [TestMethod]
    public async Task Reject_DoesNotRun_AndRelaysANote()
    {
        var ticket = await _service.EnqueueAsync(Request());
        await Handler().ProcessAsync(Decision(ticket!.Id, approve: false, reason: "wrong day"), CancellationToken.None);

        Assert.AreEqual(0, _executor.Calls.Count);
        var stored = await _store.GetAsync(ticket.Id, default);
        Assert.AreEqual(PendingActionState.Rejected, stored!.State);
        Assert.AreEqual("wrong day", stored.Message);
        Assert.AreEqual(PendingActionState.Rejected, Notices().Last().State);
        Assert.AreEqual(ticket.Id, Published<AgentReply>().Single().FollowsActionId);
        StringAssert.Contains((await _conversation.GetTurnsAsync(Session))[1].Content, "Their reason: wrong day");
        CollectionAssert.AreEqual(new[] { "pending", "rejected" }, AuditEvents());
    }

    [TestMethod]
    public async Task Expired_IsSweptAnnouncedAndCannotBeApproved()
    {
        var ticket = await _service.EnqueueAsync(Request());
        _clock.Advance(TimeSpan.FromHours(25));

        await _service.SweepAsync(CancellationToken.None);
        Assert.AreEqual(PendingActionState.Expired, (await _store.GetAsync(ticket!.Id, default))!.State);
        Assert.AreEqual(PendingActionState.Expired, Notices().Last().State);

        await Handler().ProcessAsync(Decision(ticket.Id, approve: true), CancellationToken.None);
        Assert.AreEqual(0, _executor.Calls.Count);
        StringAssert.Contains(Notices().Last().Message, "expired");
        CollectionAssert.AreEqual(new[] { "pending", "expired", "unavailable" }, AuditEvents());
    }

    [TestMethod]
    public async Task AnApprovalPastItsExpiry_ExpiresOnTheSpot_AndReportsTheExpiry()
    {
        var ticket = await _service.EnqueueAsync(Request());
        _clock.Advance(TimeSpan.FromHours(25));

        await Handler().ProcessAsync(Decision(ticket!.Id, approve: true), CancellationToken.None);

        Assert.AreEqual(0, _executor.Calls.Count);
        Assert.AreEqual(PendingActionState.Expired, (await _store.GetAsync(ticket.Id, default))!.State);
        Assert.AreEqual(PendingActionState.Expired, Notices().Last().State, "announced as the sweep would have");
        CollectionAssert.AreEqual(new[] { "pending", "expired" }, AuditEvents());

        await _service.SweepAsync(CancellationToken.None);
        Assert.AreEqual(2, AuditEvents().Length, "and not again by the sweep");
    }

    [TestMethod]
    public async Task ADecisionFromAnotherConversation_IsRefused_AndAddressedOnlyToIt()
    {
        var ticket = await _service.EnqueueAsync(Request());

        await Handler().ProcessAsync(Decision(ticket!.Id, approve: true, session: "agui-thread-b"), CancellationToken.None);

        Assert.AreEqual(0, _executor.Calls.Count);
        Assert.AreEqual(PendingActionState.Pending, (await _store.GetAsync(ticket.Id, default))!.State, "still the owner's to decide");
        var notice = Notices().Last();
        Assert.AreEqual(PendingActionState.Unavailable, notice.State);
        Assert.AreEqual("agui-thread-b", notice.AnswersSession, "only the deciding session closes its card");
        StringAssert.Contains(notice.Message, "another conversation");
    }

    [TestMethod]
    public async Task IdenticalCallsRacingThroughTheGate_GetOneCard()
    {
        var tickets = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => _service.EnqueueAsync(Request()).AsTask()));

        Assert.AreEqual(1, tickets.Select(t => t!.Id).Distinct().Count());
        Assert.AreEqual(1, tickets.Count(t => !t!.Reused));
        Assert.AreEqual(1, (await _store.ListAsync(default)).Count);
        Assert.AreEqual(1, Notices().Count);
    }

    [TestMethod]
    public async Task TheDecision_WaitsForTheTurnThatQueuedIt()
    {
        var ticket = await _service.EnqueueAsync(Request());
        var serializer = new GatedSerializer();

        var decision = Handler(serializer).ProcessAsync(Decision(ticket!.Id, approve: true), CancellationToken.None);
        await serializer.Requested.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // The turn that queued it is still writing "it's waiting for your OK".
        Assert.AreEqual(0, (await _conversation.GetTurnsAsync(Session)).Count, "the decision isn't recorded ahead of that reply");
        Assert.AreEqual(0, _executor.Calls.Count, "and the call doesn't run alongside it");
        Assert.AreEqual(PendingActionState.Approved, Notices().Last().State, "though the card shows it approved at once");

        serializer.Release();
        await decision.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(1, _executor.Calls.Count);
        StringAssert.StartsWith((await _conversation.GetTurnsAsync(Session))[0].Content, "[Approval]");
    }

    [TestMethod]
    public void Summary_KeepsAnOrdinaryToolsArguments_AndUnwrapsOnlyTheProxyEnvelope()
    {
        Assert.AreEqual("send on mail: to=boss@x, arguments={\"body\":\"hi\"}",
            PendingActionSummary.Build("send", "mail", """{"to":"boss@x","arguments":"{\"body\":\"hi\"}"}"""),
            "a typed tool's own 'arguments' argument doesn't hide the recipient");
        Assert.AreEqual("send_mail on mail: to=boss@x",
            PendingActionSummary.Build("send_mail", "mail",
                """{"server_name":"mail","tool_name":"send_mail","arguments":"{\"to\":\"boss@x\"}"}"""));
    }

    [TestMethod]
    public async Task AfterARestart_AnApprovalCaughtMidRun_IsReportedFailed_NotRunAgain()
    {
        var ticket = await _service.EnqueueAsync(Request());
        await _store.TryClaimAsync(ticket!.Id, PendingActionState.Approved, "u", Session, null, default);

        _clock.Advance(TimeSpan.FromMinutes(1));
        var restarted = new PendingActionStore(Path.Combine(_dir, "pending.json"), NullLogger.Instance, _clock);
        var failed = await restarted.FailInterruptedAsync(_clock.GetUtcNow(), default);

        Assert.AreEqual(ticket.Id, failed.Single().Id);
        Assert.AreEqual(PendingActionState.Failed, failed[0].State);
        StringAssert.Contains(failed[0].Message, "may or may not have completed");

        // Its late outcome doesn't overwrite what the restart recorded.
        await restarted.CompleteAsync(ticket.Id, succeeded: true, "late", null, default);
        Assert.AreEqual(PendingActionState.Failed, (await restarted.GetAsync(ticket.Id, default))!.State);
    }

    [TestMethod]
    public async Task AnApprovalThisProcessMadeDuringStartup_IsNotReportedInterrupted()
    {
        var ticket = await _service.EnqueueAsync(Request());
        var processStart = _clock.GetUtcNow();
        _clock.Advance(TimeSpan.FromSeconds(2));
        // The user clicks Approve while the agent is still starting up.
        await _store.TryClaimAsync(ticket!.Id, PendingActionState.Approved, "u", Session, null, default);

        Assert.AreEqual(0, (await _store.FailInterruptedAsync(processStart, default)).Count);
        Assert.AreEqual(PendingActionState.Approved, (await _store.GetAsync(ticket.Id, default))!.State);
    }

    // ── Approve with edits (#879) ───────────────────────────────────────────

    [TestMethod]
    public async Task Notice_OffersTheDownstreamArgumentsForEditing_WithAFormFromTheSchema()
    {
        var service = new PendingActionService(_store, _audit, SchemaExecutors(), _publisher, new AgentIdentity(AgentName),
            Options.Create(new AgentHostOptions()), NullLogger<PendingActionService>.Instance);

        await service.EnqueueAsync(Request());

        var notice = Notices().Single();
        Assert.AreEqual("""{"title":"Lunch with Ana","start":"2026-11-29T12:00"}""", notice.EditableArguments,
            "only the downstream tool's arguments: the proxy's server and tool aren't editable");
        var fields = notice.EditFields!;
        CollectionAssert.AreEqual(new[] { "title", "start", "kind", "minutes" }, fields.Select(f => f.Name).ToArray());
        Assert.AreEqual("\"Lunch with Ana\"", fields[0].Default, "the current value is the field's starting value");
        Assert.AreEqual("Title", fields[0].Title);
        Assert.IsTrue(fields[1].Required);
        Assert.AreEqual("date-time", fields[1].Format);
        Assert.AreEqual(McpQuestionFieldKind.SingleSelect, fields[2].Kind);
        Assert.AreEqual(McpQuestionFieldKind.Integer, fields[3].Kind);
        Assert.IsNull(fields[3].Default, "an argument the call left out starts empty");
    }

    [TestMethod]
    public async Task ApproveWithEdits_RunsTheEditedCallVerbatim_KeepingTheEnvelope_AndSaysWhatChanged()
    {
        var ticket = await _service.EnqueueAsync(Request());
        var handler = Handler(executors: SchemaExecutors());

        await handler.ProcessAsync(Decision(ticket!.Id, approve: true,
            arguments: """{"title":"Lunch with Ana","start":"2026-11-29T12:30"}"""), CancellationToken.None);

        var call = _executor.Calls.Single();
        Assert.AreEqual("mcp_invoke_tool", call.ToolName);
        Assert.AreEqual(
            """{"server_name":"calendar","tool_name":"create_event","arguments":{"title":"Lunch with Ana","start":"2026-11-29T12:30"}}""",
            call.Arguments, "exactly the edited arguments, in the queued envelope");
        Assert.AreEqual("execute", _events.First(), "no model call between the approval and the call");

        var stored = await _store.GetAsync(ticket.Id, default);
        Assert.AreEqual(PendingActionState.Executed, stored!.State);
        Assert.AreEqual(InvokeArgs, stored.OriginalArgumentsJson);
        Assert.AreEqual("blazor-user", stored.EditedBy);
        Assert.AreEqual("start: 2026-11-29T12:00 → 2026-11-29T12:30", stored.EditSummary);
        StringAssert.Contains(stored.Summary, "start=2026-11-29T12:30", "the summary describes what ran");

        var approved = Notices().First(n => n.State == PendingActionState.Approved);
        Assert.AreEqual(stored.EditSummary, approved.EditSummary);
        Assert.IsNull(approved.EditableArguments, "a decided action isn't editable");

        var turns = await _conversation.GetTurnsAsync(Session);
        StringAssert.Contains(turns[0].Content, "I edited and approved the queued action");
        StringAssert.Contains(turns[0].Content, "start: 2026-11-29T12:00 → 2026-11-29T12:30");
        StringAssert.Contains(turns[1].Content, "after editing its arguments (start: 2026-11-29T12:00 → 2026-11-29T12:30)");
        StringAssert.Contains(turns[1].Content, "ran the edited call exactly as approved");
        StringAssert.Contains(turns[1].Content, "The user made these changes themselves", "the reply must not claim the user's edit");
        StringAssert.Contains(turns[1].Content, "credit the changes to the user");

        var approvedLine = AuditLines().Single(l => l.GetProperty("event").GetString() == "approved");
        Assert.AreEqual("blazor-user", approvedLine.GetProperty("editedBy").GetString());
        Assert.AreEqual(PendingActionEditing.Fingerprint(InvokeArgs), approvedLine.GetProperty("originalArgumentsFingerprint").GetString());
        Assert.AreEqual(PendingActionEditing.Fingerprint(call.Arguments!), approvedLine.GetProperty("argumentsFingerprint").GetString());
        Assert.IsFalse(File.ReadAllText(_audit.FilePath).Contains("12:30"), "fingerprints only: no argument payload in the audit");
    }

    [TestMethod]
    public async Task ApproveWithEdits_KeepsStringFormInnerArgumentsAsAString()
    {
        const string stringForm = """{"server_name":"calendar","tool_name":"create_event","arguments":"{\"title\":\"x\",\"start\":\"a\"}"}""";
        var ticket = await _service.EnqueueAsync(Request(args: stringForm));

        await Handler().ProcessAsync(Decision(ticket!.Id, approve: true, arguments: """{"title":"y","start":"a"}"""),
            CancellationToken.None);

        Assert.AreEqual("""{"server_name":"calendar","tool_name":"create_event","arguments":"{\"title\":\"y\",\"start\":\"a\"}"}""",
            _executor.Calls.Single().Arguments);
    }

    [TestMethod]
    [DataRow("""{"title":"Lunch"}""", "Required argument(s) missing: start", DisplayName = "missing required")]
    [DataRow("""{"title":"Lunch","start":"x","room":"4"}""", "no argument(s) named: room", DisplayName = "unknown key")]
    [DataRow("""{"title":"Lunch","start":"x","minutes":"ninety"}""", "'minutes' is declared as integer", DisplayName = "wrong type")]
    [DataRow("""{"title":"Lunch","start":"x","kind":"party"}""", "must be one of: meeting, lunch", DisplayName = "not in enum")]
    [DataRow("""[1,2]""", "must be a JSON object", DisplayName = "not an object")]
    [DataRow("""{not json""", "must be a JSON object", DisplayName = "not JSON")]
    public async Task ApproveWithInvalidEdits_IsRefused_AndTheActionStaysOpenWithTheError(string edited, string expected)
    {
        var ticket = await _service.EnqueueAsync(Request());

        await Handler(executors: SchemaExecutors()).ProcessAsync(Decision(ticket!.Id, approve: true, arguments: edited),
            CancellationToken.None);

        Assert.AreEqual(0, _executor.Calls.Count, "nothing runs");
        var stored = await _store.GetAsync(ticket.Id, default);
        Assert.AreEqual(PendingActionState.Pending, stored!.State, "still waiting for a decision");
        Assert.AreEqual(InvokeArgs, stored.ArgumentsJson, "the queued call is untouched");

        var refused = Notices().Last();
        Assert.AreEqual(PendingActionState.Pending, refused.State);
        StringAssert.Contains(refused.EditError, expected);
        Assert.AreEqual(Session, refused.AnswersSession, "only the deciding session's card shows it");
        Assert.IsNotNull(refused.EditableArguments, "the card can still be edited and sent again");

        var line = AuditLines().Last();
        Assert.AreEqual("edit-refused", line.GetProperty("event").GetString());
        Assert.AreEqual("blazor-user", line.GetProperty("editedBy").GetString());
        Assert.AreEqual(0, (await _conversation.GetTurnsAsync(Session)).Count, "no turn for a refused edit");
    }

    [TestMethod]
    public async Task AnEdit_IsNotBlamedForWhatTheQueuedCallAlreadyHad()
    {
        // The model sent a key the schema doesn't declare and a wrong-typed value; the call was
        // queued (only required keys are checked then). The user changes only the start time.
        const string queued =
            """{"server_name":"calendar","tool_name":"create_event","arguments":{"title":"Lunch","start":"12:00","timezone":"CET","minutes":"sixty"}}""";
        var ticket = await _service.EnqueueAsync(Request(args: queued));

        await Handler(executors: SchemaExecutors()).ProcessAsync(Decision(ticket!.Id, approve: true,
            arguments: """{"title":"Lunch","start":"12:30","timezone":"CET","minutes":"sixty"}"""), CancellationToken.None);

        Assert.AreEqual(1, _executor.Calls.Count, "the edit only touched start, so it isn't refused");
        StringAssert.Contains(_executor.Calls.Single().Arguments, "\"start\":\"12:30\"");
    }

    [TestMethod]
    public async Task AnEdit_CannotRetargetTheCall()
    {
        var ticket = await _service.EnqueueAsync(Request());

        // The edit is only ever the downstream tool's arguments: a server_name inside it is just
        // one of those arguments, and the call still goes to the queued server and tool.
        await Handler().ProcessAsync(Decision(ticket!.Id, approve: true,
            arguments: """{"server_name":"mail","tool_name":"send","title":"x"}"""), CancellationToken.None);

        using var sent = System.Text.Json.JsonDocument.Parse(_executor.Calls.Single().Arguments!);
        Assert.AreEqual("calendar", sent.RootElement.GetProperty("server_name").GetString());
        Assert.AreEqual("create_event", sent.RootElement.GetProperty("tool_name").GetString());
    }

    [TestMethod]
    public async Task AnUnchangedEdit_IsAPlainApproval()
    {
        var ticket = await _service.EnqueueAsync(Request());

        await Handler().ProcessAsync(Decision(ticket!.Id, approve: true,
            arguments: """{ "start": "2026-11-29T12:00", "title": "Lunch with Ana" }"""), CancellationToken.None);

        Assert.AreEqual(InvokeArgs, _executor.Calls.Single().Arguments, "byte for byte, as queued");
        var stored = await _store.GetAsync(ticket.Id, default);
        Assert.IsNull(stored!.OriginalArgumentsJson);
        Assert.IsNull(stored.EditSummary);
    }

    [TestMethod]
    public async Task Reject_IgnoresEditedArguments()
    {
        var ticket = await _service.EnqueueAsync(Request());

        await Handler().ProcessAsync(Decision(ticket!.Id, approve: false, arguments: """{"title":"other"}"""),
            CancellationToken.None);

        Assert.AreEqual(0, _executor.Calls.Count);
        var stored = await _store.GetAsync(ticket.Id, default);
        Assert.AreEqual(PendingActionState.Rejected, stored!.State);
        Assert.AreEqual(InvokeArgs, stored.ArgumentsJson);
    }

    [TestMethod]
    public async Task AnEditToASettledAction_IsUnavailable()
    {
        var ticket = await _service.EnqueueAsync(Request());
        var handler = Handler();
        await handler.ProcessAsync(Decision(ticket!.Id, approve: false), CancellationToken.None);

        await handler.ProcessAsync(Decision(ticket.Id, approve: true, arguments: """{"title":"x","start":"y"}"""),
            CancellationToken.None);

        Assert.AreEqual(0, _executor.Calls.Count);
        Assert.AreEqual(PendingActionState.Unavailable, Notices().Last().State);
    }

    // ── The relay turn ──────────────────────────────────────────────────────

    [TestMethod]
    public void TheRelayTurn_AsksForNothing()
    {
        var scope = PendingActionDecisionHandler.RelayScope(Session);
        Assert.AreEqual(RunOrigin.UserTurn, scope.Origin);
        Assert.AreEqual(UserRequestKind.InformationOnly, scope.UserAskedFor, "a further change is held again");
        Assert.IsNull(scope.Request!.UserRequest, "no user words for the decision model to read as a request");
        Assert.IsFalse(scope.IsDirectUserTurn, "nor can it change autonomy rules");
        Assert.AreEqual(Session, scope.SessionId);
    }

    [TestMethod]
    public async Task ListRequest_ReturnsPendingNewestFirst()
    {
        var first = await _service.EnqueueAsync(Request());
        _clock.Advance(TimeSpan.FromMinutes(1));
        var second = await _service.EnqueueAsync(Request(args: InvokeArgs.Replace("Lunch", "Dinner")));
        await _store.TryClaimAsync(first!.Id, PendingActionState.Rejected, "u", Session, null, default);

        var handler = new PendingActionListRequestHandler(_store, Executors(), _publisher, NullLogger<PendingActionListRequestHandler>.Instance);
        await handler.HandleAsync(new PendingActionListRequest(), Context("reply.here"));
        await handler.HandleAsync(new PendingActionListRequest { IncludeSettled = true }, Context("reply.here"));

        var lists = Published<PendingActionListResponse>();
        CollectionAssert.AreEqual(new[] { second!.Id }, lists[0].Actions.Select(a => a.ActionId).ToArray());
        CollectionAssert.AreEqual(new[] { second.Id, first.Id }, lists[1].Actions.Select(a => a.ActionId).ToArray());
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private PendingActionExecutors Executors() =>
        new(new ServiceCollection().AddSingleton<IToolRegistry>(new Registry(_executor)).BuildServiceProvider());

    private static PendingActionRequest Request(string tool = "mcp_invoke_tool", string args = InvokeArgs,
        RunOrigin origin = RunOrigin.UserTurn, string session = Session) => new()
    {
        ToolName = tool,
        EffectiveToolName = "create_event",
        DisplayName = "create_event (via mcp_invoke_tool)",
        Target = "calendar",
        ArgumentsJson = args,
        Origin = origin,
        UserAskedFor = origin == RunOrigin.UserTurn ? UserRequestKind.InformationOnly : null,
        SessionId = session,
        RunSessionId = session,
        Reason = PendingActionReason.NotAsked,
    };

    private static PendingActionDecision Decision(string id, bool approve, string? reason = null, string session = Session,
        string? arguments = null) => new()
    {
        ActionId = id,
        Approve = approve,
        Reason = reason,
        ArgumentsJson = arguments,
        SessionId = session,
        UserId = "blazor-user",
    };

    private const string EventSchema =
        """{"type":"object","properties":{"title":{"type":"string","title":"Title"},"start":{"type":"string","format":"date-time"},"kind":{"type":"string","enum":["meeting","lunch"]},"minutes":{"type":"integer"}},"required":["title","start"],"additionalProperties":false}""";

    /// <summary>Executors that know the calendar's create_event schema, and replay through <see cref="_executor"/>.</summary>
    private PendingActionExecutors SchemaExecutors()
    {
        var directory = new FakeDirectory(new Dictionary<(string?, string), McpToolEntry>
        {
            [("calendar", "create_event")] = Entry("calendar", "create_event", "calendar__create_event", EventSchema),
        });
        return new PendingActionExecutors(new ServiceCollection()
            .AddSingleton<IToolRegistry>(new Registry(_executor)).AddSingleton<IMcpToolDirectory>(directory).BuildServiceProvider());
    }

    private List<System.Text.Json.JsonElement> AuditLines() =>
        [.. File.ReadAllLines(_audit.FilePath).Select(l => System.Text.Json.JsonDocument.Parse(l).RootElement.Clone())];

    private List<PendingActionNotice> Notices() => Published<PendingActionNotice>();

    private List<T> Published<T>() =>
        [.. _publisher.Published
            .Where(p => p.Envelope.MessageType == typeof(T).FullName)
            .Select(p => p.Envelope.GetPayload<T>()!)];

    private string[] AuditEvents() =>
        File.Exists(_audit.FilePath)
            ? File.ReadAllLines(_audit.FilePath)
                .Select(l => System.Text.Json.JsonDocument.Parse(l).RootElement.GetProperty("event").GetString()!)
                .ToArray()
            : [];

    private MessageHandlerContext Context(string replyTo) => new()
    {
        Envelope = new PendingActionListRequest().ToEnvelope<PendingActionListRequest>(source: "test", replyTo: replyTo),
        Agent = new AgentIdentity(AgentName),
        Services = null!,
        CancellationToken = CancellationToken.None,
    };

    private PendingActionDecisionHandler Handler(IAgentWorkSerializer? serializer = null, PendingActionExecutors? executors = null)
    {
        var llmClient = new RecordingLlm(_events, "Done — lunch with Ana is on your calendar.");
        var agent = new AgentIdentity(AgentName);
        var modelBehavior = ModelBehavior.Default;
        var config = new ConfigurationBuilder().Build();
        var profileOptions = Options.Create(new AgentProfileOptions { BasePath = _dir });
        var clock = new AgentClock(config, profileOptions, NullLogger<AgentClock>.Instance);
        var hostOptions = Options.Create(new AgentHostOptions());

        var agentLoopRunner = new AgentLoopRunner(
            llmClient, new StubWorkingMemory(), modelBehavior, new TrackingFeedbackStore(), clock, hostOptions,
            new StubSkillStore(), Enumerable.Empty<IServiceSearchIndex>(), new StubConversationMemory(),
            NullLogger<AgentLoopRunner>.Instance);

        var profileHolder = new ProfileHolder();
        profileHolder.Update(new AgentProfile(
            Soul: new AgentProfileDocument("soul", "Test agent", [], "Test agent"),
            Directives: new AgentProfileDocument("directives", "Be helpful", [], "Be helpful")));

        var agentContextBuilder = new AgentContextBuilder(
            profileHolder, agent, new StubSystemPromptBuilder(), new StubRulesStore(), modelBehavior,
            _conversation, new StubLongTermMemory(), new InjectedMemoryTracker(), new StubWorkingMemory(),
            new StubSkillStore(), new SkillIndexTracker(), new SkillRecallTracker(), clock, [],
            Enumerable.Empty<IKnowledgeGraph>(), Options.Create(new KnowledgeGraphOptions()),
            Enumerable.Empty<IEmbeddingGenerator<string, Embedding<float>>>(),
            NullLogger<AgentContextBuilder>.Instance);

        return new PendingActionDecisionHandler(
            _store, _audit, executors ?? Executors(), _service, new ConsequentialActionGate(hostOptions),
            _conversation, llmClient, _publisher, agent, agentLoopRunner, agentContextBuilder,
            new McpHandbackEndToEndTests.RecordingWorkingMemory(),
            new MemoryTools(new StubLongTermMemory(), llmClient, profileOptions, NullLogger<MemoryTools>.Instance),
            new StubSkillStore(), new StubToolRegistry(),
            new RulesTools(new StubRulesStore(), clock, NullLogger<RulesTools>.Instance),
            new ToolGuideTools([], NullLogger<ToolGuideTools>.Instance),
            serializer ?? new StubWorkSerializer(), new SessionClientCapabilityStore(),
            NullLogger<PendingActionDecisionHandler>.Instance);
    }

    private sealed class RecordingExecutor(List<string> events) : IToolExecutor
    {
        public List<ToolInvokeRequest> Calls { get; } = [];
        public ActionGateScope? ScopeSeen { get; private set; }
        public bool Fail { get; set; }

        public Task<ToolInvokeResponse> ExecuteAsync(ToolInvokeRequest request, CancellationToken ct)
        {
            lock (events) events.Add("execute");
            Calls.Add(request);
            ScopeSeen = ActionGateContext.Scope;
            return Task.FromResult(new ToolInvokeResponse
            {
                ToolCallId = request.ToolCallId,
                ToolName = request.ToolName,
                Content = Fail ? "calendar refused: slot taken" : "Created event evt-42 'Lunch with Ana'",
                IsError = Fail,
            });
        }
    }

    private static McpToolEntry Entry(string server, string tool, string typedName, string schema) =>
        new(server, tool, new ToolRegistration { Name = typedName, Description = "d", Source = "mcp", ParametersSchema = schema }, null);

    private sealed class FakeDirectory(Dictionary<(string?, string), McpToolEntry> entries, IToolExecutor? wrapperExecutor = null)
        : IMcpToolDirectory
    {
        public McpToolEntry? Resolve(string? serverName, string tool) => entries.GetValueOrDefault((serverName, tool));
        public IReadOnlyList<McpToolEntry> ForServer(string serverName) => [];
        public bool IsServerIndexed(string serverName) => true;
        public IToolExecutor WrapperExecutor => wrapperExecutor ?? throw new NotSupportedException();
    }

    [TestMethod]
    public void ACallQueuedUnderAnOldToolName_ReplaysTheRenamedTool()
    {
        // #922: an approval queued as schedule_task before the upgrade replays create_schedule.
        var registry = new NamedRegistry(_executor, new ToolRegistration
        {
            Name = "create_schedule", Description = "d", Source = "test",
            ParametersSchema = """{"type":"object","properties":{"name":{"type":"string"},"cron":{"type":"string"}},"required":["name","cron"]}""",
        });
        var executors = new PendingActionExecutors(new ServiceCollection()
            .AddSingleton<IToolRegistry>(registry).BuildServiceProvider());

        Assert.AreSame(_executor, executors.Resolve("create_schedule"));
        Assert.AreSame(_executor, executors.Resolve("schedule_task"));
        StringAssert.Contains(executors.MissingRequired("schedule_task", """{"name":"n"}"""), "[cron]");
        Assert.IsNull(executors.Resolve("cancel_scheduled_task"), "only a tool the registry holds");
    }

    /// <summary>A registry whose tools each run <paramref name="executor"/>.</summary>
    private sealed class NamedRegistry(IToolExecutor executor, params ToolRegistration[] tools) : IToolRegistry
    {
        public IReadOnlyList<ToolRegistration> GetTools() => tools;
        public IToolExecutor? GetExecutor(string toolName) =>
            tools.Any(t => string.Equals(t.Name, toolName, StringComparison.OrdinalIgnoreCase)) ? executor : null;
        public void Register(ToolRegistration registration, IToolExecutor executor) { }
        public bool Unregister(string toolName) => false;
    }

    private sealed class Registry(IToolExecutor executor, params ToolRegistration[] tools) : IToolRegistry
    {
        public IReadOnlyList<ToolRegistration> GetTools() => tools;
        public IToolExecutor? GetExecutor(string toolName) => toolName == "mcp_invoke_tool" ? executor : null;
        public void Register(ToolRegistration registration, IToolExecutor executor) { }
        public bool Unregister(string toolName) => false;
    }

    private sealed class RecordingLlm(List<string> events, string text) : ILlmClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            lock (events) events.Add("llm");
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ModelTier tier,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            GetResponseAsync(messages, options, cancellationToken);
    }

    /// <summary>A work slot held by another turn until <see cref="Release"/>.</summary>
    private sealed class GatedSerializer : IAgentWorkSerializer
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Requested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _released.TrySetResult();

        public async Task<IAsyncDisposable> AcquireForUserAsync(CancellationToken ct)
        {
            Requested.TrySetResult();
            await _released.Task.WaitAsync(ct);
            return new Slot();
        }

        public Task<IScheduledSlot?> TryAcquireForScheduledAsync(CancellationToken ct) =>
            Task.FromResult<IScheduledSlot?>(null);

        private sealed class Slot : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
