using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RockBot.Agent.Notifications;
using RockBot.Host;
using RockBot.Messaging;

namespace RockBot.Agent.Tests.Notifications;

/// <summary>Records every publish.</summary>
internal sealed class RecordingPublisher : IMessagePublisher
{
    private readonly Lock _gate = new();
    private readonly List<(string Topic, MessageEnvelope Envelope)> _published = [];

    public bool Fail { get; set; }

    public IReadOnlyList<(string Topic, MessageEnvelope Envelope)> Published
    {
        get { lock (_gate) return [.. _published]; }
    }

    public IReadOnlyList<T> PayloadsOn<T>(string topicPrefix) where T : class =>
        Published.Where(p => p.Topic.StartsWith(topicPrefix, StringComparison.Ordinal)
                             && p.Envelope.MessageType == typeof(T).FullName)
            .Select(p => p.Envelope.GetPayload<T>()!)
            .ToList();

    public Task PublishAsync(string topic, MessageEnvelope envelope, CancellationToken cancellationToken = default)
    {
        if (Fail)
            throw new InvalidOperationException("broker down");
        lock (_gate) _published.Add((topic, envelope));
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => default;
}

/// <summary>Accepts subscriptions and does nothing with them.</summary>
internal sealed class NullSubscriber : IMessageSubscriber
{
    public Task<ISubscription> SubscribeAsync(string topic, string subscriptionName,
        Func<MessageEnvelope, CancellationToken, Task<MessageResult>> handler,
        CancellationToken cancellationToken = default, int dispatchConcurrency = 1) =>
        Task.FromResult<ISubscription>(new NullSubscription(topic, subscriptionName));

    public ValueTask DisposeAsync() => default;

    private sealed class NullSubscription(string topic, string name) : ISubscription
    {
        public string Topic => topic;
        public string SubscriptionName => name;
        public bool IsActive => true;
        public ValueTask DisposeAsync() => default;
    }
}

/// <summary>Sinks available by name, for any kind unless listed per kind.</summary>
internal sealed class FakeSinkDirectory : INotificationSinkDirectory
{
    public HashSet<string> Available { get; } = new(StringComparer.OrdinalIgnoreCase) { "ntfy" };

    public bool IsAvailable(string sink, string kind) => Available.Contains(sink);
}

internal sealed class FakeTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
    public void Set(DateTimeOffset at) => _now = at;
}

internal static class NotificationTestHost
{
    public static AgentClock Clock(string profileDir, string timezone = "UTC")
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Agent:Timezone"] = timezone })
            .Build();
        return new AgentClock(config, Options.Create(new AgentProfileOptions { BasePath = profileDir }),
            NullLogger<AgentClock>.Instance);
    }
}
