using System.Text.Json;
using RockBot.Messaging;

namespace RockBot.UserProxy.Tests;

/// <summary>
/// Captures all published envelopes for assertion.
/// </summary>
internal sealed class TrackingPublisher : IMessagePublisher
{
    public List<(string Topic, MessageEnvelope Envelope)> Published { get; } = [];

    public Task PublishAsync(string topic, MessageEnvelope envelope, CancellationToken cancellationToken = default)
    {
        Published.Add((topic, envelope));
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Stub subscriber that captures the handler so tests can simulate incoming messages.
/// Supports multiple subscriptions, exposing the last-registered subscription for
/// backward-compatible access via <see cref="CapturedHandler"/> etc.
/// </summary>
internal sealed class StubSubscriber : IMessageSubscriber
{
    private readonly List<(string Topic, string SubscriptionName, Func<MessageEnvelope, CancellationToken, Task<MessageResult>> Handler)> _subscriptions = [];

    // Backward-compat: expose the first registered subscription (StartAsync registers user response first)
    public Func<MessageEnvelope, CancellationToken, Task<MessageResult>>? CapturedHandler =>
        _subscriptions.Count > 0 ? _subscriptions[0].Handler : null;
    public string? CapturedTopic =>
        _subscriptions.Count > 0 ? _subscriptions[0].Topic : null;
    public string? CapturedSubscriptionName =>
        _subscriptions.Count > 0 ? _subscriptions[0].SubscriptionName : null;

    /// <summary>Returns the message handler registered for the given topic, or null.</summary>
    public Func<MessageEnvelope, CancellationToken, Task<MessageResult>>? GetHandlerForTopic(string topic) =>
        _subscriptions.FirstOrDefault(s => s.Topic == topic).Handler;

    public Task<ISubscription> SubscribeAsync(
        string topic,
        string subscriptionName,
        Func<MessageEnvelope, CancellationToken, Task<MessageResult>> handler,
        CancellationToken cancellationToken = default,
        int dispatchConcurrency = 1)
    {
        _subscriptions.Add((topic, subscriptionName, handler));
        return Task.FromResult<ISubscription>(new StubSubscription(topic, subscriptionName));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Minimal subscription stub.
/// </summary>
internal sealed class StubSubscription(string topic, string subscriptionName) : ISubscription
{
    public string Topic => topic;
    public string SubscriptionName => subscriptionName;
    public bool IsActive => true;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Captures displayed replies and errors for assertion.
/// </summary>
internal sealed class StubUserFrontend : IUserFrontend
{
    public List<AgentReply> DisplayedReplies { get; } = [];
    public List<AgentReply> DisplayedStatusReplies { get; } = [];
    public List<string> DisplayedErrors { get; } = [];

    public Task DisplayReplyAsync(AgentReply reply, CancellationToken cancellationToken = default)
    {
        DisplayedReplies.Add(reply);
        return Task.CompletedTask;
    }

    // Override so the default interface implementation (which delegates to
    // DisplayReplyAsync) doesn't fold status replies back into DisplayedReplies.
    public Task DisplayStatusAsync(AgentReply reply, CancellationToken cancellationToken = default)
    {
        DisplayedStatusReplies.Add(reply);
        return Task.CompletedTask;
    }

    public Task DisplayErrorAsync(string message, CancellationToken cancellationToken = default)
    {
        DisplayedErrors.Add(message);
        return Task.CompletedTask;
    }

    /// <summary>What <see cref="ShowsReplyIn"/> answers; null answers true, as the default does.</summary>
    public Func<string, AgentReply, bool>? Shows { get; set; }

    public bool ShowsReplyIn(string sessionId, AgentReply reply) => Shows?.Invoke(sessionId, reply) ?? true;

    public List<McpQuestionStatus> QuestionStatuses { get; } = [];

    public Task OnMcpQuestionStatusAsync(McpQuestionStatus status, CancellationToken cancellationToken = default)
    {
        QuestionStatuses.Add(status);
        return Task.CompletedTask;
    }

    public List<McpUrlPromptStatus> UrlPromptStatuses { get; } = [];

    public Task OnMcpUrlPromptStatusAsync(McpUrlPromptStatus status, CancellationToken cancellationToken = default)
    {
        UrlPromptStatuses.Add(status);
        return Task.CompletedTask;
    }

    public List<McpSignInStatus> SignInStatuses { get; } = [];

    public Task OnMcpSignInStatusAsync(McpSignInStatus status, CancellationToken cancellationToken = default)
    {
        SignInStatuses.Add(status);
        return Task.CompletedTask;
    }

    public List<PendingActionNotice> PendingActions { get; } = [];

    public List<UserNotification> Notifications { get; } = [];

    public Task OnNotificationAsync(UserNotification notification, CancellationToken cancellationToken = default)
    {
        lock (Notifications) Notifications.Add(notification);
        return Task.CompletedTask;
    }

    public Task OnPendingActionAsync(PendingActionNotice notice, CancellationToken cancellationToken = default)
    {
        PendingActions.Add(notice);
        return Task.CompletedTask;
    }

    public List<RunStarted> RunsStarted { get; } = [];
    public List<RunHeartbeat> RunHeartbeats { get; } = [];
    public List<RunFinished> RunsFinished { get; } = [];
    public List<SubagentStarted> SubagentsStarted { get; } = [];
    public List<SubagentFinished> SubagentsFinished { get; } = [];
    public List<ActiveStatusResponse> WorkSnapshots { get; } = [];
    public List<PlanSnapshot> PlanSnapshots { get; } = [];
    public List<PlanDelta> PlanDeltas { get; } = [];

    public Task OnRunStartedAsync(RunStarted run, CancellationToken cancellationToken = default) => Add(RunsStarted, run);
    public Task OnRunHeartbeatAsync(RunHeartbeat heartbeat, CancellationToken cancellationToken = default) => Add(RunHeartbeats, heartbeat);
    public Task OnRunFinishedAsync(RunFinished run, CancellationToken cancellationToken = default) => Add(RunsFinished, run);
    public Task OnSubagentStartedAsync(SubagentStarted started, CancellationToken cancellationToken = default) => Add(SubagentsStarted, started);
    public Task OnSubagentFinishedAsync(SubagentFinished finished, CancellationToken cancellationToken = default) => Add(SubagentsFinished, finished);
    public List<WispStarted> WispsStarted { get; } = [];
    public List<WispFinished> WispsFinished { get; } = [];
    public Task OnWispStartedAsync(WispStarted started, CancellationToken cancellationToken = default) => Add(WispsStarted, started);
    public Task OnWispFinishedAsync(WispFinished finished, CancellationToken cancellationToken = default) => Add(WispsFinished, finished);
    public Task OnActiveWorkSnapshotAsync(ActiveStatusResponse snapshot, CancellationToken cancellationToken = default) => Add(WorkSnapshots, snapshot);
    public Task OnPlanSnapshotAsync(PlanSnapshot snapshot, CancellationToken cancellationToken = default) => Add(PlanSnapshots, snapshot);
    public Task OnPlanDeltaAsync(PlanDelta delta, CancellationToken cancellationToken = default) => Add(PlanDeltas, delta);

    private static Task Add<T>(List<T> list, T item)
    {
        lock (list) list.Add(item);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Subscriber stub that throws on the first N calls to <see cref="SubscribeAsync"/>,
/// then succeeds. Used to verify retry logic.
/// </summary>
internal sealed class FailingThenSucceedingSubscriber(int failCount) : IMessageSubscriber
{
    private int _callCount;
    private readonly List<string> _subscribedTopics = [];

    public int CallCount => _callCount;

    public Func<MessageEnvelope, CancellationToken, Task<MessageResult>>? CapturedHandler { get; private set; }
    public string? CapturedTopic { get; private set; }

    /// <summary>All topics that have been successfully subscribed to, in order.</summary>
    public IReadOnlyList<string> SubscribedTopics
    {
        get { lock (_subscribedTopics) return _subscribedTopics.ToArray(); }
    }

    public Task<ISubscription> SubscribeAsync(
        string topic,
        string subscriptionName,
        Func<MessageEnvelope, CancellationToken, Task<MessageResult>> handler,
        CancellationToken cancellationToken = default,
        int dispatchConcurrency = 1)
    {
        var call = Interlocked.Increment(ref _callCount);

        if (call <= failCount)
            throw new InvalidOperationException($"Simulated connection failure #{call}");

        CapturedHandler = handler;
        CapturedTopic = topic;
        lock (_subscribedTopics) _subscribedTopics.Add(topic);
        return Task.FromResult<ISubscription>(new StubSubscription(topic, subscriptionName));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Shared test helpers for creating envelopes.
/// </summary>
internal static class TestEnvelopeHelper
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static MessageEnvelope CreateEnvelope<T>(
        T payload,
        string source = "test-source",
        string? correlationId = null,
        string? replyTo = null)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        return MessageEnvelope.Create(
            messageType: typeof(T).FullName ?? typeof(T).Name,
            body: body,
            source: source,
            correlationId: correlationId,
            replyTo: replyTo);
    }
}
