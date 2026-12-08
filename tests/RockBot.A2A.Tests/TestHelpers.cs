using System.Text.Json;
using RockBot.Host;
using RockBot.Messaging;

namespace RockBot.A2A.Tests;

/// <summary>
/// Captures all published envelopes for assertion.
/// </summary>
internal sealed class TrackingPublisher : IMessagePublisher
{
    private readonly Lock _lock = new();

    /// <summary>
    /// The envelopes published so far. Read it once publishing has settled; while something may
    /// still publish from another thread (an A2A timeout does), use <see cref="Snapshot"/>.
    /// </summary>
    public List<(string Topic, MessageEnvelope Envelope)> Published { get; } = [];

    public IReadOnlyList<(string Topic, MessageEnvelope Envelope)> Snapshot()
    {
        lock (_lock)
            return Published.ToList();
    }

    public Task PublishAsync(string topic, MessageEnvelope envelope, CancellationToken cancellationToken = default)
    {
        lock (_lock)
            Published.Add((topic, envelope));
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Shared test helpers.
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

/// <summary>
/// Stub <see cref="IAgentTaskHandler"/> that returns a configurable result.
/// </summary>
internal sealed class StubAgentTaskHandler : IAgentTaskHandler
{
    public AgentTaskResult? ResultToReturn { get; set; }
    public Exception? ExceptionToThrow { get; set; }
    public List<(AgentTaskRequest Request, AgentTaskContext Context)> Invocations { get; } = [];

    public Task<AgentTaskResult> HandleTaskAsync(AgentTaskRequest request, AgentTaskContext context)
    {
        Invocations.Add((request, context));

        if (ExceptionToThrow is not null)
            throw ExceptionToThrow;

        return Task.FromResult(ResultToReturn ?? new AgentTaskResult
        {
            TaskId = request.TaskId,
            ContextId = request.ContextId,
            State = AgentTaskState.Completed,
            Message = new AgentMessage
            {
                Role = "agent",
                Parts = [new AgentMessagePart { Kind = "text", Text = "Done" }]
            }
        });
    }
}

/// <summary>
/// A no-op <see cref="IHttpClientFactory"/> for tests that do not exercise HTTP transport.
/// Returns a disposable <see cref="HttpClient"/> instance; callers in tests should not
/// actually make HTTP requests through it.
/// </summary>
internal sealed class NullHttpClientFactory : IHttpClientFactory
{
    public static readonly NullHttpClientFactory Instance = new();

    // HttpClient is returned here for interface compliance; in unit tests that use
    // InvokeAgentExecutor without a URL-registered agent, this client is never called.
    public HttpClient CreateClient(string name) => new();
}
