using Microsoft.Extensions.AI;

namespace RockBot.Host.Tests;

/// <summary>
/// A tool's own report of its outcome (#686). On 2026-10-10 a <c>spawn_wisps</c> batch in which 6
/// of 7 wisps aborted was logged as one successful call. Its subagent then reported "seven prep
/// blocks scheduled and verified" when one event existed. A batch tool now reports the failure and
/// the calls it made through <see cref="ToolCallOutcomeContext"/>. The ledger and the tool-call log
/// record them, and the result the model sees stays unchanged.
/// </summary>
[TestClass]
public class ToolCallOutcomeTests
{
    private const string BatchResult = "PARTIAL FAILURE: 6 of 7 wisps failed. 7 wisp(s) completed (1 succeeded, 6 failed)";

    private static readonly LoopToolCall[] SevenCreates =
    [
        new("calendar-mcp__create_event", "title=Prep 1", true) { Detail = "wisp wisp-0001 step create" },
        .. Enumerable.Range(2, 6).Select(i =>
            new LoopToolCall("calendar-mcp__create_event", $"title=Prep {i}", false) { Detail = $"wisp wisp-000{i} step create" }),
    ];

    [TestMethod]
    [DataRow(false, DisplayName = "native (FICC)")]
    [DataRow(true, DisplayName = "text-based loop")]
    public async Task ReportedFailure_IsRecordedAsFailedWithNestedCalls_ResultUnchanged(bool textBased)
    {
        var log = new RecordingToolCallLog();
        var (ledger, toolResult) = await RunAsync(textBased, outcome =>
        {
            outcome.AddNested(SevenCreates);
            outcome.Report(succeeded: false, detail: "6 of 7 wisps failed");
        }, log);

        var call = ledger.Single();
        Assert.AreEqual("spawn_wisps", call.Name);
        Assert.IsFalse(call.Succeeded, "a batch with failed wisps is a failed call");
        Assert.AreEqual("6 of 7 wisps failed", call.Detail);
        Assert.AreEqual(7, call.Nested!.Count);
        Assert.AreEqual(1, call.Nested.Count(n => n.Succeeded));
        Assert.IsTrue(ToolSideEffects.IsSideEffecting(call), "its nested creates change state");

        Assert.AreEqual(BatchResult, toolResult, "the model sees the result as is — not an error to retry");
        Assert.IsFalse(toolResult.StartsWith("Error:", StringComparison.Ordinal));

        if (!textBased)
        {
            var evt = log.Events.Single();
            Assert.IsFalse(evt.Succeeded);
            Assert.AreEqual("6 of 7 wisps failed", evt.Detail);
            Assert.AreEqual("6 of 7 wisps failed", evt.ErrorMessage);
            Assert.AreEqual(7, evt.NestedCalls!.Count);
            Assert.AreEqual("calendar-mcp__create_event FAILED (wisp wisp-0002 step create)", evt.NestedCalls[1]);
        }
    }

    [TestMethod]
    [DataRow(false, DisplayName = "native (FICC)")]
    [DataRow(true, DisplayName = "text-based loop")]
    public async Task ReportedSuccess_KeepsNestedCalls(bool textBased)
    {
        var (ledger, _) = await RunAsync(textBased, outcome =>
        {
            outcome.AddNested([SevenCreates[0]]);
            outcome.Report(succeeded: true, detail: "all 1 wisps succeeded");
        });

        var call = ledger.Single();
        Assert.IsTrue(call.Succeeded);
        Assert.AreEqual(1, call.Nested!.Count);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "native (FICC)")]
    [DataRow(true, DisplayName = "text-based loop")]
    public async Task ToolThatReportsNothing_IsUnchanged(bool textBased)
    {
        var (ledger, _) = await RunAsync(textBased, _ => { });

        var call = ledger.Single();
        Assert.IsTrue(call.Succeeded);
        Assert.IsNull(call.Detail);
        Assert.IsNull(call.Nested);
        Assert.IsFalse(ToolSideEffects.IsSideEffecting(call), "spawn_wisps alone changes nothing");
    }

    [TestMethod]
    public void Context_IsNullOutsideAToolCall_AndRestoredAfterTheScope()
    {
        Assert.IsNull(ToolCallOutcomeContext.Value);
        var outer = new ToolCallOutcome();
        using (ToolCallOutcomeContext.Set(outer))
        {
            using (ToolCallOutcomeContext.Set(new ToolCallOutcome()))
                Assert.AreNotSame(outer, ToolCallOutcomeContext.Value);
            Assert.AreSame(outer, ToolCallOutcomeContext.Value);
        }
        Assert.IsNull(ToolCallOutcomeContext.Value);
    }

    [TestMethod]
    public void FormatNested_OneLinePerCall()
    {
        Assert.IsNull(ToolCallOutcome.FormatNested(null));
        Assert.IsNull(ToolCallOutcome.FormatNested([]));
        CollectionAssert.AreEqual(
            new[] { "calendar-mcp__create_event ok (wisp wisp-0001 step create)", "file_write FAILED" },
            ToolCallOutcome.FormatNested([SevenCreates[0], new LoopToolCall("file_write", null, false)])!.ToArray());
    }

    [TestMethod]
    [DataRow(false, DisplayName = "native (FICC)")]
    [DataRow(true, DisplayName = "text-based loop")]
    public async Task ProgressReport_CarriesTheOutcomeAndNestedCalls(bool textBased)
    {
        // #933: the UI's spawn_wisps row says what the batch did, not just "finished".
        var notifier = new RecordingNotifier();
        await RunAsync(textBased, outcome =>
        {
            outcome.AddNested(SevenCreates);
            outcome.Report(succeeded: false, detail: "6 of 7 wisps failed");
        }, notifier: notifier);

        var started = notifier.Calls.Single(c => c.Phase == UserProxy.ToolCallPhase.Started);
        var ended = notifier.Calls.Single(c => c.Phase != UserProxy.ToolCallPhase.Started);
        Assert.IsNull(started.Detail);
        Assert.IsNull(started.NestedCalls);
        Assert.AreEqual(UserProxy.ToolCallPhase.Failed, ended.Phase);
        Assert.AreEqual("6 of 7 wisps failed", ended.Detail);
        Assert.AreEqual(7, ended.NestedCalls!.Count);
        Assert.AreEqual("calendar-mcp__create_event FAILED (wisp wisp-0002 step create)", ended.NestedCalls[1]);
        Assert.AreEqual((7, 6), (ended.NestedCallCount, ended.NestedFailedCount));
    }

    [TestMethod]
    [DataRow(false, DisplayName = "native (FICC)")]
    [DataRow(true, DisplayName = "text-based loop")]
    public async Task ProgressReport_OfAToolThatReportsNothing_HasNoOutcome(bool textBased)
    {
        var notifier = new RecordingNotifier();
        await RunAsync(textBased, _ => { }, notifier: notifier);

        var ended = notifier.Calls.Single(c => c.Phase != UserProxy.ToolCallPhase.Started);
        Assert.AreEqual(UserProxy.ToolCallPhase.Finished, ended.Phase);
        Assert.IsNull(ended.Detail);
        Assert.IsNull(ended.NestedCalls);
    }

    [TestMethod]
    public void ProgressNestedCalls_IsCapped_AndSaysHowManyMore()
    {
        var max = UserProxy.ToolCallInfo.MaxNestedCalls;
        var many = new ToolCallOutcome();
        many.AddNested(Enumerable.Range(0, max + 10).Select(i => new LoopToolCall($"t{i}", null, true)));
        var trimmed = new ToolCallOutcome();
        trimmed.AddNested([new LoopToolCall("a", null, true), new LoopToolCall("b", null, false)]);
        trimmed.ReportNestedTotals([new ToolCallTally("a", 30, 0), new ToolCallTally("b", 2, 8)]);
        var few = new ToolCallOutcome();
        few.AddNested([new LoopToolCall("a", null, true)]);

        var (manyLines, manyTotal, manyFailed) = many.ProgressNestedCalls();
        Assert.AreEqual(max, manyLines!.Count);
        Assert.AreEqual($"… and {max + 10 - (max - 1)} more call(s)", manyLines[^1]);
        Assert.AreEqual((max + 10, 0), (manyTotal, manyFailed));

        var (trimmedLines, trimmedTotal, trimmedFailed) = trimmed.ProgressNestedCalls();
        CollectionAssert.AreEqual(new[] { "a ok", "b FAILED", "… and 38 more call(s)" }, trimmedLines!.ToArray(),
            "the tool attached 2 of the 40 calls it made");
        Assert.AreEqual((40, 8), (trimmedTotal, trimmedFailed), "counted from the tool's totals");

        var (fewLines, fewTotal, fewFailed) = few.ProgressNestedCalls();
        CollectionAssert.AreEqual(new[] { "a ok" }, fewLines!.ToArray());
        Assert.AreEqual((1, 0), (fewTotal, fewFailed));
        var none = new ToolCallOutcome().ProgressNestedCalls();
        Assert.IsNull(none.Lines);
        Assert.IsNull(none.Total);
        Assert.IsNull(none.Failed);
    }

    // ── Harness ─────────────────────────────────────────────────────────────

    private sealed class RecordingNotifier : IToolProgressNotifier
    {
        private readonly List<UserProxy.ToolCallInfo> _calls = [];

        public IReadOnlyList<UserProxy.ToolCallInfo> Calls
        {
            get { lock (_calls) return [.. _calls]; }
        }

        public Task OnToolInvokingAsync(string toolName, string? argsSummary, CancellationToken ct) => Task.CompletedTask;

        public Task OnToolInvokedAsync(string toolName, string? resultSummary, CancellationToken ct) => Task.CompletedTask;

        public Task OnToolCallAsync(UserProxy.ToolCallInfo info, CancellationToken ct)
        {
            lock (_calls) _calls.Add(info);
            return Task.CompletedTask;
        }
    }

    private static async Task<(IReadOnlyList<LoopToolCall> Ledger, string ToolResult)> RunAsync(
        bool textBased, Action<ToolCallOutcome> report, IToolCallLog? log = null, IToolProgressNotifier? notifier = null)
    {
        var model = new ConsequentialActionGateTests.ToolThenTextChatClient(
            new FunctionCallContent("call-1", "spawn_wisps", new Dictionary<string, object?> { ["count"] = 7 }),
            "Reply.");
        var options = new ChatOptions
        {
            Tools = [AIFunctionFactory.Create((int? count = null) =>
            {
                // A real batch tool reports through the ambient holder the loop binds around the call.
                var outcome = ToolCallOutcomeContext.Value;
                Assert.IsNotNull(outcome, "the loop binds an outcome holder around every tool call");
                report(outcome);
                return BatchResult;
            }, "spawn_wisps")]
        };
        var diagnostics = new LoopDiagnostics();
        var runner = ConsequentialActionGateTests.CreateRunner(model, textBased, new AgentHostOptions(), log, progressNotifier: notifier);

        await runner.RunAsync(
            [new(ChatRole.System, "You are a test agent."), new(ChatRole.User, "Schedule seven prep blocks.")],
            options, "s1", enableFollowUp: false, enableCompletionEval: false, diagnostics: diagnostics,
            cancellationToken: CancellationToken.None);

        // The tool-call log append is fire-and-forget.
        if (log is RecordingToolCallLog recording)
            await recording.WaitForAsync(1);

        return (diagnostics.ToolCallLedger?.Snapshot() ?? [], model.ToolResultSeen ?? string.Empty);
    }

    private sealed class RecordingToolCallLog : IToolCallLog
    {
        private readonly List<ToolCallEvent> _events = [];

        public IReadOnlyList<ToolCallEvent> Events
        {
            get { lock (_events) return [.. _events]; }
        }

        public Task AppendAsync(ToolCallEvent evt, CancellationToken ct = default)
        {
            lock (_events) _events.Add(evt);
            return Task.CompletedTask;
        }

        public async Task WaitForAsync(int count)
        {
            for (var i = 0; i < 100 && Events.Count < count; i++)
                await Task.Delay(10);
        }

        public Task<IReadOnlyList<ToolCallEvent>> GetBySessionAsync(string sessionId, CancellationToken ct = default) =>
            Task.FromResult(Events);

        public Task<IReadOnlyList<ToolCallEvent>> QueryRecentAsync(DateTimeOffset since, int maxResults, CancellationToken ct = default) =>
            Task.FromResult(Events);
    }
}
