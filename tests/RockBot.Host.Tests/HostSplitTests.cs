using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using RockBot.Host;
using RockBot.Llm;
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

    // Pinned from AddRockBotHost before the split (80b395c): which half each service went to.
    // A service moved between halves, or dropped, fails one of the tests below.
    private static readonly Type[] CoreServices =
    [
        typeof(SchemaMigrationRunner), typeof(LlmCostEstimator), typeof(LlmUsageLedger), typeof(ILlmGateway),
        typeof(IToolProgressNotifier), typeof(IUserActivityMonitor), typeof(ISessionTracker),
        typeof(IAgentWorkSerializer), typeof(IMessagePipeline), typeof(IWipTracker), typeof(IInboundNotificationQueue),
    ];

    private static readonly Type[] LoopServices =
    [
        typeof(ScheduledTaskRunCosts), typeof(IAgentEventPublisher), typeof(IConsequentialActionGate),
        typeof(ToolEffectClassifier), typeof(ActionRuleStore), typeof(IActionRuleSource), typeof(ActionRuleSuggestionStore),
        typeof(ActionRuleTools), typeof(IDecisionService), typeof(CorrectionDetector), typeof(TrailingOfferStripper),
        typeof(CompletionCheckClassifier), typeof(TierRoutingRefiner), typeof(IncompleteReplyCheck), typeof(FollowUpGate),
        typeof(SkillRecallPicker), typeof(AgentLoopRunner), typeof(TaskListHandOffs), typeof(DeferredToolActivations),
        typeof(AgentContextBuilder), typeof(SessionStartTracker), typeof(SessionClientCapabilityStore),
        typeof(ReplyAttachmentBuffer), typeof(SessionOriginStore), typeof(SessionClearTimes), typeof(SessionTierHistory),
        typeof(ISessionWorkRegistry), typeof(ILlmClient),
    ];

    // The pre-split start order of the host's own hosted services (configure's come in between).
    private static readonly Type[] HostedServiceOrder =
        [typeof(SchemaMigrationService), typeof(LlmUsageLedgerFlusher), typeof(InboundNotificationService), typeof(AgentHost)];

    [TestMethod]
    public void FullHost_RegistersEveryServiceThePreSplitHostDid_InTheSameStartOrder()
    {
        var full = Messaging();
        full.AddRockBotHost(agent => agent.WithIdentity("a"));

        foreach (var type in CoreServices.Concat(LoopServices))
            Assert.AreEqual(1, full.Count(d => d.ServiceType == type), $"{type.Name} registered once");
        CollectionAssert.AreEqual(HostedServiceOrder, HostedImplementations(full));
    }

    [TestMethod]
    public void CoreHost_RegistersTheCoreServices_AndNoneOfTheLoops()
    {
        var core = Messaging();
        core.AddRockBotCoreHost(agent => agent.WithIdentity("a"));

        foreach (var type in CoreServices)
            Assert.IsTrue(core.Any(d => d.ServiceType == type), $"{type.Name} is in the core");
        foreach (var type in LoopServices)
            Assert.IsFalse(core.Any(d => d.ServiceType == type), $"{type.Name} is not in the core");
        CollectionAssert.AreEqual(HostedServiceOrder, HostedImplementations(core));
    }

    [TestMethod]
    public void AgentLoop_BeforeTheCoreHost_Throws()
    {
        var services = Messaging();

        Assert.ThrowsExactly<InvalidOperationException>(() => services.AddRockBotAgentLoop());
    }

    [TestMethod]
    public void AgentLoop_AfterTheCoreHost_IsAllowed_EvenWithItsHostedServicesRemoved()
    {
        // e.g. a tool host built only to resolve services, which doesn't consume topics.
        var services = Messaging();
        services.AddRockBotCoreHost(agent => agent.WithIdentity("no-consumer"));
        services.RemoveAll(typeof(IHostedService));

        services.AddRockBotAgentLoop();

        Assert.IsTrue(services.Any(d => d.ServiceType == typeof(AgentLoopRunner)));
    }

    [TestMethod]
    public async Task FullHost_WithNoModel_OptionalLlmClientProbe_IsNull()
    {
        var services = Messaging();
        services.AddRockBotHost(agent => agent.WithIdentity("no-model"));

        await using var provider = services.BuildServiceProvider();

        Assert.IsNull(provider.GetLlmClientIfConfigured(), "no registry: the no-LLM path, not an exception");
    }

    [TestMethod]
    public async Task FullHost_WithItsOwnRegistry_StillResolvesTheLlmClient()
    {
        // An app that builds the registry itself rather than through the chat-client helpers.
        var services = Messaging();
        var model = new FixedReplyChatClient();
        services.AddSingleton(new TieredChatClientRegistry(model, model, model));
        services.AddRockBotHost(agent => agent.WithIdentity("own-registry"));

        await using var provider = services.BuildServiceProvider();

        Assert.IsNotNull(provider.GetRequiredService<ILlmClient>());
    }

    private static Type?[] HostedImplementations(IServiceCollection services) => services
        .Where(d => d.ServiceType == typeof(IHostedService) && HostedServiceOrder.Contains(d.ImplementationType))
        .Select(d => d.ImplementationType)
        .ToArray();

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
