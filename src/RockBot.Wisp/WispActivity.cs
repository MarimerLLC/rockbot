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
        WispDefinition definition, string wispId, string batchId, string? savedFrom, WispStartedBy? startedBy)
    {
        if (ToolProgressNotifier.Current is not { } caller)
            return null;

        var run = new WispRun(this, caller, definition, wispId, batchId, savedFrom, startedBy,
            CurrentToolCallContext.CallId);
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
    private readonly WispStartedBy? _startedBy;
    private readonly Lock _lock = new();
    private readonly string[] _status;
    private readonly Dictionary<string, (int Done, int Failed, DateTimeOffset SentAt)> _items = new(StringComparer.Ordinal);
    private readonly List<Func<Task>> _held = [];
    private Task _tail = Task.CompletedTask;
    private ITimer? _announceTimer;
    private bool _finished;
    private int _inputRounds;

    public WispRun(WispActivityReporter reporter, ToolProgressContext caller, WispDefinition definition,
        string wispId, string batchId, string? savedFrom, WispStartedBy? startedBy, string? parentToolCallId)
    {
        _reporter = reporter;
        _caller = caller;
        _definition = definition;
        _savedFrom = savedFrom;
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
    public DateTimeOffset StartedAt { get; }
    public string Description => _definition.Description;

    /// <summary>The InputRequired rounds reported so far (#948): one per question an agent asked for.</summary>
    internal int InputRounds => _inputRounds;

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
        lock (_lock) _status[index] = PlanStatus.Completed;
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
        lock (_lock) _status[index] = PlanStatus.Completed;
        Send(() => DeltaAsync(index));
    }

    /// <summary>One <c>for_each</c> item finished. Sent at most every <see cref="WispActivityReporter.ItemProgressInterval"/> per step.</summary>
    public void ItemDone(string stepId, int total, bool failed)
    {
        var now = _reporter.Clock.GetUtcNow();
        int done, failedCount;
        lock (_lock)
        {
            var (d, f, sentAt) = _items.GetValueOrDefault(stepId, (0, 0, StartedAt));
            done = d + 1;
            failedCount = f + (failed ? 1 : 0);
            var due = now - sentAt >= WispActivityReporter.ItemProgressInterval && done < total;
            _items[stepId] = (done, failedCount, due ? now : sentAt);
            if (!due)
                return;
        }
        var step = _definition.Steps.FirstOrDefault(s => s.Id == stepId);
        if (step is null)
            return;
        var text = ItemsText(total, done, failedCount);
        Send(() => CardAsync(new ToolCallInfo
        {
            ToolCallId = CardId(step),
            ToolCallName = step.Id,
            Phase = ToolCallPhase.Started,
            ArgsSummary = Doing(step),
        }, $"{step.Id}: {text}"));
    }

    // ── A2A input rounds (#948) ─────────────────────────────────────────────

    /// <summary>
    /// The handler a step's A2A input rounds report through while the step runs. The round is
    /// answered on the wisp's behalf (#914); until it is, the step's card and plan text read as
    /// waiting on the agent's question rather than as progress.
    /// </summary>
    internal A2AInputRequiredReport.Handler A2AReportHandler(int index, WispStep step) =>
        (_, _, state, question) => ReportA2AInput(index, step, state, question);

    private void ReportA2AInput(int index, WispStep step, A2AInputRequiredState state, string? question)
    {
        if (!Valid(index) || step.Mode == StepMode.Set)
            return;
        // One entry report per round (#914): the rounds the wisp needed, for WispFinished.
        if (state != A2AInputRequiredState.Answered)
            lock (_lock) _inputRounds++;
        var text = state switch
        {
            A2AInputRequiredState.Waiting => InputText("waiting for input", question),
            A2AInputRequiredState.QueuedBehindRound => InputText("queued for input", question),
            // The answer is sent: the step is back to waiting for the agent to carry on.
            _ => Doing(step),
        };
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
            }, $"{step.Id}: {text}");
            await PlanTextAsync(index, text);
        });
    }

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
    /// queued events to go out.
    /// </summary>
    public async Task FinishAsync(WispExecutionResult result, string? thrown = null, bool wait = true)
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
            InputRounds = _inputRounds,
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
