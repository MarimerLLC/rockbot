using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RockBot.Messaging;

namespace RockBot.UserProxy;

/// <summary>
/// Hosted service that bridges human users to the message bus.
/// Manages a subscription to agent replies and correlates them to pending requests.
/// </summary>
public sealed class UserProxyService(
    IMessagePublisher publisher,
    IMessageSubscriber subscriber,
    IUserFrontend frontend,
    UserProxyOptions options,
    ILogger<UserProxyService> logger,
    Func<HttpClient>? httpClientFactory = null) : IHostedService
{
    // Per-run proxies (the CLI) mark their reply queues ephemeral so they don't outlive the process.
    private SubscriptionOptions QueueOptions => new() { Ephemeral = options.EphemeralQueues };

    private readonly ConcurrentDictionary<string, PendingTurn> _pending = new();

    // #841: other sessions' results the frontend showed, attached to the next message sent.
    private readonly RelatedReplyTracker _relatedReplies = new();

    // Correlation ids of turns that already ended, so a run event trailing the final reply
    // (RunFinished normally follows it) isn't passed to the frontend as a late event.
    private readonly ConcurrentDictionary<string, byte> _endedTurns = new();
    private const int MaxEndedTurns = 256;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ConversationHistoryResponse>> _pendingHistory = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<AgentInfoResponse>> _pendingAgentInfo = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<SaveResponseAck>> _pendingSaveResponse = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ListSavedResponsesResponse>> _pendingListSaved = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<GetSavedResponseResponse>> _pendingGetSaved = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<DeleteSavedResponseAck>> _pendingDeleteSaved = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ActiveStatusResponse>> _pendingActiveStatus = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<AttachmentUploadResponse>> _pendingUpload = new();

    // MCP sign-in (#738): replies arrive on the point-to-point topic, outcomes on the broadcast one.
    private readonly ConcurrentDictionary<string, TaskCompletionSource<MessageEnvelope>> _pendingSignInReplies = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<AgentIntrospectionResponse>> _pendingIntrospection = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<McpSignInStatus>> _signInWaiters = new();
    private readonly ConcurrentDictionary<string, McpSignInStatus> _settledSignIns = new();
    private ISubscription? _subscription;
    private ISubscription? _p2pSubscription;
    private ISubscription? _eventSubscription;
    private ISubscription? _notificationSubscription;
    private ISubscription? _historySubscription;
    private ISubscription? _agentInfoSubscription;
    private ISubscription? _activeStatusSubscription;
    private ISubscription? _saveResponseSubscription;
    private ISubscription? _listSavedSubscription;
    private ISubscription? _getSavedSubscription;
    private ISubscription? _deleteSavedSubscription;
    private ISubscription? _uploadSubscription;
    private bool _historyInitialized;
    private bool _agentInfoInitialized;
    private bool _saveResponseInitialized;
    private bool _listSavedInitialized;
    private bool _getSavedInitialized;
    private bool _deleteSavedInitialized;
    private bool _activeStatusInitialized;
    private bool _uploadInitialized;
    private readonly SemaphoreSlim _historyInitLock = new(1, 1);
    private readonly SemaphoreSlim _agentInfoInitLock = new(1, 1);
    private readonly SemaphoreSlim _activeStatusInitLock = new(1, 1);
    private readonly SemaphoreSlim _saveResponseInitLock = new(1, 1);
    private readonly SemaphoreSlim _listSavedInitLock = new(1, 1);
    private readonly SemaphoreSlim _getSavedInitLock = new(1, 1);
    private readonly SemaphoreSlim _deleteSavedInitLock = new(1, 1);
    private readonly SemaphoreSlim _uploadInitLock = new(1, 1);
    private CancellationTokenSource? _cts;

    public bool IsConnected { get; private set; }
    public event Action? OnConnectionChanged;

    /// <summary>
    /// Broadcast topic that every connected user proxy subscribes to. Carries
    /// unsolicited messages (subagent completions, schedule output, A2A
    /// status updates) that aren't tied to any one originator.
    /// </summary>
    internal string UserResponseBroadcastTopic =>
        $"{UserProxyTopics.UserResponse}.{options.AgentName}";

    /// <summary>
    /// Per-proxy point-to-point topic for correlated replies. <c>SendAsync</c>
    /// sets this as the envelope's <c>replyTo</c>, the agent honors it in
    /// <c>UserMessageHandler</c>, and only the originating proxy receives the
    /// reply. Stops a sibling proxy (e.g. Blazor) from seeing a CLI's correlated
    /// reply land on the broadcast topic and rendering it as an "unsolicited"
    /// chat bubble.
    /// </summary>
    internal string UserResponsePointToPointTopic =>
        $"{UserProxyTopics.UserResponse}.{options.AgentName}.{options.ProxyId}";

    /// <summary>
    /// Broadcast topic for structured events not tied to one turn: subagent and worker
    /// lifecycle, active-work snapshots, subagent plans.
    /// </summary>
    internal string UserEventTopic => $"{UserProxyTopics.UserEvent}.{options.AgentName}";

    /// <summary>Broadcast topic carrying <see cref="UserNotification"/>s for the user (#896).</summary>
    internal string NotificationTopic => $"{UserProxyTopics.Notification}.{options.AgentName}";

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        try
        {
            await SubscribeAllAsync(cancellationToken);

            IsConnected = true;
            OnConnectionChanged?.Invoke();
            logger.LogInformation(
                "User proxy {ProxyId} subscribed to {Broadcast} and {PointToPoint}",
                options.ProxyId, UserResponseBroadcastTopic, UserResponsePointToPointTopic);
        }
        catch (Exception ex)
        {
            IsConnected = false;
            OnConnectionChanged?.Invoke();
            logger.LogError(ex,
                "User proxy {ProxyId} failed to subscribe to {Broadcast} / {PointToPoint}",
                options.ProxyId, UserResponseBroadcastTopic, UserResponsePointToPointTopic);

            if (options.MaxSubscribeRetries > 0)
            {
                // Fire-and-forget: retry in the background using the linked CTS
                _ = RetrySubscribeAsync(_cts.Token);
            }
        }
    }

    /// <summary>
    /// Subscribes the broadcast and point-to-point response topics with distinct
    /// queue names. Disposes any partial subscription on failure so a retry starts
    /// from a clean slate.
    /// </summary>
    private async Task SubscribeAllAsync(CancellationToken ct)
    {
        ISubscription? broadcast = null;
        ISubscription? p2p = null;
        ISubscription? events = null;
        ISubscription? notifications = null;
        try
        {
            broadcast = await subscriber.SubscribeAsync(
                UserResponseBroadcastTopic,
                $"user-proxy.{options.ProxyId}",
                HandleResponseAsync,
                QueueOptions,
                ct);

            p2p = await subscriber.SubscribeAsync(
                UserResponsePointToPointTopic,
                $"user-proxy.{options.ProxyId}.p2p",
                HandleResponseAsync,
                QueueOptions,
                ct);

            events = await subscriber.SubscribeAsync(
                UserEventTopic,
                $"user-proxy.{options.ProxyId}.events",
                HandleEventAsync,
                QueueOptions,
                ct);

            notifications = await subscriber.SubscribeAsync(
                NotificationTopic,
                $"user-proxy.{options.ProxyId}.notify",
                HandleNotificationAsync,
                QueueOptions,
                ct);

            _subscription = broadcast;
            _p2pSubscription = p2p;
            _eventSubscription = events;
            _notificationSubscription = notifications;
        }
        catch
        {
            if (broadcast is not null) await broadcast.DisposeAsync();
            if (p2p is not null) await p2p.DisposeAsync();
            if (events is not null) await events.DisposeAsync();
            if (notifications is not null) await notifications.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Retries the <c>user.response</c> subscription with exponential backoff until it
    /// succeeds or the service is stopped.
    /// </summary>
    private async Task RetrySubscribeAsync(CancellationToken ct)
    {
        var delay = options.SubscribeRetryBaseDelay;

        for (var attempt = 1; attempt <= options.MaxSubscribeRetries; attempt++)
        {
            try
            {
                await Task.Delay(delay, ct);
            }
            catch (OperationCanceledException)
            {
                // Service is stopping — exit silently
                return;
            }

            try
            {
                await SubscribeAllAsync(ct);

                IsConnected = true;
                OnConnectionChanged?.Invoke();
                logger.LogInformation(
                    "User proxy {ProxyId} subscribed to {Broadcast} and {PointToPoint} on retry attempt {Attempt}",
                    options.ProxyId, UserResponseBroadcastTopic, UserResponsePointToPointTopic, attempt);
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "User proxy {ProxyId} retry attempt {Attempt} failed for {Broadcast} / {PointToPoint}",
                    options.ProxyId, attempt, UserResponseBroadcastTopic, UserResponsePointToPointTopic);

                // Exponential backoff capped at MaxSubscribeRetryDelay
                delay = TimeSpan.FromTicks(Math.Min(
                    delay.Ticks * 2,
                    options.MaxSubscribeRetryDelay.Ticks));
            }
        }

        logger.LogError(
            "User proxy {ProxyId} exhausted all {MaxRetries} retry attempts for {Broadcast} / {PointToPoint}",
            options.ProxyId, options.MaxSubscribeRetries, UserResponseBroadcastTopic, UserResponsePointToPointTopic);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        IsConnected = false;
        OnConnectionChanged?.Invoke();

        // Signal the retry loop (and any other linked work) to stop.
        // ObjectDisposedException can occur when StopAsync is called more than once
        // (e.g. test cleanup after an explicit stop) — safe to ignore during shutdown.
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }

        foreach (var kvp in _pendingSignInReplies)
        {
            if (_pendingSignInReplies.TryRemove(kvp.Key, out var tcs))
                tcs.TrySetCanceled();
        }
        foreach (var kvp in _pendingIntrospection)
        {
            if (_pendingIntrospection.TryRemove(kvp.Key, out var tcs))
                tcs.TrySetCanceled();
        }
        foreach (var kvp in _signInWaiters)
        {
            if (_signInWaiters.TryRemove(kvp.Key, out var tcs))
                tcs.TrySetCanceled();
        }

        // Cancel all pending requests
        foreach (var kvp in _pending)
        {
            if (_pending.TryRemove(kvp.Key, out var entry))
                entry.Reply.TrySetCanceled();
        }

        foreach (var kvp in _pendingHistory)
        {
            if (_pendingHistory.TryRemove(kvp.Key, out var tcs))
                tcs.TrySetCanceled();
        }

        foreach (var kvp in _pendingUpload)
        {
            if (_pendingUpload.TryRemove(kvp.Key, out var tcs))
                tcs.TrySetCanceled();
        }

        foreach (var kvp in _pendingAgentInfo)
        {
            if (_pendingAgentInfo.TryRemove(kvp.Key, out var tcs))
                tcs.TrySetCanceled();
        }

        foreach (var kvp in _pendingActiveStatus)
        {
            if (_pendingActiveStatus.TryRemove(kvp.Key, out var tcs))
                tcs.TrySetCanceled();
        }

        foreach (var kvp in _pendingSaveResponse)
        {
            if (_pendingSaveResponse.TryRemove(kvp.Key, out var tcs))
                tcs.TrySetCanceled();
        }

        foreach (var kvp in _pendingListSaved)
        {
            if (_pendingListSaved.TryRemove(kvp.Key, out var tcs))
                tcs.TrySetCanceled();
        }

        foreach (var kvp in _pendingGetSaved)
        {
            if (_pendingGetSaved.TryRemove(kvp.Key, out var tcs))
                tcs.TrySetCanceled();
        }

        foreach (var kvp in _pendingDeleteSaved)
        {
            if (_pendingDeleteSaved.TryRemove(kvp.Key, out var tcs))
                tcs.TrySetCanceled();
        }

        if (_subscription is not null)
            await _subscription.DisposeAsync();

        if (_p2pSubscription is not null)
            await _p2pSubscription.DisposeAsync();

        if (_eventSubscription is not null)
            await _eventSubscription.DisposeAsync();

        if (_notificationSubscription is not null)
            await _notificationSubscription.DisposeAsync();

        if (_historySubscription is not null)
            await _historySubscription.DisposeAsync();

        if (_agentInfoSubscription is not null)
            await _agentInfoSubscription.DisposeAsync();

        if (_activeStatusSubscription is not null)
            await _activeStatusSubscription.DisposeAsync();

        if (_saveResponseSubscription is not null)
            await _saveResponseSubscription.DisposeAsync();

        if (_listSavedSubscription is not null)
            await _listSavedSubscription.DisposeAsync();

        if (_getSavedSubscription is not null)
            await _getSavedSubscription.DisposeAsync();

        if (_deleteSavedSubscription is not null)
            await _deleteSavedSubscription.DisposeAsync();

        if (_uploadSubscription is not null)
            await _uploadSubscription.DisposeAsync();

        _historyInitLock.Dispose();
        _agentInfoInitLock.Dispose();
        _saveResponseInitLock.Dispose();
        _listSavedInitLock.Dispose();
        _getSavedInitLock.Dispose();
        _deleteSavedInitLock.Dispose();
        _uploadInitLock.Dispose();
        _cts?.Dispose();
    }

    /// <summary>
    /// Sends a user message and awaits the correlated agent reply.
    /// Intermediate replies (<see cref="AgentReply.IsFinal"/> = false) are reported via
    /// <paramref name="progress"/> without resolving the returned task.
    /// </summary>
    /// <returns>The agent reply, or null if the timeout elapsed (or the agent was lost or failed without a reply).</returns>
    public async Task<AgentReply?> SendAsync(
        UserMessage message,
        IProgress<AgentReply>? progress = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var result = await SendTurnAsync(
            message, new TurnOptions { Progress = progress, Timeout = timeout }, cancellationToken);
        return result.Reply;
    }

    /// <summary>
    /// Sends a user message and follows the turn to its end. With an agent that sends run events
    /// (<see cref="RunStarted"/>, <see cref="RunHeartbeat"/>, <see cref="RunFinished"/>), the turn
    /// stays alive for as long as the agent keeps reporting, and ends as
    /// <see cref="TurnResultOutcome.AgentLost"/> if it goes silent; with an older agent, it waits
    /// <see cref="TurnOptions.Timeout"/> for the final reply, as <see cref="SendAsync"/> always has.
    /// Throws <see cref="OperationCanceledException"/> when <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    public async Task<TurnResult> SendTurnAsync(
        UserMessage message,
        TurnOptions? turnOptions = null,
        CancellationToken cancellationToken = default)
    {
        turnOptions ??= new TurnOptions();
        var effectiveTimeout = turnOptions.Timeout ?? options.DefaultReplyTimeout;
        var correlationId = string.IsNullOrWhiteSpace(turnOptions.CorrelationId)
            ? Guid.NewGuid().ToString("N")
            : turnOptions.CorrelationId;
        var turn = new PendingTurn(turnOptions.Progress, turnOptions.Observer);

        if (!_pending.TryAdd(correlationId, turn))
            throw new InvalidOperationException($"A turn with correlation id '{correlationId}' is already pending.");

        using var activity = UserProxyDiagnostics.Source.StartActivity("UserProxy.Send");
        activity?.SetTag("rockbot.proxy.correlation_id", correlationId);
        var sw = Stopwatch.StartNew();

        try
        {
            var (outgoing, position) = Outgoing(message);
            var envelope = outgoing.ToEnvelope<UserMessage>(
                source: options.ProxyId,
                correlationId: correlationId,
                replyTo: UserResponsePointToPointTopic,
                destination: message.TargetAgent);

            await publisher.PublishAsync($"{UserProxyTopics.UserMessage}.{options.AgentName}", envelope, cancellationToken);
            _relatedReplies.Commit(message.SessionId, position);
            UserProxyDiagnostics.MessagesSent.Add(1);

            logger.LogDebug("Published user message {CorrelationId} to {Topic}",
                correlationId, $"{UserProxyTopics.UserMessage}.{options.AgentName}");

            var result = await WaitForTurnAsync(turn, correlationId, effectiveTimeout, turnOptions.HeartbeatTimeout,
                turnOptions.MaxDuration ?? options.MaxTurnDuration, cancellationToken);
            if (result.Reply is not null)
                UserProxyDiagnostics.RoundtripDuration.Record(sw.Elapsed.TotalMilliseconds);

            // A run that really ended drops its trailing events. One this proxy gave up on
            // (timed out, lost) keeps passing them to the frontend, which may still want them.
            if (result.Outcome is not (TurnResultOutcome.TimedOut or TurnResultOutcome.AgentLost))
                MarkTurnEnded(correlationId);
            return result;
        }
        finally
        {
            _pending.TryRemove(correlationId, out _);
        }
    }

    /// <summary>
    /// The message as sent: asking for agent events, and carrying the other sessions' replies the
    /// frontend showed since the session last sent (#841). Commit the returned position with
    /// <see cref="RelatedReplyTracker.Commit"/> once the message is published.
    /// </summary>
    private (UserMessage Message, long Position) Outgoing(UserMessage message)
    {
        var (outgoing, position) = _relatedReplies.Stamp(message, frontend.ShowsReplyIn);
        if (!ReferenceEquals(outgoing, message))
            logger.LogDebug("Attaching {Count} related replies to the message for session {SessionId}",
                outgoing.RelatedReplies!.Count, message.SessionId);
        return (outgoing with { ClientCapabilities = message.ClientCapabilities | ClientCapabilities.AgentEvents }, position);
    }

    private async Task<TurnResult> WaitForTurnAsync(
        PendingTurn turn, string correlationId, TimeSpan timeout, TimeSpan? heartbeatTimeout, TimeSpan maxDuration,
        CancellationToken ct)
    {
        var startedAt = Stopwatch.GetTimestamp();
        long? finishedAt = null;

        while (true)
        {
            // The hard cap: heartbeats show the agent is alive, not that this run will ever end.
            var capRemaining = maxDuration - Stopwatch.GetElapsedTime(startedAt);
            if (capRemaining <= TimeSpan.Zero && !turn.Reply.Task.IsCompleted)
            {
                logger.LogWarning("Turn {CorrelationId} ran past its maximum duration of {Max}", correlationId, maxDuration);
                return new TurnResult
                {
                    Outcome = TurnResultOutcome.TimedOut,
                    Error = $"The turn ran longer than {maxDuration.TotalMinutes:0.#} minutes.",
                    CorrelationId = correlationId,
                    RunStarted = turn.Started is not null,
                };
            }

            // Read the signal before the state, so a change made after these checks wakes the wait.
            var signal = turn.Signal;
            var started = turn.Started;
            var finished = turn.Finished;

            if (turn.Reply.Task.IsCompleted)
            {
                var reply = await turn.Reply.Task;
                var outcome = finished is null ? TurnResultOutcome.Success : MapRunOutcome(finished.Outcome);
                return new TurnResult
                {
                    Outcome = outcome,
                    Reply = reply,
                    Error = outcome == TurnResultOutcome.Success ? null : finished?.Error,
                    CorrelationId = correlationId,
                    RunStarted = started is not null,
                };
            }

            TimeSpan remaining;
            if (finished is not null)
            {
                // The run ended before its reply arrived. A reply normally precedes RunFinished on
                // the same queue, so wait only briefly for one.
                finishedAt ??= Stopwatch.GetTimestamp();
                remaining = options.RunFinishedGracePeriod - Stopwatch.GetElapsedTime(finishedAt.Value);
                if (remaining <= TimeSpan.Zero)
                {
                    logger.LogDebug("Run {CorrelationId} finished as {Outcome} without a final reply",
                        correlationId, finished.Outcome);
                    return new TurnResult
                    {
                        Outcome = MapRunOutcome(finished.Outcome),
                        Error = finished.Error,
                        CorrelationId = correlationId,
                        RunStarted = started is not null,
                    };
                }
            }
            else if (started is not null)
            {
                var limit = heartbeatTimeout ?? options.HeartbeatTimeout
                    ?? (started.HeartbeatIntervalSeconds > 0
                        ? TimeSpan.FromSeconds(started.HeartbeatIntervalSeconds * 3)
                        : timeout);
                remaining = limit - Stopwatch.GetElapsedTime(turn.LastActivity);
                if (remaining <= TimeSpan.Zero)
                {
                    logger.LogWarning("Lost contact with the agent for run {CorrelationId}: nothing heard for {Limit}",
                        correlationId, limit);
                    return new TurnResult
                    {
                        Outcome = TurnResultOutcome.AgentLost,
                        Error = $"Nothing heard from the agent for {limit.TotalSeconds:0} seconds.",
                        CorrelationId = correlationId,
                        RunStarted = true,
                    };
                }
            }
            else
            {
                remaining = timeout - Stopwatch.GetElapsedTime(startedAt);
                if (remaining <= TimeSpan.Zero)
                {
                    logger.LogWarning("Reply timeout for correlation {CorrelationId} after {Timeout}",
                        correlationId, timeout);
                    return new TurnResult
                    {
                        Outcome = TurnResultOutcome.TimedOut,
                        CorrelationId = correlationId,
                    };
                }
            }

            if (capRemaining < remaining)
                remaining = capRemaining;

            try
            {
                await Task.WhenAny(turn.Reply.Task, signal).WaitAsync(remaining, ct);
            }
            catch (TimeoutException)
            {
                // Loop round to re-evaluate the deadline.
            }
        }
    }

    private static TurnResultOutcome MapRunOutcome(string outcome) => outcome switch
    {
        RunOutcome.Cancelled => TurnResultOutcome.Cancelled,
        RunOutcome.Error => TurnResultOutcome.Error,
        _ => TurnResultOutcome.Success,
    };

    private void MarkTurnEnded(string correlationId)
    {
        if (_endedTurns.Count >= MaxEndedTurns)
            _endedTurns.Clear();
        _endedTurns[correlationId] = 0;
    }

    /// <summary>
    /// State of one turn awaiting its reply. Every message for the turn calls <see cref="Touch"/>,
    /// which resets the heartbeat deadline and wakes the waiter.
    /// </summary>
    private sealed class PendingTurn(IProgress<AgentReply>? progress, ITurnObserver? observer)
    {
        private TaskCompletionSource _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _lastActivity = Stopwatch.GetTimestamp();
        private volatile RunStarted? _started;
        private volatile RunFinished? _finished;

        public TaskCompletionSource<AgentReply> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IProgress<AgentReply>? Progress => progress;
        public ITurnObserver? Observer => observer;
        public Task Signal => Volatile.Read(ref _signal).Task;
        public long LastActivity => Interlocked.Read(ref _lastActivity);
        public RunStarted? Started { get => _started; set => _started = value; }
        public RunFinished? Finished { get => _finished; set => _finished = value; }

        public void Touch()
        {
            Interlocked.Exchange(ref _lastActivity, Stopwatch.GetTimestamp());
            Interlocked.Exchange(ref _signal, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
                .TrySetResult();
        }
    }

    /// <summary>
    /// Publishes thumbs-up or thumbs-down feedback for a specific agent reply.
    /// Fire-and-forget: the agent is expected to react without sending a direct reply
    /// for positive feedback, or to re-evaluate and send an unsolicited reply for negative feedback.
    /// </summary>
    public async Task SendFeedbackAsync(
        UserFeedback feedback,
        CancellationToken cancellationToken = default)
    {
        var envelope = feedback.ToEnvelope<UserFeedback>(
            source: options.ProxyId,
            destination: feedback.AgentName);

        await publisher.PublishAsync($"{UserProxyTopics.UserFeedback}.{options.AgentName}", envelope, cancellationToken);

        logger.LogDebug("Published {FeedbackType} feedback for message {MessageId} to {Agent}",
            feedback.IsPositive ? "positive" : "negative",
            feedback.MessageId,
            feedback.AgentName ?? "(broadcast)");
    }

    /// <summary>
    /// Publishes the user's answer to a handed-back MCP question shown as a form.
    /// Fire-and-forget: the agent replies unsolicited once the resumed call finishes, and a
    /// refusal comes back as an <see cref="McpQuestionStatus"/>.
    /// </summary>
    public async Task SendMcpAnswerAsync(
        McpQuestionAnswer answer,
        CancellationToken cancellationToken = default)
    {
        var envelope = answer.ToEnvelope<McpQuestionAnswer>(source: options.ProxyId);
        await publisher.PublishAsync($"{UserProxyTopics.McpAnswer}.{options.AgentName}", envelope, cancellationToken);

        logger.LogInformation("Published form {Action} for MCP question {QuestionId} in session {SessionId}",
            answer.Decline ? "decline" : "answer", answer.QuestionId, answer.SessionId);
    }

    /// <summary>
    /// Sends a user message without waiting for a reply.
    /// </summary>
    public async Task SendFireAndForgetAsync(
        UserMessage message,
        CancellationToken cancellationToken = default)
    {
        var correlationId = Guid.NewGuid().ToString("N");

        var (outgoing, position) = Outgoing(message);
        var envelope = outgoing.ToEnvelope<UserMessage>(
            source: options.ProxyId,
            correlationId: correlationId,
            replyTo: UserResponsePointToPointTopic,
            destination: message.TargetAgent);

        await publisher.PublishAsync($"{UserProxyTopics.UserMessage}.{options.AgentName}", envelope, cancellationToken);
        _relatedReplies.Commit(message.SessionId, position);
        UserProxyDiagnostics.MessagesSent.Add(1);

        logger.LogDebug("Published fire-and-forget user message {CorrelationId}", correlationId);
    }

    /// <summary>
    /// Publishes a cancel request to stop all in-flight work for the given session.
    /// </summary>
    public async Task CancelSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var request = new CancelSessionRequest { SessionId = sessionId };
        var envelope = request.ToEnvelope<CancelSessionRequest>(source: options.ProxyId);
        await publisher.PublishAsync($"{UserProxyTopics.CancelSession}.{options.AgentName}", envelope, cancellationToken);
        logger.LogInformation("Published cancel request for session {SessionId}", sessionId);
    }

    /// <summary>
    /// Publishes a clear context request to reset conversation memory for the given session.
    /// Long-term memory and conversation logs are preserved.
    /// </summary>
    public async Task ClearContextAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var request = new ClearContextRequest { SessionId = sessionId };
        var envelope = request.ToEnvelope<ClearContextRequest>(source: options.ProxyId);
        await publisher.PublishAsync($"{UserProxyTopics.ClearContext}.{options.AgentName}", envelope, cancellationToken);
        // Replies shown before the clear belong to the conversation it ended (#841).
        _relatedReplies.SkipAll(sessionId);
        logger.LogInformation("Published clear context request for session {SessionId}", sessionId);
    }

    internal Task<MessageResult> HandleResponseAsync(MessageEnvelope envelope, CancellationToken ct)
    {
        // Handle agent name change notifications
        if (envelope.MessageType == typeof(AgentNameChanged).FullName)
        {
            try
            {
                var nameChanged = envelope.GetPayload<AgentNameChanged>();
                if (nameChanged is not null && !string.IsNullOrEmpty(nameChanged.AgentName))
                {
                    logger.LogDebug("Agent name changed to {Name}", nameChanged.AgentName);
                    _ = frontend.OnAgentNameChangedAsync(nameChanged.AgentName, ct);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to handle AgentNameChanged notification");
            }
            return Task.FromResult(MessageResult.Ack);
        }

        // A handed-back MCP question shown as a form changed state.
        if (envelope.MessageType == typeof(McpQuestionStatus).FullName)
        {
            try
            {
                var status = envelope.GetPayload<McpQuestionStatus>();
                if (status is not null)
                {
                    logger.LogDebug("MCP question {QuestionId} is {State}", status.QuestionId, status.State);
                    _ = frontend.OnMcpQuestionStatusAsync(status, ct);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to handle McpQuestionStatus notification");
            }
            return Task.FromResult(MessageResult.Ack);
        }

        // A step an MCP server sent the user a link for is done (#872).
        if (envelope.MessageType == typeof(McpUrlPromptStatus).FullName)
        {
            try
            {
                var status = envelope.GetPayload<McpUrlPromptStatus>();
                if (status is not null)
                {
                    logger.LogDebug("MCP link {ElicitationId} is {State}", status.ElicitationId, status.State);
                    _ = frontend.OnMcpUrlPromptStatusAsync(status, ct);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to handle McpUrlPromptStatus notification");
            }
            return Task.FromResult(MessageResult.Ack);
        }

        // Replies to this proxy's introspection requests.
        if (envelope.MessageType == typeof(AgentIntrospectionResponse).FullName)
        {
            if (envelope.CorrelationId is not null && _pendingIntrospection.TryRemove(envelope.CorrelationId, out var pending))
            {
                try
                {
                    if (envelope.GetPayload<AgentIntrospectionResponse>() is { } introspection)
                        pending.TrySetResult(introspection);
                    else
                        pending.TrySetException(new InvalidOperationException("The agent sent an empty introspection response."));
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to deserialize AgentIntrospectionResponse");
                    pending.TrySetException(ex);
                }
            }
            return Task.FromResult(MessageResult.Ack);
        }

        // Replies to this proxy's MCP sign-in requests.
        if (envelope.MessageType == typeof(McpSignInStartResponse).FullName
            || envelope.MessageType == typeof(McpSignInListResponse).FullName
            || envelope.MessageType == typeof(PendingActionListResponse).FullName)
        {
            if (envelope.CorrelationId is not null && _pendingSignInReplies.TryRemove(envelope.CorrelationId, out var signInReply))
                signInReply.TrySetResult(envelope);
            return Task.FromResult(MessageResult.Ack);
        }

        // A tool call is waiting for the user's approval, or a waiting one changed state (#871).
        if (envelope.MessageType == typeof(PendingActionNotice).FullName)
        {
            try
            {
                if (envelope.GetPayload<PendingActionNotice>() is { } notice)
                {
                    logger.LogDebug("Pending action {ActionId} is {State}", notice.ActionId, notice.State);
                    _ = frontend.OnPendingActionAsync(notice, ct);
                    PendingActionNoticed?.Invoke(notice);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to handle PendingActionNotice");
            }
            return Task.FromResult(MessageResult.Ack);
        }

        // An MCP server's sign-in changed: it needs one, or one finished.
        if (envelope.MessageType == typeof(McpSignInStatus).FullName)
        {
            try
            {
                var status = envelope.GetPayload<McpSignInStatus>();
                if (status is not null)
                {
                    logger.LogDebug("MCP server {Server} sign-in is {State}", status.ServerName, status.State);
                    if (status.SignInId is { } signInId && McpSignInState.IsTerminal(status.State))
                    {
                        // Stored before looking for a waiter, so a waiter registering meanwhile
                        // finds it either here or in the store. Kept only for a late waiter;
                        // every proxy hears every sign-in's outcome, so the store is bounded.
                        if (_settledSignIns.Count >= 64)
                            _settledSignIns.Clear();
                        _settledSignIns[signInId] = status;
                        if (_signInWaiters.TryRemove(signInId, out var waiter) && waiter.TrySetResult(status))
                            _settledSignIns.TryRemove(signInId, out _);
                    }
                    _ = frontend.OnMcpSignInStatusAsync(status, ct);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to handle McpSignInStatus notification");
            }
            return Task.FromResult(MessageResult.Ack);
        }

        // Correlated run events and plans (#795), sent because this proxy set
        // ClientCapabilities.AgentEvents on the message.
        if (TryHandleTurnEvent(envelope, ct))
            return Task.FromResult(MessageResult.Ack);

        // A message type from a newer agent that this proxy doesn't know: ignore it rather than
        // mistake it for a reply. Anything else that isn't an AgentReply is still dead-lettered.
        if (IsUnknownUserProxyType(envelope.MessageType))
        {
            logger.LogDebug("Ignoring unknown message type {MessageType}", envelope.MessageType);
            return Task.FromResult(MessageResult.Ack);
        }

        AgentReply? reply;
        try
        {
            reply = envelope.GetPayload<AgentReply>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to deserialize AgentReply");
            return Task.FromResult(MessageResult.DeadLetter);
        }

        if (reply is null || string.IsNullOrEmpty(reply.Content))
        {
            logger.LogWarning("Received invalid AgentReply (null or empty content)");
            return Task.FromResult(MessageResult.DeadLetter);
        }

        UserProxyDiagnostics.RepliesReceived.Add(1);

        if (envelope.CorrelationId is not null &&
            _pending.TryGetValue(envelope.CorrelationId, out var entry))
        {
            entry.Touch();
            if (reply.IsFinal)
            {
                // Final reply: resolve the pending request
                _pending.TryRemove(envelope.CorrelationId, out _);
                MarkTurnEnded(envelope.CorrelationId);
                entry.Reply.TrySetResult(reply);
                entry.Touch();
                logger.LogDebug("Final reply correlated for {CorrelationId} from {Agent}",
                    envelope.CorrelationId, reply.AgentName);
            }
            else
            {
                // Intermediate reply (IsFinal=false): report progress without resolving
                entry.Progress?.Report(reply);
                logger.LogDebug("Intermediate reply for {CorrelationId} from {Agent}; progress reported",
                    envelope.CorrelationId, reply.AgentName);
            }
        }
        else if (reply.IsFinal)
        {
            // Unsolicited final reply — display as a chat bubble
            logger.LogDebug("Unsolicited reply from {Agent}, displaying via frontend", reply.AgentName);
            _relatedReplies.Record(reply);
            _ = frontend.DisplayReplyAsync(reply, ct);
        }
        else
        {
            // Unsolicited non-final reply (subagent progress, A2A status) — render as
            // ephemeral status so progress doesn't stack as separate chat bubbles.
            logger.LogDebug("Unsolicited progress from {Agent}, displaying as status", reply.AgentName);
            _ = frontend.DisplayStatusAsync(reply, ct);
        }

        return Task.FromResult(MessageResult.Ack);
    }

    // ── Structured agent events (#795) ─────────────────────────────────────────

    /// <summary>
    /// Handles a run event or plan arriving on a reply topic. One for a pending turn goes
    /// to that turn; one for a turn that already ended is dropped; anything else (a turn this
    /// proxy gave up on, or sent fire-and-forget) goes to the frontend.
    /// </summary>
    /// <returns>True when the envelope was one of these events.</returns>
    private bool TryHandleTurnEvent(MessageEnvelope envelope, CancellationToken ct)
    {
        var type = envelope.MessageType;

        if (type == typeof(RunStarted).FullName)
        {
            DispatchTurnEvent<RunStarted>(envelope,
                (turn, e) => { turn.Started = e; turn.Observer?.OnRunStarted(e); },
                e => frontend.OnRunStartedAsync(e, ct));
            return true;
        }

        if (type == typeof(RunHeartbeat).FullName)
        {
            DispatchTurnEvent<RunHeartbeat>(envelope,
                (turn, e) => turn.Observer?.OnRunHeartbeat(e),
                e => frontend.OnRunHeartbeatAsync(e, ct));
            return true;
        }

        if (type == typeof(RunFinished).FullName)
        {
            DispatchTurnEvent<RunFinished>(envelope,
                (turn, e) => { turn.Finished = e; turn.Observer?.OnRunFinished(e); },
                e => frontend.OnRunFinishedAsync(e, ct));
            return true;
        }

        // #921: plan events arrive under their new type names or, from an agent of the release
        // that renamed them, under the old TaskList* names (PlanEventTypes).
        if (PlanEventTypes.IsSnapshot(type))
        {
            DispatchTurnEvent<PlanSnapshot>(envelope,
                (turn, e) => turn.Observer?.OnPlanSnapshot(e),
                e => frontend.OnPlanSnapshotAsync(e, ct));
            return true;
        }

        if (PlanEventTypes.IsDelta(type))
        {
            DispatchTurnEvent<PlanDelta>(envelope,
                (turn, e) => turn.Observer?.OnPlanDelta(e),
                e => frontend.OnPlanDeltaAsync(e, ct));
            return true;
        }

        return false;
    }

    private void DispatchTurnEvent<T>(MessageEnvelope envelope, Action<PendingTurn, T> toTurn, Func<T, Task> toFrontend)
        where T : class
    {
        T? evt;
        try
        {
            evt = envelope.GetPayload<T>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to deserialize {Type}", typeof(T).Name);
            return;
        }

        if (evt is null)
            return;

        var correlationId = envelope.CorrelationId;
        if (correlationId is not null && _pending.TryGetValue(correlationId, out var turn))
        {
            try
            {
                toTurn(turn, evt);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Turn observer failed on {Type} for {CorrelationId}", typeof(T).Name, correlationId);
            }
            turn.Touch();
            return;
        }

        if (correlationId is not null && _endedTurns.ContainsKey(correlationId))
        {
            logger.LogDebug("Dropping {Type} for ended turn {CorrelationId}", typeof(T).Name, correlationId);
            return;
        }

        _ = SafeFrontendCallAsync(() => toFrontend(evt), typeof(T).Name);
    }

    private async Task SafeFrontendCallAsync(Func<Task> call, string what)
    {
        try
        {
            await call();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Frontend failed to handle {What}", what);
        }
    }

    /// <summary>
    /// True for a <c>RockBot.UserProxy.*</c> message type that isn't an <see cref="AgentReply"/>:
    /// a contract added by a newer agent. Older proxies dead-lettered those, or worse, read them as
    /// replies; this one acknowledges and ignores them.
    /// </summary>
    internal static bool IsUnknownUserProxyType(string? messageType) =>
        messageType is not null
        && messageType != typeof(AgentReply).FullName
        && messageType.StartsWith(typeof(AgentReply).Namespace + ".", StringComparison.Ordinal);

    /// <summary>
    /// Handles the broadcast <c>user.event.{agent}</c> topic: subagent and worker lifecycle,
    /// active-work snapshots and subagent plans. Unknown types are acknowledged and ignored.
    /// </summary>
    internal Task<MessageResult> HandleEventAsync(MessageEnvelope envelope, CancellationToken ct)
    {
        var type = envelope.MessageType;
        try
        {
            if (type == typeof(SubagentStarted).FullName && envelope.GetPayload<SubagentStarted>() is { } started)
                _ = SafeFrontendCallAsync(() => frontend.OnSubagentStartedAsync(started, ct), nameof(SubagentStarted));
            else if (type == typeof(SubagentFinished).FullName && envelope.GetPayload<SubagentFinished>() is { } finished)
                _ = SafeFrontendCallAsync(() => frontend.OnSubagentFinishedAsync(finished, ct), nameof(SubagentFinished));
            else if (type == typeof(WispStarted).FullName && envelope.GetPayload<WispStarted>() is { } wispStarted)
                _ = SafeFrontendCallAsync(() => frontend.OnWispStartedAsync(wispStarted, ct), nameof(WispStarted));
            else if (type == typeof(WispFinished).FullName && envelope.GetPayload<WispFinished>() is { } wispFinished)
                _ = SafeFrontendCallAsync(() => frontend.OnWispFinishedAsync(wispFinished, ct), nameof(WispFinished));
            else if (type == typeof(ActiveStatusResponse).FullName && envelope.GetPayload<ActiveStatusResponse>() is { } snapshot)
                _ = SafeFrontendCallAsync(() => frontend.OnActiveWorkSnapshotAsync(snapshot, ct), nameof(ActiveStatusResponse));
            else if (PlanEventTypes.IsSnapshot(type) && envelope.GetPayload<PlanSnapshot>() is { } list)
                _ = SafeFrontendCallAsync(() => frontend.OnPlanSnapshotAsync(list, ct), nameof(PlanSnapshot));
            else if (PlanEventTypes.IsDelta(type) && envelope.GetPayload<PlanDelta>() is { } delta)
                _ = SafeFrontendCallAsync(() => frontend.OnPlanDeltaAsync(delta, ct), nameof(PlanDelta));
            else
                logger.LogDebug("Ignoring event of type {MessageType}", type);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to handle event {MessageType}", type);
        }

        return Task.FromResult(MessageResult.Ack);
    }

    // ── Notifications (#896) ───────────────────────────────────────────────────

    /// <summary>
    /// Handles the broadcast <c>user.notification.{agent}</c> topic: every notification goes to the
    /// frontend, which delivers the ones that target it.
    /// </summary>
    internal Task<MessageResult> HandleNotificationAsync(MessageEnvelope envelope, CancellationToken ct)
    {
        try
        {
            if (envelope.MessageType == typeof(UserNotification).FullName
                && envelope.GetPayload<UserNotification>() is { } notification)
                _ = SafeFrontendCallAsync(() => frontend.OnNotificationAsync(notification, ct), nameof(UserNotification));
            else
                logger.LogDebug("Ignoring notification of type {MessageType}", envelope.MessageType);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to handle notification {MessageType}", envelope.MessageType);
        }

        return Task.FromResult(MessageResult.Ack);
    }

    /// <summary>
    /// Tells the agent whether a notification that targeted this frontend's channel was delivered
    /// (#896). Without a receipt, the agent lands the notification in a session once it times out.
    /// </summary>
    public async Task SendNotificationReceiptAsync(UserNotificationReceipt receipt, CancellationToken cancellationToken = default)
    {
        var envelope = receipt.ToEnvelope<UserNotificationReceipt>(source: options.ProxyId);
        await publisher.PublishAsync($"{UserProxyTopics.NotificationReceipt}.{options.AgentName}", envelope, cancellationToken);
    }

    // ── MCP sign-in (#738) ─────────────────────────────────────────────────────

    /// <summary>
    /// Asks the agent to start signing the user in to an OAuth-protected MCP server. The response
    /// carries the authorization URL to open in the user's browser, which the authorization server
    /// sends back to <paramref name="redirectUri"/>; relay what arrives there with
    /// <see cref="SendMcpSignInCallbackAsync"/>, and await the outcome with
    /// <see cref="WaitForMcpSignInAsync"/>. Returns null if the agent doesn't answer in time.
    /// </summary>
    public Task<McpSignInStartResponse?> StartMcpSignInAsync(
        string serverName,
        string redirectUri,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        RequestSignInAsync<McpSignInStartRequest, McpSignInStartResponse>(
            new McpSignInStartRequest { ServerName = serverName, RedirectUri = redirectUri }, timeout, cancellationToken);

    /// <summary>
    /// Relays an authorization server's redirect (its <c>code</c>, <c>state</c> and <c>iss</c>, or
    /// its <c>error</c>) to the agent. Fire-and-forget: the outcome is an <see cref="McpSignInStatus"/>.
    /// </summary>
    public async Task SendMcpSignInCallbackAsync(
        McpSignInCallback callback,
        CancellationToken cancellationToken = default)
    {
        var envelope = callback.ToEnvelope<McpSignInCallback>(source: options.ProxyId);
        await publisher.PublishAsync($"{UserProxyTopics.McpSignIn}.{options.AgentName}", envelope, cancellationToken);
        logger.LogInformation("Relayed an MCP sign-in {Kind} to the agent",
            string.IsNullOrEmpty(callback.Error) ? "authorization code" : "refusal");
    }

    /// <summary>
    /// Asks the agent which MCP servers use OAuth sign-in and where each stands. Returns null if
    /// the agent doesn't answer in time.
    /// </summary>
    public Task<McpSignInListResponse?> ListMcpSignInsAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        RequestSignInAsync<McpSignInListRequest, McpSignInListResponse>(new McpSignInListRequest(), timeout, cancellationToken);

    /// <summary>
    /// Waits for the sign-in <paramref name="signInId"/> to complete, fail, expire or be replaced.
    /// Returns null if it hasn't settled within <paramref name="timeout"/>.
    /// </summary>
    public async Task<McpSignInStatus?> WaitForMcpSignInAsync(
        string signInId,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var tcs = _signInWaiters.GetOrAdd(signInId,
            _ => new TaskCompletionSource<McpSignInStatus>(TaskCreationOptions.RunContinuationsAsynchronously));

        // It may have settled before anyone waited.
        if (_settledSignIns.TryRemove(signInId, out var settled))
        {
            _signInWaiters.TryRemove(signInId, out _);
            return settled;
        }

        try
        {
            return await tcs.Task.WaitAsync(timeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally
        {
            _signInWaiters.TryRemove(signInId, out _);
        }
    }

    /// <summary>
    /// Publishes the user's approval or rejection of a pending action (#871). Fire-and-forget: the
    /// outcome arrives as a <see cref="PendingActionNotice"/>, and an approved call's result as an
    /// unsolicited reply with <see cref="AgentReply.FollowsActionId"/>.
    /// </summary>
    public async Task SendActionDecisionAsync(PendingActionDecision decision, CancellationToken cancellationToken = default)
    {
        var envelope = decision.ToEnvelope<PendingActionDecision>(source: options.ProxyId);
        await publisher.PublishAsync($"{UserProxyTopics.ActionDecision}.{options.AgentName}", envelope, cancellationToken);
        logger.LogInformation("Published {Decision} of pending action {ActionId} from session {SessionId}",
            !decision.Approve ? "rejection" : decision.ArgumentsJson is null ? "approval" : "approval with edits",
            decision.ActionId, decision.SessionId);
    }

    /// <summary>
    /// Raised for every <see cref="PendingActionNotice"/> the agent sends, after the frontend has
    /// been handed it. Lets a one-shot command (<c>rockbot approvals approve --edit</c>) wait for
    /// the outcome of its own decision (#879).
    /// </summary>
    public event Action<PendingActionNotice>? PendingActionNoticed;

    /// <summary>
    /// Asks the agent for its pending actions (#871), newest first. Null when the agent doesn't
    /// answer in time (or is an older build without approvals).
    /// </summary>
    public Task<PendingActionListResponse?> ListPendingActionsAsync(
        bool includeSettled = false, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        RequestSignInAsync<PendingActionListRequest, PendingActionListResponse>(
            new PendingActionListRequest { IncludeSettled = includeSettled }, timeout, cancellationToken,
            UserProxyTopics.ActionDecision);

    private async Task<TResponse?> RequestSignInAsync<TRequest, TResponse>(
        TRequest request, TimeSpan? timeout, CancellationToken cancellationToken,
        string topic = UserProxyTopics.McpSignIn) where TResponse : class
    {
        var effectiveTimeout = timeout ?? options.DefaultReplyTimeout;
        var correlationId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<MessageEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingSignInReplies[correlationId] = tcs;

        try
        {
            var envelope = request.ToEnvelope<TRequest>(
                source: options.ProxyId,
                correlationId: correlationId,
                replyTo: UserResponsePointToPointTopic);
            await publisher.PublishAsync($"{topic}.{options.AgentName}", envelope, cancellationToken);

            try
            {
                var reply = await tcs.Task.WaitAsync(effectiveTimeout, cancellationToken);
                return reply.GetPayload<TResponse>();
            }
            catch (TimeoutException)
            {
                logger.LogWarning("MCP sign-in request {Type} timed out after {Timeout}", typeof(TRequest).Name, effectiveTimeout);
                return null;
            }
        }
        finally
        {
            _pendingSignInReplies.TryRemove(correlationId, out _);
        }
    }

    /// <summary>
    /// Requests the full conversation history for the given session from the agent.
    /// Returns null if the request times out or the agent is unavailable. With
    /// <paramref name="includeBroadcast"/>, the broadcast sessions' output (schedules, system
    /// jobs, inbound A2A) is merged in, as a client that shows it live needs on reload.
    /// </summary>
    public async Task<ConversationHistoryResponse?> GetHistoryAsync(
        string sessionId,
        TimeSpan? timeout = null,
        bool includeBroadcast = false,
        CancellationToken cancellationToken = default)
    {
        var effectiveTimeout = timeout ?? options.DefaultReplyTimeout;
        var correlationId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<ConversationHistoryResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        _pendingHistory[correlationId] = tcs;

        try
        {
            await EnsureHistorySubscribedAsync(cancellationToken);

            var request = new ConversationHistoryRequest { SessionId = sessionId, IncludeBroadcast = includeBroadcast };
            var envelope = request.ToEnvelope<ConversationHistoryRequest>(
                source: options.ProxyId,
                correlationId: correlationId,
                replyTo: HistoryResponseTopic);

            await publisher.PublishAsync($"{UserProxyTopics.ConversationHistoryRequest}.{options.AgentName}", envelope, cancellationToken);

            logger.LogDebug("Published ConversationHistoryRequest {CorrelationId} for session {SessionId}",
                correlationId, sessionId);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(effectiveTimeout);

            try
            {
                return await tcs.Task.WaitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("History request timeout for correlation {CorrelationId} after {Timeout}",
                    correlationId, effectiveTimeout);
                return null;
            }
        }
        finally
        {
            _pendingHistory.TryRemove(correlationId, out _);
        }
    }

    private string HistoryResponseTopic => $"{UserProxyTopics.ConversationHistoryResponse}.{options.ProxyId}";

    private async Task EnsureHistorySubscribedAsync(CancellationToken ct)
    {
        if (_historyInitialized) return;

        await _historyInitLock.WaitAsync(ct);
        try
        {
            if (_historyInitialized) return;

            _historySubscription = await subscriber.SubscribeAsync(
                HistoryResponseTopic,
                $"user-proxy.{options.ProxyId}.history",
                HandleHistoryResponseAsync,
                QueueOptions,
                ct);

            _historyInitialized = true;
        }
        finally
        {
            _historyInitLock.Release();
        }
    }

    /// <summary>
    /// Requests agent identity metadata (name, version) from the agent.
    /// Returns null if the request times out or the agent is unavailable.
    /// </summary>
    public async Task<AgentInfoResponse?> GetAgentInfoAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveTimeout = timeout ?? options.DefaultReplyTimeout;
        var correlationId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<AgentInfoResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        _pendingAgentInfo[correlationId] = tcs;

        try
        {
            await EnsureAgentInfoSubscribedAsync(cancellationToken);

            var request = new AgentInfoRequest();
            var envelope = request.ToEnvelope<AgentInfoRequest>(
                source: options.ProxyId,
                correlationId: correlationId,
                replyTo: AgentInfoResponseTopic);

            await publisher.PublishAsync($"{UserProxyTopics.AgentInfoRequest}.{options.AgentName}", envelope, cancellationToken);

            logger.LogDebug("Published AgentInfoRequest {CorrelationId}", correlationId);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(effectiveTimeout);

            try
            {
                return await tcs.Task.WaitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Agent info request timeout for correlation {CorrelationId} after {Timeout}",
                    correlationId, effectiveTimeout);
                return null;
            }
        }
        finally
        {
            _pendingAgentInfo.TryRemove(correlationId, out _);
        }
    }

    private string AgentInfoResponseTopic => $"{UserProxyTopics.AgentInfoResponse}.{options.ProxyId}";

    private async Task EnsureAgentInfoSubscribedAsync(CancellationToken ct)
    {
        if (_agentInfoInitialized) return;

        await _agentInfoInitLock.WaitAsync(ct);
        try
        {
            if (_agentInfoInitialized) return;

            _agentInfoSubscription = await subscriber.SubscribeAsync(
                AgentInfoResponseTopic,
                $"user-proxy.{options.ProxyId}.agent-info",
                HandleAgentInfoResponseAsync,
                QueueOptions,
                ct);

            _agentInfoInitialized = true;
        }
        finally
        {
            _agentInfoInitLock.Release();
        }
    }

    internal Task<MessageResult> HandleAgentInfoResponseAsync(MessageEnvelope envelope, CancellationToken ct)
    {
        if (envelope.CorrelationId is null ||
            !_pendingAgentInfo.TryGetValue(envelope.CorrelationId, out var tcs))
        {
            logger.LogWarning("Received agent info response with unknown correlation ID: {CorrelationId}",
                envelope.CorrelationId);
            return Task.FromResult(MessageResult.Ack);
        }

        AgentInfoResponse? response;
        try
        {
            response = envelope.GetPayload<AgentInfoResponse>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to deserialize AgentInfoResponse");
            tcs.TrySetException(ex);
            return Task.FromResult(MessageResult.DeadLetter);
        }

        if (response is null)
        {
            logger.LogWarning("Received null AgentInfoResponse");
            return Task.FromResult(MessageResult.DeadLetter);
        }

        _pendingAgentInfo.TryRemove(envelope.CorrelationId, out _);
        tcs.TrySetResult(response);

        logger.LogDebug("Agent info response correlated for {CorrelationId}: {Name} v{Version}",
            envelope.CorrelationId, response.AgentName, response.AgentVersion);

        return Task.FromResult(MessageResult.Ack);
    }

    // ── Introspection ──────────────────────────────────────────────────────────

    /// <summary>
    /// Asks the agent to describe its configuration (<see cref="IntrospectionSections"/>): the
    /// agent answers from its own state, without invoking the LLM (#834). Null or empty
    /// <paramref name="sections"/> asks for all of them. Returns null when the agent doesn't answer
    /// in time, which is also what an agent older than this request does. <paramref name="threadId"/>
    /// (a raw session id) adds that thread's own totals to the usage section.
    /// </summary>
    public async Task<AgentIntrospectionResponse?> GetIntrospectionAsync(
        IReadOnlyList<string>? sections = null,
        TimeSpan? timeout = null,
        string? threadId = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveTimeout = timeout ?? options.DefaultReplyTimeout;
        var correlationId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<AgentIntrospectionResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingIntrospection[correlationId] = tcs;

        try
        {
            var request = new AgentIntrospectionRequest
            {
                Sections = sections is { Count: > 0 } ? sections : null,
                ThreadId = string.IsNullOrEmpty(threadId) ? null : threadId,
            };
            var envelope = request.ToEnvelope<AgentIntrospectionRequest>(
                source: options.ProxyId,
                correlationId: correlationId,
                replyTo: UserResponsePointToPointTopic);

            await publisher.PublishAsync($"{UserProxyTopics.AgentIntrospectionRequest}.{options.AgentName}", envelope, cancellationToken);
            logger.LogDebug("Published AgentIntrospectionRequest {CorrelationId}", correlationId);

            try
            {
                return await tcs.Task.WaitAsync(effectiveTimeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                logger.LogWarning("Agent introspection request {CorrelationId} timed out after {Timeout}",
                    correlationId, effectiveTimeout);
                return null;
            }
        }
        finally
        {
            _pendingIntrospection.TryRemove(correlationId, out _);
        }
    }

    // ── Active status ──────────────────────────────────────────────────────────

    /// <summary>
    /// Requests a snapshot of currently active background work (subagents, processing state)
    /// from the agent. Returns null if the request times out or the agent is unavailable.
    /// </summary>
    public Task<ActiveStatusResponse?> GetActiveStatusAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        GetActiveStatusAsync(sessionId: null, timeout, cancellationToken);

    /// <summary>
    /// Requests a snapshot of currently active background work, with
    /// <see cref="ActiveStatusResponse.IsProcessing"/> reporting on <paramref name="sessionId"/>.
    /// Returns null if the request times out or the agent is unavailable.
    /// </summary>
    public async Task<ActiveStatusResponse?> GetActiveStatusAsync(
        string? sessionId,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveTimeout = timeout ?? options.DefaultReplyTimeout;
        var correlationId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<ActiveStatusResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        _pendingActiveStatus[correlationId] = tcs;

        try
        {
            await EnsureActiveStatusSubscribedAsync(cancellationToken);

            var request = new ActiveStatusRequest { SessionId = sessionId };
            var envelope = request.ToEnvelope<ActiveStatusRequest>(
                source: options.ProxyId,
                correlationId: correlationId,
                replyTo: ActiveStatusResponseTopic);

            await publisher.PublishAsync($"{UserProxyTopics.ActiveStatusRequest}.{options.AgentName}", envelope, cancellationToken);

            logger.LogDebug("Published ActiveStatusRequest {CorrelationId}", correlationId);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(effectiveTimeout);

            try
            {
                return await tcs.Task.WaitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Active status request timeout for correlation {CorrelationId} after {Timeout}",
                    correlationId, effectiveTimeout);
                return null;
            }
        }
        finally
        {
            _pendingActiveStatus.TryRemove(correlationId, out _);
        }
    }

    private string ActiveStatusResponseTopic => $"{UserProxyTopics.ActiveStatusResponse}.{options.ProxyId}";

    private async Task EnsureActiveStatusSubscribedAsync(CancellationToken ct)
    {
        if (_activeStatusInitialized) return;

        await _activeStatusInitLock.WaitAsync(ct);
        try
        {
            if (_activeStatusInitialized) return;

            _activeStatusSubscription = await subscriber.SubscribeAsync(
                ActiveStatusResponseTopic,
                $"user-proxy.{options.ProxyId}.active-status",
                HandleActiveStatusResponseAsync,
                QueueOptions,
                ct);

            _activeStatusInitialized = true;
        }
        finally
        {
            _activeStatusInitLock.Release();
        }
    }

    internal Task<MessageResult> HandleActiveStatusResponseAsync(MessageEnvelope envelope, CancellationToken ct)
    {
        if (envelope.CorrelationId is null ||
            !_pendingActiveStatus.TryGetValue(envelope.CorrelationId, out var tcs))
        {
            logger.LogWarning("Received active status response with unknown correlation ID: {CorrelationId}",
                envelope.CorrelationId);
            return Task.FromResult(MessageResult.Ack);
        }

        ActiveStatusResponse? response;
        try
        {
            response = envelope.GetPayload<ActiveStatusResponse>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to deserialize ActiveStatusResponse");
            tcs.TrySetException(ex);
            return Task.FromResult(MessageResult.DeadLetter);
        }

        if (response is null)
        {
            logger.LogWarning("Received null ActiveStatusResponse");
            return Task.FromResult(MessageResult.DeadLetter);
        }

        _pendingActiveStatus.TryRemove(envelope.CorrelationId, out _);
        tcs.TrySetResult(response);

        logger.LogDebug("Active status response correlated for {CorrelationId}: {SubagentCount} subagents, isProcessing={IsProcessing}",
            envelope.CorrelationId, response.Subagents.Count, response.IsProcessing);

        return Task.FromResult(MessageResult.Ack);
    }

    // ── Saved responses ───────────────────────────────────────────────────────

    /// <summary>
    /// Saves an agent response on the agent server. Returns the ack with the assigned ID.
    /// </summary>
    public async Task<SaveResponseAck?> SaveResponseAsync(
        SaveResponseRequest request,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveTimeout = timeout ?? options.DefaultReplyTimeout;
        var correlationId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<SaveResponseAck>(TaskCreationOptions.RunContinuationsAsynchronously);

        _pendingSaveResponse[correlationId] = tcs;

        try
        {
            await EnsureSaveResponseSubscribedAsync(cancellationToken);

            var envelope = request.ToEnvelope<SaveResponseRequest>(
                source: options.ProxyId,
                correlationId: correlationId,
                replyTo: SaveResponseAckTopic);

            await publisher.PublishAsync($"{UserProxyTopics.SaveResponseRequest}.{options.AgentName}", envelope, cancellationToken);

            logger.LogDebug("Published SaveResponseRequest {CorrelationId}", correlationId);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(effectiveTimeout);

            try
            {
                return await tcs.Task.WaitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Save response request timeout for correlation {CorrelationId} after {Timeout}",
                    correlationId, effectiveTimeout);
                return null;
            }
        }
        finally
        {
            _pendingSaveResponse.TryRemove(correlationId, out _);
        }
    }

    /// <summary>
    /// Lists all saved responses from the agent server.
    /// </summary>
    public async Task<ListSavedResponsesResponse?> ListSavedResponsesAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveTimeout = timeout ?? options.DefaultReplyTimeout;
        var correlationId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<ListSavedResponsesResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        _pendingListSaved[correlationId] = tcs;

        try
        {
            await EnsureListSavedSubscribedAsync(cancellationToken);

            var request = new ListSavedResponsesRequest();
            var envelope = request.ToEnvelope<ListSavedResponsesRequest>(
                source: options.ProxyId,
                correlationId: correlationId,
                replyTo: ListSavedResponsesTopic);

            await publisher.PublishAsync($"{UserProxyTopics.ListSavedResponsesRequest}.{options.AgentName}", envelope, cancellationToken);

            logger.LogDebug("Published ListSavedResponsesRequest {CorrelationId}", correlationId);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(effectiveTimeout);

            try
            {
                return await tcs.Task.WaitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("List saved responses request timeout for correlation {CorrelationId} after {Timeout}",
                    correlationId, effectiveTimeout);
                return null;
            }
        }
        finally
        {
            _pendingListSaved.TryRemove(correlationId, out _);
        }
    }

    /// <summary>
    /// Retrieves a single saved response by ID from the agent server.
    /// </summary>
    public async Task<GetSavedResponseResponse?> GetSavedResponseAsync(
        string id,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveTimeout = timeout ?? options.DefaultReplyTimeout;
        var correlationId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<GetSavedResponseResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        _pendingGetSaved[correlationId] = tcs;

        try
        {
            await EnsureGetSavedSubscribedAsync(cancellationToken);

            var request = new GetSavedResponseRequest { Id = id };
            var envelope = request.ToEnvelope<GetSavedResponseRequest>(
                source: options.ProxyId,
                correlationId: correlationId,
                replyTo: GetSavedResponseTopic);

            await publisher.PublishAsync($"{UserProxyTopics.GetSavedResponseRequest}.{options.AgentName}", envelope, cancellationToken);

            logger.LogDebug("Published GetSavedResponseRequest {CorrelationId} for {Id}", correlationId, id);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(effectiveTimeout);

            try
            {
                return await tcs.Task.WaitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Get saved response request timeout for correlation {CorrelationId} after {Timeout}",
                    correlationId, effectiveTimeout);
                return null;
            }
        }
        finally
        {
            _pendingGetSaved.TryRemove(correlationId, out _);
        }
    }

    /// <summary>
    /// Deletes a saved response by ID from the agent server.
    /// </summary>
    public async Task<DeleteSavedResponseAck?> DeleteSavedResponseAsync(
        string id,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveTimeout = timeout ?? options.DefaultReplyTimeout;
        var correlationId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<DeleteSavedResponseAck>(TaskCreationOptions.RunContinuationsAsynchronously);

        _pendingDeleteSaved[correlationId] = tcs;

        try
        {
            await EnsureDeleteSavedSubscribedAsync(cancellationToken);

            var request = new DeleteSavedResponseRequest { Id = id };
            var envelope = request.ToEnvelope<DeleteSavedResponseRequest>(
                source: options.ProxyId,
                correlationId: correlationId,
                replyTo: DeleteSavedAckTopic);

            await publisher.PublishAsync($"{UserProxyTopics.DeleteSavedResponseRequest}.{options.AgentName}", envelope, cancellationToken);

            logger.LogDebug("Published DeleteSavedResponseRequest {CorrelationId} for {Id}", correlationId, id);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(effectiveTimeout);

            try
            {
                return await tcs.Task.WaitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Delete saved response request timeout for correlation {CorrelationId} after {Timeout}",
                    correlationId, effectiveTimeout);
                return null;
            }
        }
        finally
        {
            _pendingDeleteSaved.TryRemove(correlationId, out _);
        }
    }

    // ── Saved response topics ────────────────────────────────────────────────

    private string SaveResponseAckTopic => $"{UserProxyTopics.SaveResponseAck}.{options.ProxyId}";
    private string ListSavedResponsesTopic => $"{UserProxyTopics.ListSavedResponsesResponse}.{options.ProxyId}";
    private string GetSavedResponseTopic => $"{UserProxyTopics.GetSavedResponseResponse}.{options.ProxyId}";
    private string DeleteSavedAckTopic => $"{UserProxyTopics.DeleteSavedResponseAck}.{options.ProxyId}";

    // ── Saved response subscription setup ────────────────────────────────────

    private async Task EnsureSaveResponseSubscribedAsync(CancellationToken ct)
    {
        if (_saveResponseInitialized) return;

        await _saveResponseInitLock.WaitAsync(ct);
        try
        {
            if (_saveResponseInitialized) return;

            _saveResponseSubscription = await subscriber.SubscribeAsync(
                SaveResponseAckTopic,
                $"user-proxy.{options.ProxyId}.save-response",
                HandleSaveResponseAckAsync,
                QueueOptions,
                ct);

            _saveResponseInitialized = true;
        }
        finally
        {
            _saveResponseInitLock.Release();
        }
    }

    private async Task EnsureListSavedSubscribedAsync(CancellationToken ct)
    {
        if (_listSavedInitialized) return;

        await _listSavedInitLock.WaitAsync(ct);
        try
        {
            if (_listSavedInitialized) return;

            _listSavedSubscription = await subscriber.SubscribeAsync(
                ListSavedResponsesTopic,
                $"user-proxy.{options.ProxyId}.list-saved",
                HandleListSavedResponseAsync,
                QueueOptions,
                ct);

            _listSavedInitialized = true;
        }
        finally
        {
            _listSavedInitLock.Release();
        }
    }

    private async Task EnsureGetSavedSubscribedAsync(CancellationToken ct)
    {
        if (_getSavedInitialized) return;

        await _getSavedInitLock.WaitAsync(ct);
        try
        {
            if (_getSavedInitialized) return;

            _getSavedSubscription = await subscriber.SubscribeAsync(
                GetSavedResponseTopic,
                $"user-proxy.{options.ProxyId}.get-saved",
                HandleGetSavedResponseAsync,
                QueueOptions,
                ct);

            _getSavedInitialized = true;
        }
        finally
        {
            _getSavedInitLock.Release();
        }
    }

    private async Task EnsureDeleteSavedSubscribedAsync(CancellationToken ct)
    {
        if (_deleteSavedInitialized) return;

        await _deleteSavedInitLock.WaitAsync(ct);
        try
        {
            if (_deleteSavedInitialized) return;

            _deleteSavedSubscription = await subscriber.SubscribeAsync(
                DeleteSavedAckTopic,
                $"user-proxy.{options.ProxyId}.delete-saved",
                HandleDeleteSavedAckAsync,
                QueueOptions,
                ct);

            _deleteSavedInitialized = true;
        }
        finally
        {
            _deleteSavedInitLock.Release();
        }
    }

    // ── Saved response handlers ──────────────────────────────────────────────

    internal Task<MessageResult> HandleSaveResponseAckAsync(MessageEnvelope envelope, CancellationToken ct)
    {
        if (envelope.CorrelationId is null ||
            !_pendingSaveResponse.TryGetValue(envelope.CorrelationId, out var tcs))
        {
            logger.LogWarning("Received save response ack with unknown correlation ID: {CorrelationId}",
                envelope.CorrelationId);
            return Task.FromResult(MessageResult.Ack);
        }

        SaveResponseAck? response;
        try
        {
            response = envelope.GetPayload<SaveResponseAck>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to deserialize SaveResponseAck");
            tcs.TrySetException(ex);
            return Task.FromResult(MessageResult.DeadLetter);
        }

        if (response is null)
        {
            logger.LogWarning("Received null SaveResponseAck");
            return Task.FromResult(MessageResult.DeadLetter);
        }

        _pendingSaveResponse.TryRemove(envelope.CorrelationId, out _);
        tcs.TrySetResult(response);

        logger.LogDebug("Save response ack correlated for {CorrelationId}: Id={Id}", envelope.CorrelationId, response.Id);

        return Task.FromResult(MessageResult.Ack);
    }

    internal Task<MessageResult> HandleListSavedResponseAsync(MessageEnvelope envelope, CancellationToken ct)
    {
        if (envelope.CorrelationId is null ||
            !_pendingListSaved.TryGetValue(envelope.CorrelationId, out var tcs))
        {
            logger.LogWarning("Received list saved responses with unknown correlation ID: {CorrelationId}",
                envelope.CorrelationId);
            return Task.FromResult(MessageResult.Ack);
        }

        ListSavedResponsesResponse? response;
        try
        {
            response = envelope.GetPayload<ListSavedResponsesResponse>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to deserialize ListSavedResponsesResponse");
            tcs.TrySetException(ex);
            return Task.FromResult(MessageResult.DeadLetter);
        }

        if (response is null)
        {
            logger.LogWarning("Received null ListSavedResponsesResponse");
            return Task.FromResult(MessageResult.DeadLetter);
        }

        _pendingListSaved.TryRemove(envelope.CorrelationId, out _);
        tcs.TrySetResult(response);

        logger.LogDebug("List saved responses correlated for {CorrelationId} with {Count} items",
            envelope.CorrelationId, response.Items.Count);

        return Task.FromResult(MessageResult.Ack);
    }

    internal Task<MessageResult> HandleGetSavedResponseAsync(MessageEnvelope envelope, CancellationToken ct)
    {
        if (envelope.CorrelationId is null ||
            !_pendingGetSaved.TryGetValue(envelope.CorrelationId, out var tcs))
        {
            logger.LogWarning("Received get saved response with unknown correlation ID: {CorrelationId}",
                envelope.CorrelationId);
            return Task.FromResult(MessageResult.Ack);
        }

        GetSavedResponseResponse? response;
        try
        {
            response = envelope.GetPayload<GetSavedResponseResponse>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to deserialize GetSavedResponseResponse");
            tcs.TrySetException(ex);
            return Task.FromResult(MessageResult.DeadLetter);
        }

        if (response is null)
        {
            logger.LogWarning("Received null GetSavedResponseResponse");
            return Task.FromResult(MessageResult.DeadLetter);
        }

        _pendingGetSaved.TryRemove(envelope.CorrelationId, out _);
        tcs.TrySetResult(response);

        logger.LogDebug("Get saved response correlated for {CorrelationId}: Id={Id} Found={Found}",
            envelope.CorrelationId, response.Id, response.Found);

        return Task.FromResult(MessageResult.Ack);
    }

    internal Task<MessageResult> HandleDeleteSavedAckAsync(MessageEnvelope envelope, CancellationToken ct)
    {
        if (envelope.CorrelationId is null ||
            !_pendingDeleteSaved.TryGetValue(envelope.CorrelationId, out var tcs))
        {
            logger.LogWarning("Received delete saved response ack with unknown correlation ID: {CorrelationId}",
                envelope.CorrelationId);
            return Task.FromResult(MessageResult.Ack);
        }

        DeleteSavedResponseAck? response;
        try
        {
            response = envelope.GetPayload<DeleteSavedResponseAck>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to deserialize DeleteSavedResponseAck");
            tcs.TrySetException(ex);
            return Task.FromResult(MessageResult.DeadLetter);
        }

        if (response is null)
        {
            logger.LogWarning("Received null DeleteSavedResponseAck");
            return Task.FromResult(MessageResult.DeadLetter);
        }

        _pendingDeleteSaved.TryRemove(envelope.CorrelationId, out _);
        tcs.TrySetResult(response);

        logger.LogDebug("Delete saved response ack correlated for {CorrelationId}", envelope.CorrelationId);

        return Task.FromResult(MessageResult.Ack);
    }

    // ── History / Agent info ─────────────────────────────────────────────────

    internal Task<MessageResult> HandleHistoryResponseAsync(MessageEnvelope envelope, CancellationToken ct)
    {
        if (envelope.CorrelationId is null ||
            !_pendingHistory.TryGetValue(envelope.CorrelationId, out var tcs))
        {
            logger.LogWarning("Received history response with unknown correlation ID: {CorrelationId}",
                envelope.CorrelationId);
            return Task.FromResult(MessageResult.Ack);
        }

        ConversationHistoryResponse? response;
        try
        {
            response = envelope.GetPayload<ConversationHistoryResponse>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to deserialize ConversationHistoryResponse");
            tcs.TrySetException(ex);
            return Task.FromResult(MessageResult.DeadLetter);
        }

        if (response is null)
        {
            logger.LogWarning("Received null ConversationHistoryResponse");
            return Task.FromResult(MessageResult.DeadLetter);
        }

        _pendingHistory.TryRemove(envelope.CorrelationId, out _);
        tcs.TrySetResult(response);

        logger.LogDebug("History response correlated for {CorrelationId} with {TurnCount} turns",
            envelope.CorrelationId, response.Turns.Count);

        return Task.FromResult(MessageResult.Ack);
    }

    /// <summary>
    /// Hands a file's bytes to the agent, which writes them to the shared attachments directory
    /// and returns a path reference to put on <see cref="UserMessage.Attachments"/>.
    /// </summary>
    /// <remarks>
    /// Frontends co-mount the shared volume read-only and the CLI does not mount it at all, so
    /// the agent is the only process that can perform the write. Routing uploads through it also
    /// keeps the allowlist, size cap and containment check in one place. This is the one call
    /// that puts bytes on the bus; everything downstream carries the path reference instead.
    ///
    /// <para>Returns a response with <c>Success = false</c> and an <c>Error</c> the caller can
    /// show, or null when the agent did not answer in time.</para>
    /// </remarks>
    public async Task<AttachmentUploadResponse?> UploadAttachmentAsync(
        AttachmentUploadRequest request,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Preferred path: hand the bytes to the agent over HTTP so they never enter the broker.
        // Falls through to the bus when no endpoint is configured or the attempt fails, because a
        // client that cannot reach the agent's HTTP port must still be able to attach a file.
        if (!string.IsNullOrWhiteSpace(options.AttachmentUploadUrl))
        {
            var viaHttp = await TryUploadOverHttpAsync(request, cancellationToken);
            if (viaHttp is not null)
                return viaHttp;
        }

        var effectiveTimeout = timeout ?? options.DefaultReplyTimeout;
        var correlationId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<AttachmentUploadResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        _pendingUpload[correlationId] = tcs;

        try
        {
            await EnsureUploadSubscribedAsync(cancellationToken);

            var envelope = request.ToEnvelope<AttachmentUploadRequest>(
                source: options.ProxyId,
                correlationId: correlationId,
                replyTo: UploadResponseTopic);

            await publisher.PublishAsync(
                $"{UserProxyTopics.AttachmentUploadRequest}.{options.AgentName}", envelope, cancellationToken);

            logger.LogDebug(
                "Published AttachmentUploadRequest {CorrelationId} for {FileName} ({Bytes:N0} bytes)",
                correlationId, request.FileName, request.Data.Length);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(effectiveTimeout);

            try
            {
                return await tcs.Task.WaitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Attachment upload timeout for correlation {CorrelationId} after {Timeout}",
                    correlationId, effectiveTimeout);
                return null;
            }
        }
        finally
        {
            _pendingUpload.TryRemove(correlationId, out _);
        }
    }


    /// <summary>
    /// Posts the file to the agent's upload endpoint. Returns null when the attempt could not be
    /// completed — no endpoint, transport failure, an unreadable answer — which is the caller's
    /// signal to fall back to the bus. A response the agent actually produced is returned as-is,
    /// rejection included: a file the agent refused over HTTP would be refused over the bus too,
    /// and retrying it there would only make the user wait twice for the same answer.
    /// </summary>
    private async Task<AttachmentUploadResponse?> TryUploadOverHttpAsync(
        AttachmentUploadRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var client = httpClientFactory?.Invoke() ?? new HttpClient();
            try
            {
                using var content = new MultipartFormDataContent();
                var file = new ByteArrayContent(request.Data);
                file.Headers.ContentType = new MediaTypeHeaderValue(request.Mime);
                content.Add(file, "file", request.FileName);
                content.Add(new StringContent(request.SessionId), "sessionId");

                var url = options.AttachmentUploadUrl!.TrimEnd('/') + "/attachments";
                using var httpResponse = await client.PostAsync(url, content, cancellationToken);

                var body = await httpResponse.Content.ReadFromJsonAsync<AttachmentUploadResponse>(
                    cancellationToken: cancellationToken);

                if (body is null)
                {
                    logger.LogWarning(
                        "Attachment upload endpoint returned {Status} with no readable body; falling back to the bus.",
                        (int)httpResponse.StatusCode);
                    return null;
                }

                logger.LogDebug("Uploaded {FileName} ({Bytes:N0} bytes) over HTTP (success={Success})",
                    request.FileName, request.Data.Length, body.Success);
                return body;
            }
            finally
            {
                if (httpClientFactory is null)
                    client.Dispose();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex,
                "Attachment upload over HTTP failed ({Url}); falling back to the message bus.",
                options.AttachmentUploadUrl);
            return null;
        }
    }

    private string UploadResponseTopic => $"{UserProxyTopics.AttachmentUploadResponse}.{options.ProxyId}";

    private async Task EnsureUploadSubscribedAsync(CancellationToken ct)
    {
        if (_uploadInitialized) return;

        await _uploadInitLock.WaitAsync(ct);
        try
        {
            if (_uploadInitialized) return;

            _uploadSubscription = await subscriber.SubscribeAsync(
                UploadResponseTopic,
                $"user-proxy.{options.ProxyId}.upload",
                HandleUploadResponseAsync,
                QueueOptions,
                ct);

            _uploadInitialized = true;
        }
        finally
        {
            _uploadInitLock.Release();
        }
    }

    internal Task<MessageResult> HandleUploadResponseAsync(MessageEnvelope envelope, CancellationToken ct)
    {
        if (envelope.CorrelationId is null ||
            !_pendingUpload.TryGetValue(envelope.CorrelationId, out var tcs))
        {
            logger.LogWarning("Received attachment upload response with unknown correlation ID: {CorrelationId}",
                envelope.CorrelationId);
            return Task.FromResult(MessageResult.Ack);
        }

        AttachmentUploadResponse? response;
        try
        {
            response = envelope.GetPayload<AttachmentUploadResponse>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to deserialize AttachmentUploadResponse");
            tcs.TrySetException(ex);
            return Task.FromResult(MessageResult.DeadLetter);
        }

        if (response is null)
        {
            logger.LogWarning("Received null AttachmentUploadResponse");
            return Task.FromResult(MessageResult.DeadLetter);
        }

        _pendingUpload.TryRemove(envelope.CorrelationId, out _);
        tcs.TrySetResult(response);

        logger.LogDebug("Attachment upload response correlated for {CorrelationId} (success={Success})",
            envelope.CorrelationId, response.Success);

        return Task.FromResult(MessageResult.Ack);
    }
}
