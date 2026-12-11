using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RockBot.Host;
using RockBot.Messaging;
using RockBot.UserProxy;

namespace RockBot.Subagent;

/// <summary>
/// Singleton manager for spawning and tracking subagent runs.
/// </summary>
public sealed class SubagentManager(
    IServiceScopeFactory scopeFactory,
    IOptions<SubagentOptions> options,
    IMessagePublisher publisher,
    AgentIdentity agent,
    ILogger<SubagentManager> logger,
    ISessionWorkRegistry? sessionWorkRegistry = null,
    IAgentEventPublisher? eventPublisher = null) : ISubagentManager, ISubagentSessionResolver
{
    private readonly ConcurrentDictionary<string, SubagentEntry> _active = new();
    private readonly Lock _spawnLock = new();

    // Short-lived record of recently-removed subagents (runId -> owning primary session).
    // A late A2A reply can arrive after a subagent has exited and been pulled from _active;
    // the tombstone lets ISubagentSessionResolver still recover the primary to fold into.
    // The consolidation gate also reads them (#858): a finished sibling's result may not have
    // reached the gate yet. Retention comfortably exceeds the A2A invocation timeout so late
    // replies resolve.
    private static readonly TimeSpan TombstoneRetention = TimeSpan.FromHours(2);
    private readonly ConcurrentDictionary<string, FinishedSubagent> _tombstones = new();

    public async Task<string> SpawnAsync(
        string description,
        string? context,
        int? timeoutMinutes,
        string primarySessionId,
        CancellationToken ct,
        string? batchId = null,
        bool consolidate = true,
        int? maxIterations = null,
        string? originatingUserRequest = null,
        IReadOnlyList<SubagentInput>? inputs = null)
    {
        originatingUserRequest = CapOriginatingRequest(originatingUserRequest);

        // #685: the spawning run's consequential-action scope (set by AgentLoopRunner.RunAsync on
        // this async flow). The subagent runs under it, as a subagent of that run.
        var actionGate = ActionGateContext.Scope?.ForSubagent();

        // #665: research and synthesis need room to search, read and cross-check. A cap the primary
        // set lower than the floor produced an outline written mostly from model priors.
        var floor = options.Value.ResearchIterationFloor;
        if (ApplyResearchIterationFloor(description, maxIterations, floor) is { } raised && raised != maxIterations)
        {
            logger.LogInformation(
                "Subagent spawn: raised max_iterations from {Requested} to {Floor} for a research/synthesis task",
                maxIterations, raised);
            maxIterations = raised;
        }

        var opts = options.Value;
        var runId = Guid.NewGuid().ToString("N")[..12];
        var subagentSessionId = $"subagent-{runId}";
        var timeoutMin = timeoutMinutes ?? opts.DefaultTimeoutMinutes;
        var timeoutSpan = TimeSpan.FromMinutes(timeoutMin);
        // Do NOT link to the caller's ct — that token is the session token which gets
        // canceled when the next user message arrives. Subagents are independent background
        // work that must survive new user messages. They cancel only on their own timeout
        // or via explicit CancelAsync.
        var cts = new CancellationTokenSource();
        cts.CancelAfter(timeoutSpan);

        // #715: user messages sent after this moment amend the request the subagent was spawned for.
        var spawnedAt = DateTimeOffset.UtcNow;

        // #795: the tool call that spawned it, and a gate that holds the run back until its started
        // event is out, so a run that ends at once can't report finishing before it reported starting.
        var parentToolCallId = CurrentToolCallContext.CallId;
        var finishGuard = new SubagentFinishGuard();
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Checking the limit and registering the subagent happen under one lock, with no await
        // between them, so overlapping spawns can't both take the last slot.
        lock (_spawnLock)
        {
            // Clean up completed tasks first
            foreach (var key in _active.Keys.ToList())
            {
                if (_active.TryGetValue(key, out var entry) && entry.Task.IsCompleted)
                    RemoveActive(key);
            }

            if (_active.Count >= opts.MaxConcurrentSubagents)
            {
                cts.Dispose();
                logger.LogWarning("Subagent limit reached ({Max}); rejecting spawn request", opts.MaxConcurrentSubagents);
                return $"Error: maximum concurrent subagents ({opts.MaxConcurrentSubagents}) already running. " +
                       $"Use list_subagents to see active tasks or cancel_subagent to free a slot.";
            }

            var task = RunSubagentAsync(runId, subagentSessionId, description, context, primarySessionId, batchId, consolidate, maxIterations, originatingUserRequest, inputs, actionGate, spawnedAt, timeoutSpan, finishGuard, startGate.Task, cts.Token);

            _active[runId] = new SubagentEntry
            {
            RunId = runId,
            SubagentSessionId = subagentSessionId,
            PrimarySessionId = primarySessionId,
            Description = description,
            StartedAt = spawnedAt,
            CancellationTokenSource = cts,
            Task = task,
            BatchId = batchId,
            Consolidate = consolidate,
            OriginatingUserRequest = originatingUserRequest,
            ActionGate = actionGate,
                ParentToolCallId = parentToolCallId,
                FinishGuard = finishGuard,
            };
        }

        // #665: the subagent's tool calls (and those of its workers and wisps) count toward the
        // primary's conversation in the session work registry. Linked before the run starts (it
        // waits on the start gate below).
        sessionWorkRegistry?.LinkSession(subagentSessionId, primarySessionId);
        sessionWorkRegistry?.LinkSession($"subagent/{runId}", primarySessionId);

        try
        {
            await PublishEventAsync(new SubagentStarted
            {
                SubagentRunId = runId,
                Kind = ReplySourceKind.Subagent,
                Description = description,
                ThreadId = SessionIds.Raw(primarySessionId),
                ParentToolCallId = parentToolCallId,
                StartedAt = spawnedAt,
            });
        }
        finally
        {
            startGate.TrySetResult();
        }

        SubagentDiagnostics.Spawns.Add(1);
        SubagentDiagnostics.Active.Add(1);

        logger.LogInformation(
            "Spawned subagent {RunId} (session {SessionId}) for primary session {PrimarySessionId}",
            runId, subagentSessionId, primarySessionId);

        return runId;
    }

    public async Task<bool> CancelAsync(string runId)
    {
        if (!_active.TryGetValue(runId, out var entry))
            return false;

        await entry.CancellationTokenSource.CancelAsync();
        try { await entry.Task.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* ignore */ }
        RemoveActive(runId);
        // The run normally reports itself finished as it unwinds; one that didn't stop in time is
        // reported here, and the guard keeps it to one event either way.
        await PublishFinishedAsync(runId, entry.PrimarySessionId, entry.FinishGuard, SubagentOutcome.Cancelled, "Cancelled by request");
        logger.LogInformation("Cancelled subagent {RunId}", runId);
        return true;
    }

    public IReadOnlyList<SubagentEntry> ListActive()
    {
        RemoveCompleted();
        return _active.Values.ToList();
    }

    public IReadOnlyList<FinishedSubagent> ListRecentlyFinished()
    {
        RemoveCompleted();
        return _tombstones.Values.ToList();
    }

    private void RemoveCompleted()
    {
        foreach (var key in _active.Keys.ToList())
        {
            if (_active.TryGetValue(key, out var e) && e.Task.IsCompleted)
                RemoveActive(key);
        }
    }

    private async Task RunSubagentAsync(
        string runId,
        string subagentSessionId,
        string description,
        string? context,
        string primarySessionId,
        string? batchId,
        bool consolidate,
        int? maxIterations,
        string? originatingUserRequest,
        IReadOnlyList<SubagentInput>? inputs,
        ActionGateScope? actionGate,
        DateTimeOffset spawnedAt,
        TimeSpan timeout,
        SubagentFinishGuard finishGuard,
        Task startGate,
        CancellationToken ct)
    {
        // Let SpawnAsync register this run and announce it first.
        await startGate;

        // #948: a subagent's agent rounds are its own, not the wisp step's that spawned it.
        using var noInputReport = A2AInputRequiredReport.Begin(null);

        SubagentRunOutcome? outcome = null;
        string? startError = null;
        // SubagentRunner.RunAsync handles all its own exit paths (success, failure,
        // cancellation) and always publishes a SubagentResultMessage before returning.
        // This outer try/catch covers failures that occur before the runner even starts
        // (e.g. DI resolution errors) so the primary agent is always notified.
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var runner = scope.ServiceProvider.GetRequiredService<SubagentRunner>();
            outcome = await runner.RunAsync(runId, subagentSessionId, description, context, primarySessionId, batchId, consolidate, maxIterations, timeout, ct,
                originatingUserRequest: originatingUserRequest, inputs: inputs, actionGate: actionGate, spawnedAt: spawnedAt);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Subagent {RunId} failed before runner could start", runId);
            startError = ex.Message;

            // Publish a failure result so the primary agent is always informed,
            // even when the runner never started.
            try
            {
                var result = new SubagentResultMessage
                {
                    RunId = runId,
                    SubagentSessionId = subagentSessionId,
                    PrimarySessionId = primarySessionId,
                    Output = $"Subagent failed to start: {ex.Message}",
                    IsSuccess = false,
                    Error = ex.Message,
                    Timestamp = DateTimeOffset.UtcNow,
                    BatchId = batchId,
                    Consolidate = consolidate,
                    OriginatingUserRequest = originatingUserRequest,
                    SpawnedAt = spawnedAt,
                    Description = description,
                    // #683: it never ran, so it made no tool calls.
                    ToolCalls = [],
                    ToolCallCount = 0,
                    RunOrigin = actionGate is null ? null : ActionGateScope.LogName(actionGate.Origin),
                    UserAskedFor = actionGate?.UserAskedFor is { } askedFor ? CompletionEvalTriggers.LogName(askedFor) : null,
                };
                var envelope = result.ToEnvelope<SubagentResultMessage>(source: $"subagent-{runId}");
                await publisher.PublishAsync($"{SubagentTopics.Result}.{agent.Name}", envelope, CancellationToken.None);
            }
            catch (Exception pubEx)
            {
                logger.LogError(pubEx, "Failed to publish failure result for subagent {RunId}", runId);
            }
        }
        finally
        {
            SubagentDiagnostics.Active.Add(-1);
            RemoveActive(runId);

            var eventOutcome = outcome?.EventOutcome
                ?? (ct.IsCancellationRequested ? SubagentOutcome.Cancelled : SubagentOutcome.Failed);
            await PublishFinishedAsync(runId, primarySessionId, finishGuard, eventOutcome, outcome?.Error ?? startError);
        }
    }

    private async Task PublishFinishedAsync(
        string runId, string primarySessionId, SubagentFinishGuard guard, string outcome, string? error)
    {
        if (!guard.TryFinish())
            return;

        await PublishEventAsync(new SubagentFinished
        {
            SubagentRunId = runId,
            Kind = ReplySourceKind.Subagent,
            ThreadId = SessionIds.Raw(primarySessionId),
            Outcome = outcome,
            Error = outcome == SubagentOutcome.Success ? null : error,
            FinishedAt = DateTimeOffset.UtcNow,
        });
    }

    private async Task PublishEventAsync<T>(T evt) where T : class
    {
        if (eventPublisher is null)
            return;

        try
        {
            await eventPublisher.BroadcastAsync(evt, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to publish {Type}", typeof(T).Name);
        }
    }

    /// <summary>Longest originating user request kept with a task; the evaluator reads less than this.</summary>
    internal const int MaxOriginatingRequestChars = 4000;

    /// <summary>
    /// The <c>max_iterations</c> to run with (#665): <paramref name="requested"/> raised to
    /// <paramref name="floor"/> when the description asks for research or synthesis and the
    /// requested cap is below the floor. An unset cap (model default) is left alone.
    /// </summary>
    internal static int? ApplyResearchIterationFloor(string description, int? requested, int floor) =>
        requested is { } cap && floor > 0 && cap < floor && IsResearchOrSynthesisTask(description)
            ? floor
            : requested;

    /// <summary>True when the description asks the subagent to research, verify, ground, synthesize, outline or draft.</summary>
    internal static bool IsResearchOrSynthesisTask(string description) =>
        !string.IsNullOrWhiteSpace(description) && ResearchVerbRegex.IsMatch(description);

    private static readonly System.Text.RegularExpressions.Regex ResearchVerbRegex = new(
        @"\b(research\w*|investigat\w*|verif\w*|ground\w*|synthesi[sz]\w*|outlin\w*|draft\w*)\b" +
        @"|\b(write|writing|create|creating|build|building|produce|producing|prepare|preparing)\b[^.\n]{0,60}?\b(deck|slides?|presentation|document|doc|report|white\s*paper|article|essay|brief)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase
        | System.Text.RegularExpressions.RegexOptions.CultureInvariant
        | System.Text.RegularExpressions.RegexOptions.Compiled);

    internal static string? CapOriginatingRequest(string? request) =>
        string.IsNullOrWhiteSpace(request) ? null
        : request.Length > MaxOriginatingRequestChars ? request[..MaxOriginatingRequestChars]
        : request;

    /// <summary>
    /// Removes a subagent from the active set and records a tombstone of its owning primary
    /// session so a late A2A reply can still be folded back after the subagent has exited.
    /// The tombstone is written before the entry leaves <c>_active</c>, so a caller that reads
    /// <see cref="ListActive"/> and then <see cref="ListRecentlyFinished"/> always sees it in one
    /// of the two (#858).
    /// </summary>
    private void RemoveActive(string runId)
    {
        if (_active.TryGetValue(runId, out var entry))
        {
            _tombstones.TryAdd(runId, new FinishedSubagent(
                runId, entry.PrimarySessionId, entry.BatchId, entry.Consolidate, DateTimeOffset.UtcNow));
            _active.TryRemove(runId, out _);
        }
        PruneTombstones();
    }

    private void PruneTombstones()
    {
        var cutoff = DateTimeOffset.UtcNow - TombstoneRetention;
        foreach (var (key, value) in _tombstones)
        {
            if (value.FinishedAt < cutoff)
                _tombstones.TryRemove(key, out _);
        }
    }

    // ── ISubagentSessionResolver ──────────────────────────────────────────────
    // A subagent's A2A session id is its working-memory namespace, "subagent/{runId}"
    // (see SubagentRunner). Defensively also accept "session/subagent-{runId}" and the
    // bare "subagent-{runId}" form used elsewhere. _active is keyed by the raw runId.

    public bool IsSubagentSession(string sessionId) => TryExtractRunId(sessionId, out _);

    public bool IsActive(string sessionId) =>
        TryExtractRunId(sessionId, out var runId)
        && _active.TryGetValue(runId, out var e)
        && !e.Task.IsCompleted;

    public string? ResolvePrimarySession(string sessionId)
    {
        if (!TryExtractRunId(sessionId, out var runId))
            return null;
        if (_active.TryGetValue(runId, out var entry))
            return entry.PrimarySessionId;
        if (_tombstones.TryGetValue(runId, out var tomb))
            return tomb.PrimarySessionId;
        return null;
    }

    private static bool TryExtractRunId(string sessionId, out string runId)
    {
        runId = string.Empty;
        if (string.IsNullOrEmpty(sessionId))
            return false;

        foreach (var prefix in new[] { "subagent/", "session/subagent-", "subagent-" })
        {
            if (sessionId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                runId = sessionId[prefix.Length..];
                return runId.Length > 0;
            }
        }
        return false;
    }
}
