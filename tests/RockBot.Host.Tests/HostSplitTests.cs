using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RockBot.Host;
using RockBot.Messaging;

namespace RockBot.Host.Tests;

/// <summary>
/// <see cref="ServiceCollectionExtensions.AddRockBotHost"/> is the message host
/// (<see cref="ServiceCollectionExtensions.AddRockBotCoreHost"/>) plus the agent loop
/// (<see cref="ServiceCollectionExtensions.AddRockBotAgentLoop"/>). An agent that only serves
/// messages takes the core alone and registers nothing it doesn't use, so its whole graph
/// validates: a service that can't be built is found at startup, not on the first message.
/// </summary>
[TestClass]
public class HostSplitTests
{
    private static readonly ServiceProviderOptions Strict = new() { ValidateOnBuild = true, ValidateScopes = true };

    [TestMethod]
    public async Task CoreHost_WithNoModel_ValidatesOnBuild_AndHasNoLoopOrLlmClient()
    {
        var services = Messaging();
        services.AddRockBotCoreHost(agent => agent.WithIdentity("core-only"));

        await using var provider = services.BuildServiceProvider(Strict);

        Assert.IsNull(provider.GetService<ILlmClient>(), "no model: optional ILlmClient probes get null");
        Assert.IsFalse(services.Any(d => d.ServiceType == typeof(AgentLoopRunner)));
        Assert.IsFalse(services.Any(d => d.ServiceType == typeof(AgentContextBuilder)));
        Assert.IsTrue(provider.GetServices<IHostedService>().OfType<AgentHost>().Any(), "the message host runs");
    }

    [TestMethod]
    public async Task CoreHost_WithAChatClient_ValidatesOnBuild_AndResolvesTheModel()
    {
        var services = Messaging();
        services.AddRockBotChatClient(new FixedReplyChatClient());
        services.AddRockBotCoreHost(agent => agent.WithIdentity("core-with-model"));

        await using var provider = services.BuildServiceProvider(Strict);

        Assert.IsNotNull(provider.GetRequiredService<IChatClient>());
        Assert.IsNotNull(provider.GetRequiredService<ILlmClient>());
    }

    [TestMethod]
    public void FullHost_IsTheCoreHostPlusTheAgentLoop()
    {
        var full = Messaging();
        full.AddRockBotHost(agent => agent.WithIdentity("a"));

        var split = Messaging();
        split.AddRockBotCoreHost(agent => agent.WithIdentity("a"));
        split.AddRockBotAgentLoop();

        CollectionAssert.AreEqual(Shape(split), Shape(full));
        Assert.IsTrue(full.Any(d => d.ServiceType == typeof(AgentLoopRunner)));
        Assert.IsTrue(full.Any(d => d.ServiceType == typeof(AgentContextBuilder)));
        Assert.IsTrue(full.Any(d => d.ServiceType == typeof(IConsequentialActionGate)));
    }

    [TestMethod]
    public void AgentLoop_AddedTwice_RegistersItsServicesOnce()
    {
        var services = Messaging();
        services.AddRockBotHost(agent => agent.WithIdentity("a"));
        var before = services.Count;

        services.AddRockBotAgentLoop();

        Assert.AreEqual(before, services.Count);
        Assert.AreEqual(1, services.Count(d => d.ServiceType == typeof(AgentLoopRunner)));
    }

    [TestMethod]
    public void LlmClient_IsRegisteredOnce_WhenTheChatClientIsAddedTwice()
    {
        var services = Messaging();
        services.AddRockBotChatClient(new FixedReplyChatClient());
        services.AddRockBotChatClient(new FixedReplyChatClient());

        Assert.AreEqual(1, services.Count(d => d.ServiceType == typeof(ILlmClient)));
    }

    // Each registration as "service <- implementation", in order: what a provider would build.
    private static string[] Shape(IServiceCollection services) => services
        .Select(d => $"{d.ServiceType.FullName} <- {d.ImplementationType?.FullName ?? (d.ImplementationFactory is not null ? "factory" : "instance")} ({d.Lifetime})")
        .ToArray();

    private static ServiceCollection Messaging()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        // As Host.CreateApplicationBuilder provides it (AgentClock reads the time zone from it).
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IMessagePublisher, StubPublisher>();
        services.AddSingleton<IMessageSubscriber, StubSubscriber>();
        return services;
    }

    private sealed class StubPublisher : IMessagePublisher
    {
        public Task PublishAsync(string topic, MessageEnvelope envelope, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubSubscriber : IMessageSubscriber
    {
        public Task<ISubscription> SubscribeAsync(string topic, string subscriptionName,
            Func<MessageEnvelope, CancellationToken, Task<MessageResult>> handler,
            CancellationToken cancellationToken = default,
            int dispatchConcurrency = 1)
            => throw new NotSupportedException("not started in these tests");

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FixedReplyChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
