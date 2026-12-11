using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using RockBot.Host;
using RockBot.Messaging;
using RockBot.UserProxy;

namespace RockBot.Wisp;

/// <summary>
/// Reports running wisps to the UI (#933): a wisp's start, its steps and its end, through the same
/// reply path subagent progress uses. A wisp is announced once it has run for
/// <see cref="AnnounceAfter"/>; one that finishes sooner sends only its end, so quick lookups don't
/// flash a card in and out. Nothing it sends carries a step's parameters, inputs or outputs.
/// </summary>
public sealed class WispActivityReporter(
    IMessagePublisher publisher,
    IAgentEventPublisher events,
    AgentIdentity agent,
    ILogger<WispActivityReporter> logger,
    TimeProvider? clock = null)
{
    /// <summary>A wisp is announced, with its plan, after running this long.</summary>
    public static readonly TimeSpan AnnounceAfter = TimeSpan.FromSeconds(1);

    /// <summary>A <c>for_each</c> step's item count is sent at most this often.</summary>
    public static readonly TimeSpan ItemProgressInterval = TimeSpan.FromSeconds(2);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, WispRun> _active = new(StringComparer.Ordinal);

    internal IMessagePublisher Publisher => publisher;
    internal IAgentEventPublisher Events => events;
    internal string AgentName => agent.Name;
    internal TimeProvider Clock => _clock;
    internal ILogger Logger => logger;

    /// <summary>
    /// Starts reporting the wisp, or returns null when there is nowhere to report it: no run on this
    /// async flow set a <see cref="ToolProgressContext"/> (a test, or a caller outside any turn).
    /// </summary>
    internal WispRun? Begin(
        WispDefinition definition, string wispId, string batchId, string? savedFrom, WispStartedBy? startedBy,
        string? retryOf = null)
    {
        if (ToolProgressNotifier.Current is not { } caller)
            return null;

        var run = new WispRun(this, caller, definition, wispId, batchId, savedFrom, startedBy,
            CurrentToolCallContext.CallId, retryOf);
        _active[wispId] = run;
        run.Start();
        return run;
    }

    internal void Forget(string wispId) => _active.TryRemove(wispId, out _);

    /// <summary>The running wisps the UI has been told about, for <see cref="ActiveStatusResponse.Work"/>.</summary>
    public IReadOnlyList<ActiveWorkItem> ListActive() =>
    [
        .. _active.Values.Where(r => r.Announced).Select(r => new ActiveWorkItem
        {
            RunId = r.WispId,
            Kind = ReplySourceKind.Wisp,
            Description = r.Description,
            ThreadId = r.ThreadId,
            StartedAt = r.StartedAt,
            ParentToolCallId = r.ParentToolCallId,
            BatchId = r.BatchId,
        }),
    ];
}

/// <summary>
/// The wisp running on this async flow (#933), so <see cref="WispExecutor"/> can report its steps
/// without knowing who listens. Null outside a reported wisp.
/// </summary>
internal static class WispRunContext
{
    private static readonly AsyncLocal<WispRun?> CurrentRun = new();

    public static WispRun? Current => CurrentRun.Value;

    public static IDisposable Set(WispRun run)
    {
        var previous = CurrentRun.Value;
        CurrentRun.Value = run;
        return new Scope(previous);
    }

    private sealed class Scope(WispRun? previous) : IDisposable
    {
        public void Dispose() => CurrentRun.Value = previous;
    }
}

/// <summary>One reported wisp. Thread-safe: parallel members and <c>for_each</c> items report concurrently.</summary>
internal sealed class WispRun
{
    private readonly WispActivityReporter _reporter;
    private readonly ToolProgressContext _caller;
    private readonly WispDefinition _definition;
    private readonly string? _savedFrom;
    private readonly string? _retryOf;
    private readonly WispStartedBy? _startedBy;
    private readonly Lock _lock = new();
    private readonly string[] _status;
    private readonly Dictionary<string, (int Done, int Failed, int Total, DateTimeOffset SentAt)> _items = new(StringComparer.Ordinal);
    private readonly List<Func<Task>> _held = [];
    private Task _tail = Task.CompletedTask;
    private ITimer? _announceTimer;
    private bool _finished;
    // #948: the rounds of each step still waiting on an answer, by step index and A2A task id,
    // in the order they were first reported; an answered round leaves, the step's end clears.
    private readonly Dictionary<int, List<WaitingRound>> _waitingRounds = [];
    private int _roundSequence;

    public WispRun(WispActivityReporter reporter, ToolProgressContext caller, WispDefinition definition,
        string wispId, string batchId, string? savedFrom, WispStartedBy? startedBy, string? parentToolCallId,
        string? retryOf = null)
    {
        _reporter = reporter;
        _caller = caller;
        _definition = definition;
        _savedFrom = savedFrom;
        _retryOf = retryOf;
        _startedBy = startedBy;
        WispId = wispId;
        BatchId = batchId;
        ParentToolCallId = parentToolCallId;
        ThreadId = caller.EffectiveThreadId;
        StartedAt = reporter.Clock.GetUtcNow();
        _status = [.. definition.Steps.Select(_ => PlanStatus.Pending)];
    }

    public string WispId { get; }
    public string BatchId { get; }
    public string ThreadId { get; }
    public string? ParentToolCallId { get; }

    /// <summary>The run this one retries (#949), when the call linked it to one.</summary>
    public string? RetryOf => _retryOf;

    public DateTimeOffset StartedAt { get; }
    public string Description => _definition.Description;

    /// <summary>The UI has been told the wisp started.</summary>
    public bool Announced { get; private set; }

    public void Start() =>
        _announceTimer = _reporter.Clock.CreateTimer(_ => Announce(), null, WispActivityReporter.AnnounceAfter, Timeout.InfiniteTimeSpan);

    /// <summary>
    /// Binds this run to the async flow: the executor's step hooks report here, and the wisp's own
    /// LLM steps report their tool calls as this wisp's, not the caller's (whose plan they would
    /// otherwise also overwrite).
    /// </summary>
    public IDisposable Scope()
    {
        var run = WispRunContext.Set(this);
        var progress = ToolProgressNotifier.SetContext(new ToolProgressContext
        {
            SessionId = _caller.SessionId,
            AgentName = WispId,
            ReplyTo = $"{UserProxyTopics.UserResponse}.{_reporter.AgentName}",
            Source = ReplySource.Wisp(WispId),
            ThreadId = ThreadId,
            Turn = _caller.Turn,
        });
        return new Both(progress, run);
    }

    // ── Step hooks (from WispExecutor) ──────────────────────────────────────

    public void StepStarted(int index, WispStep step)
    {
        if (!Valid(index))
            return;
        lock (_lock) _status[index] = PlanStatus.InProgress;
        // An LLM step's own tool calls report as the wisp's at once, so the UI must know the wisp first.
        if (step.Mode == StepMode.Llm)
            Announce();
        Send(async () =>
        {
            await DeltaAsync(index);
            if (step.Mode != StepMode.Set)
                await CardAsync(new ToolCallInfo
                {
                    ToolCallId = CardId(step),
                    ToolCallName = step.Id,
                    Phase = ToolCallPhase.Started,
                    ArgsSummary = Doing(step),
                }, $"Step {index + 1} of {_definition.Steps.Count} · {step.Id}: {Doing(step)}");
        });
    }

    public void StepFinished(int index, WispStep step, WispStepResult result, TimeSpan duration)
    {
        if (!Valid(index))
            return;
        lock (_lock)
        {
            _status[index] = PlanStatus.Completed;
            // #948: the step ended; no round of it is shown or waited on anymore.
            _waitingRounds.Remove(index);
        }
        // The executor's loop marks a skip_to failure handled only after this hook runs, so the
        // same rule is applied here.
        var handled = !result.IsSuccess && (result.FailureHandled || HandledBySkipTo(step));
        var failed = !result.IsSuccess && !handled;
        var tally = result.ItemOutcome is { } items ? ItemsText(items.Total, items.Succeeded + items.Failed + items.Skipped + items.Filtered, items.Failed) : null;
        Send(async () =>
        {
            await DeltaAsync(index);
            if (step.Mode == StepMode.Set)
                return;
            var error = failed ? Truncate(result.Error?.Message) : null;
            await CardAsync(new ToolCallInfo
            {
                ToolCallId = CardId(step),
                ToolCallName = step.Id,
                Phase = failed ? ToolCallPhase.Failed : ToolCallPhase.Finished,
                Result = tally ?? (handled ? "failed, handled by on_failure" : "done"),
                DurationMs = (long)duration.TotalMilliseconds,
                Error = error is null ? null : $"{result.Error?.Category}: {error}",
            }, failed ? $"{step.Id} failed: {error}" : $"{step.Id} finished{(tally is null ? "" : $" · {tally}")}");
        });
    }

    public void StepSkipped(int index)
    {
        if (!Valid(index))
            return;
        lock (_lock)
        {
            _status[index] = PlanStatus.Completed;
            _waitingRounds.Remove(index); // #948: as StepFinished.
        }
        Send(() => DeltaAsync(index));
    }

    /// <summary>One <c>for_each</c> item finished. Sent at most every <see cref="WispActivityReporter.ItemProgressInterval"/> per step.</summary>
    public void ItemDone(string stepId, int total, bool failed)
    {
        var now = _reporter.Clock.GetUtcNow();
        int done, failedCount;
        WispStep step;
        string summary;
        lock (_lock)
        {
            var (d, f, _, sentAt) = _items.GetValueOrDefault(stepId, (0, 0, 0, StartedAt));
            done = d + 1;
            failedCount = f + (failed ? 1 : 0);
            var due = now - sentAt >= WispActivityReporter.ItemProgressInterval && done < total;
            _items[stepId] = (done, failedCount, total, due ? now : sentAt);
            if (!due)
                return;
            var index = StepIndex(stepId);
            if (index < 0)
                return;
            step = _definition.Steps[index];
            // #948: an item finishing must not hide another item's wait: the card keeps reading
            // as waiting while any round of this step is outstanding.
            summary = StepWaitText(index, step);
        }
        var text = ItemsText(total, done, failedCount);
        Send(() => CardAsync(new ToolCallInfo
        {
            ToolCallId = CardId(step),
            ToolCallName = step.Id,
            Phase = ToolCallPhase.Started,
            ArgsSummary = summary,
        }, $"{step.Id}: {text}"));
    }

    /// <summary>The position of a step in the definition, or -1 when there is no such step.</summary>
    private int StepIndex(string stepId)
    {
        for (var i = 0; i < _definition.Steps.Count; i++)
            if (string.Equals(_definition.Steps[i].Id, stepId, StringComparison.Ordinal))
                return i;
        return -1;
    }

    // ── A2A input rounds (#948) ─────────────────────────────────────────────

    /// <summary>
    /// The handler a step's A2A input rounds report through while the step runs. The round is
    /// answered on the wisp's behalf (#914); until it is, the step's card and plan text read as
    /// waiting on the agent's question rather than as progress.
    /// </summary>
    internal A2AInputRequiredReport.Handler A2AReportHandler(int index, WispStep step) =>
        (taskId, _, _, state, question) => ReportA2AInput(index, step, taskId, state, question);

    private void ReportA2AInput(int index, WispStep step, string taskId, A2AInputRequiredState state, string? question)
    {
        lock (_lock)
        {
            // #948: a report can arrive after the step that dispatched the task has finished —
            // a step timeout, then the queue transport answers later. The step's status is set
            // under this lock before its sends are queued, so deciding here and enqueuing under
            // the same lock orders the two: a late report is dropped, not a reopened step.
            if (!Valid(index) || step.Mode == StepMode.Set || _status[index] != PlanStatus.InProgress)
                return;

            // #948: a round that ended without an answer — cancelled or failed — leaves the
            // step's waits like an answered one does; nothing is waiting on it anymore.
            if (state is A2AInputRequiredState.Answered or A2AInputRequiredState.Ended)
            {
                if (_waitingRounds.TryGetValue(index, out var answered))
                {
                    answered.RemoveAll(r => r.TaskId == taskId);
                    if (answered.Count == 0)
                        _waitingRounds.Remove(index);
                }
            }
            else
            {
                var rounds = _waitingRounds.GetValueOrDefault(index);
                if (rounds is null)
                    _waitingRounds[index] = rounds = [];
                var at = rounds.FindIndex(r => r.TaskId == taskId);
                var round = new WaitingRound(taskId, state, question, ++_roundSequence);
                if (at >= 0)
                    rounds[at] = round;
                else
                    rounds.Add(round);
            }

            var text = StepWaitText(index, step);
            // #948: a for_each step's card keeps its item count while rounds are reported, as
            // ItemDone sends it; the wait text is the card's summary only. Without a tally the
            // card reads the wait, as it always has.
            var content = _items.TryGetValue(step.Id, out var items)
                ? $"{step.Id}: {ItemsText(items.Total, items.Done, items.Failed)}"
                : $"{step.Id}: {text}";
            Send(async () =>
            {
                // A repeated start with the step's id updates its card in place, as the for_each
                // item counts do (#933).
                await CardAsync(new ToolCallInfo
                {
                    ToolCallId = CardId(step),
                    ToolCallName = step.Id,
                    Phase = ToolCallPhase.Started,
                    ArgsSummary = text,
                }, content);
                await PlanTextAsync(index, text);
            });
        }
    }

    /// <summary>
    /// What a step's card and plan text read while its agents ask for input (#948): the wait of
    /// one outstanding round — when several are, the most recently reported
    /// <see cref="A2AInputRequiredState.Waiting"/> one — with the count of the others; what the
    /// step does when none waits. The caller holds <c>_lock</c>.
    /// </summary>
    private string StepWaitText(int index, WispStep step)
    {
        if (!_waitingRounds.TryGetValue(index, out var rounds) || rounds.Count == 0)
            return Doing(step);
        var shown = rounds.Count == 1
            ? rounds[0]
            : rounds.Where(r => r.State == A2AInputRequiredState.Waiting)
                      .OrderByDescending(r => r.ReportedAt).FirstOrDefault()
              ?? rounds.OrderByDescending(r => r.ReportedAt).First();
        var text = RoundText(shown);
        return rounds.Count > 1 ? $"{text} (+{rounds.Count - 1} more)" : text;
    }

    /// <summary>One outstanding round's wait, its question cut to #933's limit.</summary>
    private static string RoundText(WaitingRound round) =>
        InputText(round.State == A2AInputRequiredState.Waiting ? "waiting for input" : "queued for input", round.Question);

    // ── Start and end ───────────────────────────────────────────────────────

    /// <summary>
    /// Tells the UI the wisp started: on the timer, or at once when an LLM step starts (its tool
    /// calls report as the wisp's straight away, so the wisp must be known first). Everything is
    /// queued under the lock that decides it, so no step event or end can overtake the start.
    /// </summary>
    internal void Announce()
    {
        lock (_lock)
        {
            if (_finished || Announced)
                return;
            Announced = true;

            EnqueueLocked(async () =>
            {
                await _reporter.Events.BroadcastAsync(new WispStarted
                {
                    WispId = WispId,
                    BatchId = BatchId,
                    ThreadId = ThreadId,
                    Description = Description,
                    SavedFrom = _savedFrom,
                    RetryOf = _retryOf,
                    StartedByKind = _startedBy?.Kind,
                    StartedByName = _startedBy?.Name,
                    ParentToolCallId = ParentToolCallId,
                    StepCount = _definition.Steps.Count,
                    StartedAt = StartedAt,
                });
                await _reporter.Events.BroadcastAsync(new PlanSnapshot
                {
                    ThreadId = ThreadId,
                    Source = ReplySource.Wisp(WispId),
                    Items = Plan(),
                });
            });
            // What happened before the announcement, in order after it.
            foreach (var send in _held)
                EnqueueLocked(send);
            _held.Clear();
        }
    }

    /// <summary>How long the wisp has run, by the reporter's clock.</summary>
    public TimeSpan Elapsed => _reporter.Clock.GetUtcNow() - StartedAt;

    /// <summary>
    /// Reports the end. <paramref name="thrown"/> is the error when the executor threw instead of
    /// returning. With <paramref name="wait"/> false (a cancelled run) it doesn't wait for the
    /// queued events to go out. <paramref name="retryOf"/> is the run's settled retry link (#949) —
    /// the caller's own, or one inferred at the end; null falls back to the link the run started with.
    /// </summary>
    public async Task FinishAsync(WispExecutionResult result, string? thrown = null, bool wait = true, string? retryOf = null)
    {
        var failedStep = result.StepResults.FirstOrDefault(s => !s.IsSuccess && !s.WasSkipped && !s.FailureHandled);
        var guardSkipped = result.StepResults.Where(s => s.WasSkipped && s.SkipReason == WispCondition.SkippedByWhen)
            .Select(s => s.StepId).ToList();
        var forEach = result.StepResults.Where(s => s.ItemOutcome is not null).Select(s => new WispForEachTally
        {
            StepId = s.StepId,
            Total = s.ItemOutcome!.Total,
            Succeeded = s.ItemOutcome.Succeeded,
            Failed = s.ItemOutcome.Failed,
            Skipped = s.ItemOutcome.Skipped,
            Filtered = s.ItemOutcome.Filtered,
        }).ToList();
        var finished = new WispFinished
        {
            WispId = WispId,
            BatchId = BatchId,
            ThreadId = ThreadId,
            Description = Description,
            SavedFrom = _savedFrom,
            RetryOf = retryOf ?? _retryOf,
            StartedByKind = _startedBy?.Kind,
            StartedByName = _startedBy?.Name,
            ParentToolCallId = ParentToolCallId,
            StepCount = _definition.Steps.Count,
            Succeeded = result.IsSuccess,
            StepsCompleted = result.StepResults.Count(s => s.IsSuccess || s.WasSkipped || s.FailureHandled),
            DurationMs = (long)result.Duration.TotalMilliseconds,
            FailedStepId = result.IsSuccess ? null : failedStep?.StepId,
            FailureCategory = result.IsSuccess ? null : failedStep?.Error?.Category.ToString(),
            FailedToolName = result.IsSuccess ? null : failedStep?.Error?.ToolName,
            Error = result.IsSuccess ? null : Truncate(thrown ?? failedStep?.Error?.Message),
            GuardSkippedSteps = guardSkipped.Count > 0 ? guardSkipped : null,
            ForEach = forEach.Count > 0 ? forEach : null,
            // #948: counted per execution (WispInputRoundTally), headless or not.
            InputRounds = result.InputRounds,
            StartedAt = StartedAt,
            FinishedAt = _reporter.Clock.GetUtcNow(),
        };

        Task tail;
        lock (_lock)
        {
            _finished = true;
            _held.Clear();
            EnqueueLocked(() => _reporter.Events.BroadcastAsync(finished));
            tail = _tail;
        }
        _announceTimer?.Dispose();
        _reporter.Forget(WispId);

        // Bounded: a stuck bus mustn't hold up the spawn_wisps call.
        if (wait)
            await Task.WhenAny(tail, Task.Delay(TimeSpan.FromSeconds(2)));
    }

    // ── Sending ─────────────────────────────────────────────────────────────

    /// <summary>Sends now when the wisp has been announced, else holds it for the announcement.</summary>
    private void Send(Func<Task> send)
    {
        lock (_lock)
        {
            if (_finished)
                return;
            if (!Announced)
                _held.Add(send);
            else
                EnqueueLocked(send);
        }
    }

    /// <summary>
    /// Runs <paramref name="send"/> after everything queued before it, so events arrive in order.
    /// Never throws. The caller holds <c>_lock</c>, so the order matches the decisions made under it.
    /// </summary>
    private void EnqueueLocked(Func<Task> send) =>
        _tail = _tail.ContinueWith(async _ =>
        {
            try
            {
                await send();
            }
            catch (Exception ex)
            {
                _reporter.Logger.LogDebug(ex, "Could not report wisp {WispId} activity", WispId);
            }
        }, TaskScheduler.Default).Unwrap();


    private Task DeltaAsync(int index)
    {
        if (!Announced)
            return Task.CompletedTask;
        PlanItem item;
        lock (_lock)
            item = Item(index);
        return _reporter.Events.BroadcastAsync(new PlanDelta
        {
            ThreadId = ThreadId,
            Source = ReplySource.Wisp(WispId),
            Item = item,
        });
    }

    /// <summary>
    /// The step's plan text with <paramref name="doing"/> in place of what the step does, so a
    /// step waiting on an agent's input reads differently in the plan (#948). As
    /// <see cref="DeltaAsync"/>: only once the wisp has been announced.
    /// </summary>
    private Task PlanTextAsync(int index, string doing)
    {
        if (!Announced)
            return Task.CompletedTask;
        var step = _definition.Steps[index];
        PlanItem item;
        lock (_lock)
            item = new PlanItem { Id = step.Id, Description = $"{step.Id} · {doing}", Status = _status[index] };
        return _reporter.Events.BroadcastAsync(new PlanDelta
        {
            ThreadId = ThreadId,
            Source = ReplySource.Wisp(WispId),
            Item = item,
        });
    }

    private Task CardAsync(ToolCallInfo card, string content)
    {
        var reply = new AgentReply
        {
            Content = content,
            SessionId = ThreadId,
            AgentName = WispId,
            IsFinal = false,
            ToolCall = card,
            Source = ReplySource.Wisp(WispId),
        };
        return _reporter.Publisher.PublishAsync(
            $"{UserProxyTopics.UserResponse}.{_reporter.AgentName}",
            reply.ToEnvelope<AgentReply>(source: _reporter.AgentName));
    }

    private List<PlanItem> Plan()
    {
        lock (_lock)
            return [.. _definition.Steps.Select((_, i) => Item(i))];
    }

    private PlanItem Item(int index)
    {
        var step = _definition.Steps[index];
        return new PlanItem
        {
            Id = step.Id,
            Description = step.Mode == StepMode.Set ? step.Id : $"{step.Id} · {Doing(step)}",
            Status = _status[index],
        };
    }

    private bool Valid(int index) => index >= 0 && index < _status.Length;

    private string CardId(WispStep step) => $"{WispId}:{step.Id}";

    /// <summary>What a step does, by name only: the tool it calls, the agent it waits for, or "LLM step".</summary>
    internal static string Doing(WispStep step) => step switch
    {
        { Mode: StepMode.Llm } => "LLM step",
        { Mode: StepMode.Set } => "set",
        { Gateway: GatewayType.A2A } => $"waiting for {step.Agent ?? "an agent"}",
        { Server: { Length: > 0 } server, Tool: { Length: > 0 } tool } when !tool.Contains("__", StringComparison.Ordinal) => $"{server}__{tool}",
        _ => step.Tool ?? step.Id,
    };

    /// <summary>
    /// A direct step whose failure <c>on_failure: skip_to</c> handles, by the rule
    /// <see cref="WispExecutor"/>'s loop applies: the wisp goes on, and the step's card isn't a failure.
    /// </summary>
    internal static bool HandledBySkipTo(WispStep step) =>
        step.Mode == StepMode.Direct
        && step.OnFailure is { } onFailure
        && string.Equals(onFailure.Action, "skip_to", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrEmpty(onFailure.SkipTo);

    internal static string ItemsText(int total, int done, int failed) =>
        failed > 0 ? $"item {done} of {total} · {failed} failed" : $"item {done} of {total}";

    /// <summary>A step waiting on an agent's input, with the agent's question cut to #933's limit.</summary>
    private static string InputText(string what, string? question) =>
        question is { Length: > 0 } q ? $"{what}: {Truncate(q)}" : what;

    internal static string? Truncate(string? text) =>
        text is null ? null
        : text.Length <= WispFinished.MaxErrorChars ? text
        : text[..(WispFinished.MaxErrorChars - 1)] + "…";

    /// <summary>
    /// One of a step's InputRequired rounds still waiting on an answer (#948), told apart from
    /// the step's other rounds by its A2A task id; <paramref name="ReportedAt"/> orders the
    /// rounds by when they were last reported.
    /// </summary>
    private sealed record WaitingRound(string TaskId, A2AInputRequiredState State, string? Question, int ReportedAt);

    /// <summary>The plan item statuses the UI reads (<c>PlanItem.Status</c>).</summary>
    private static class PlanStatus
    {
        public const string Pending = "pending";
        public const string InProgress = "in_progress";
        public const string Completed = "completed";
    }

    private sealed class Both(IDisposable first, IDisposable second) : IDisposable
    {
        public void Dispose()
        {
            first.Dispose();
            second.Dispose();
        }
    }
}
