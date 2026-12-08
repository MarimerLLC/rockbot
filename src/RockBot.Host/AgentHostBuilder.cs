using Microsoft.Extensions.DependencyInjection;
using RockBot.Messaging;

namespace RockBot.Host;

/// <summary>
/// Fluent builder for configuring an agent host.
/// </summary>
public sealed class AgentHostBuilder
{
    private readonly IServiceCollection _services;
    private readonly MessageTypeResolver _resolver = new();
    private readonly AgentHostOptions _options = new();
    private AgentIdentity _identity = new("default-agent");

    internal AgentHostBuilder(IServiceCollection services)
    {
        _services = services;
    }

    /// <summary>
    /// The service collection for external extension methods to register services.
    /// </summary>
    public IServiceCollection Services => _services;

    /// <summary>
    /// The current agent identity. Available for extension methods that need the agent name
    /// at registration time (e.g. for agent-specific topic subscriptions).
    /// </summary>
    public AgentIdentity Identity => _identity;

    /// <summary>
    /// Set the agent identity.
    /// </summary>
    public AgentHostBuilder WithIdentity(string name, string? instanceId = null)
    {
        _identity = instanceId is not null
            ? new AgentIdentity(name, instanceId)
            : new AgentIdentity(name);
        return this;
    }

    /// <summary>
    /// Subscribe to a topic. Optionally specify <paramref name="dispatchConcurrency"/>
    /// to allow concurrent handler invocations for this subscription. Default 1
    /// (sequential dispatch, preserves message ordering). Only bump when the handler
    /// is re-entrant and may block on cross-message coordination.
    /// </summary>
    public AgentHostBuilder SubscribeTo(string topic, int dispatchConcurrency = 1)
    {
        _options.Topics.Add(new TopicSubscription(topic, dispatchConcurrency));
        return this;
    }

    /// <summary>
    /// Subscribe to a topic with explicit <see cref="SubscriptionOptions"/>, e.g. a message
    /// TTL and idle expiry for a shared fan-out topic whose per-identity queue would
    /// otherwise outlive this agent. Dispatch concurrency is taken from
    /// <see cref="SubscriptionOptions.DispatchConcurrency"/>.
    /// </summary>
    public AgentHostBuilder SubscribeTo(string topic, SubscriptionOptions options)
    {
        _options.Topics.Add(new TopicSubscription(topic, options.DispatchConcurrency, options));
        return this;
    }

    /// <summary>
    /// Register a message type and its handler.
    /// </summary>
    public AgentHostBuilder HandleMessage<TMessage, THandler>(string? messageTypeKey = null)
        where THandler : class, IMessageHandler<TMessage>
    {
        _resolver.Register<TMessage>(messageTypeKey);
        _services.AddScoped<IMessageHandler<TMessage>, THandler>();
        return this;
    }

    /// <summary>
    /// Dispatch envelopes typed <paramref name="messageTypeKey"/> as <typeparamref name="TMessage"/>,
    /// to the handler <see cref="HandleMessage{TMessage, THandler}"/> registered for it. For a
    /// message type that was renamed: an envelope published under the old name before an upgrade is
    /// still handled.
    /// </summary>
    public AgentHostBuilder AcceptMessageType<TMessage>(string messageTypeKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageTypeKey);
        _resolver.Register<TMessage>(messageTypeKey);
        return this;
    }

    /// <summary>
    /// Add middleware to the pipeline. Middleware executes in registration order.
    /// </summary>
    public AgentHostBuilder UseMiddleware<T>() where T : class, IMiddleware
    {
        _services.AddScoped<T>();
        _services.AddSingleton(new MiddlewareRegistration(typeof(T)));
        return this;
    }

    internal void Build()
    {
        _services.AddSingleton(_identity);
        _services.AddSingleton(_resolver);
        _services.AddSingleton<IMessageTypeResolver>(_resolver);
        _services.AddSingleton<AgentClock>();
        _services.Configure<AgentHostOptions>(opts =>
        {
            foreach (var sub in _options.Topics)
                opts.Topics.Add(sub);
        });
    }
}
