using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RockBot.Host.Middleware;
using RockBot.Llm;

namespace RockBot.Host;

/// <summary>
/// DI registration extensions for the RockBot agent host.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the full RockBot agent host: the message host (<see cref="AddRockBotCoreHost"/>)
    /// and the agent loop (<see cref="AddRockBotAgentLoop"/>). Use it for an agent that runs
    /// <see cref="AgentLoopRunner"/> turns: the primary agent, research, the council.
    /// An agent that only serves messages (for example A2A tasks it answers with one model call)
    /// can call <see cref="AddRockBotCoreHost"/> alone.
    /// </summary>
    public static IServiceCollection AddRockBotHost(
        this IServiceCollection services,
        Action<AgentHostBuilder> configure)
    {
        services.AddRockBotCoreHost(configure);
        services.AddRockBotAgentLoop();
        return services;
    }

    /// <summary>
    /// Registers the RockBot message host without the agent loop: the hosted <see cref="AgentHost"/>
    /// that consumes the agent's topics, the message pipeline and its middleware, work-in-progress
    /// tracking, inbound notifications, store schema migrations, and the LLM plumbing a model call
    /// needs (cost estimation, usage ledger, gateway). Nothing here needs an agent profile, feedback
    /// store or working memory. <see cref="ILlmClient"/> is not registered here: it comes with the
    /// chat-client registration (<see cref="AddRockBotChatClient"/>, or the tiered one), so a core
    /// host with no model answers <c>GetService&lt;ILlmClient&gt;()</c> with null.
    /// <para>
    /// Add <see cref="AddRockBotAgentLoop"/> (or call <see cref="AddRockBotHost"/>) to run
    /// <see cref="AgentLoopRunner"/> turns.
    /// </para>
    /// </summary>
    public static IServiceCollection AddRockBotCoreHost(
        this IServiceCollection services,
        Action<AgentHostBuilder> configure)
    {
        var builder = new AgentHostBuilder(services);
        services.AddSingleton<CoreHostRegisteredMarker>();

        // Registered before anything the caller configures so it is the first IHostedService in
        // the collection, and therefore the first to start: no store gets to read its data until
        // the schema check has brought that data up to the version this build expects.
        services.Configure<SchemaMigrationOptions>(_ => { });
        services.AddSingleton<SchemaMigrationRunner>();
        services.AddSingleton<IHostedService, SchemaMigrationService>();

        // Register TracingMiddleware first so it's the outermost wrapper
        builder.UseMiddleware<TracingMiddleware>();
        // WIP tracking sits just inside tracing — persists the envelope to disk
        // before the handler runs and auto-completes when it returns.
        builder.UseMiddleware<WipMiddleware>();

        configure(builder);
        builder.Build();

        services.AddSingleton<LlmCostEstimator>();
        services.Configure<LlmPricingOptions>(_ => { });
        // #834: running token and cost totals, per day and per conversation, for the info views.
        services.Configure<LlmUsageOptions>(_ => { });
        services.TryAddSingleton<LlmUsageLedger>();
        services.AddHostedService<LlmUsageLedgerFlusher>();
        services.Configure<LlmGatewayOptions>(_ => { });
        services.AddSingleton<ILlmGateway, LlmGateway>();
        // ILlmClient is registered with the chat clients (AddRockBotLlmClient), not here: it needs
        // their TieredChatClientRegistry, and a host with no model must answer GetService<ILlmClient>()
        // with null rather than a client that can't be built.
        services.AddSingleton<IToolProgressNotifier, ToolProgressNotifier>();
        services.AddSingleton<IUserActivityMonitor, UserActivityMonitor>();
        services.AddSingleton<ISessionTracker, SessionBackgroundTaskTracker>();
        services.AddSingleton<IAgentWorkSerializer, AgentWorkSerializer>();
        services.AddSingleton<IMessagePipeline, MessagePipeline>();
        services.Configure<WipOptions>(_ => { });
        services.Configure<KnowledgeGraphOptions>(_ => { });
        services.AddSingleton<IWipTracker, FileWipTracker>();
        services.AddSingleton<IInboundNotificationQueue, InboundNotificationQueue>();
        services.AddSingleton<IHostedService, InboundNotificationService>();
        services.AddSingleton<IHostedService, AgentHost>();

        return services;
    }

    /// <summary>
    /// Registers the agent loop on top of <see cref="AddRockBotCoreHost"/>: <see cref="AgentLoopRunner"/>,
    /// <see cref="AgentContextBuilder"/>, the consequential-action gate and the user's autonomy
    /// rules, the decision model, the per-session stores the loop keeps (origins, tiers, client
    /// capabilities, work registry), and scheduled-task run costs.
    /// <para>
    /// The loop also needs what the agent registers through its builder: a profile
    /// (<c>WithProfile</c>), working memory, conversation memory, feedback, skills and a chat
    /// client. Registering it twice is a no-op.
    /// </para>
    /// <para>
    /// Call it after <see cref="AddRockBotCoreHost"/>: its defaults are <c>TryAdd</c>, so an
    /// override the builder registers must already be in place. Called first, it throws.
    /// </para>
    /// </summary>
    public static IServiceCollection AddRockBotAgentLoop(this IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(AgentLoopRegisteredMarker)))
            return services;
        if (!services.Any(d => d.ServiceType == typeof(CoreHostRegisteredMarker)))
            throw new InvalidOperationException(
                "Call AddRockBotCoreHost before AddRockBotAgentLoop (or use AddRockBotHost): the loop's defaults " +
                "are TryAdd registrations, so overrides registered while configuring the host must come first.");
        services.AddSingleton<AgentLoopRegisteredMarker>();

        // The loop's runner needs ILlmClient. The chat-client registrations add it; this keeps it for
        // an agent that builds its own TieredChatClientRegistry, as AddRockBotHost always did.
        services.AddRockBotLlmClient();

        // #846: per-run cost of scheduled tasks — the cost guard and the dream's tier-ceiling pass.
        services.Configure<ScheduledTaskCostOptions>(_ => { });
        services.TryAddSingleton<ScheduledTaskRunCosts>();
        // #795: structured run, task-list and subagent events for user proxies.
        services.TryAddSingleton<IAgentEventPublisher, AgentEventPublisher>();
        // #685: refuses external changes in runs whose originating user message asked for nothing.
        services.TryAddSingleton<IConsequentialActionGate, ConsequentialActionGate>();
        // #884: one "does this call change something?" answer for the gate and everything else,
        // following MCP tool annotations (#872) where the MCP layer registers them.
        services.TryAddSingleton(sp => new ToolEffectClassifier(
            sp.GetService<IToolEffectHints>(), sp.GetService<IOptions<AgentHostOptions>>()));
        // #871: the user's autonomy rules for consequential calls: agent state on the data volume.
        services.TryAddSingleton(sp => new ActionRuleStore(
            Path.Combine(sp.GetRequiredService<IOptions<AgentProfileOptions>>().Value.BasePath, ActionRuleStore.RelativePath),
            sp.GetService<ILogger<ActionRuleStore>>(),
            sp.GetService<TimeProvider>()));
        services.TryAddSingleton<IActionRuleSource>(sp => sp.GetRequiredService<ActionRuleStore>());
        // #880: what the dream suggested from repeated approval decisions; never holds rules.
        services.TryAddSingleton(sp => new ActionRuleSuggestionStore(
            Path.Combine(sp.GetRequiredService<IOptions<AgentProfileOptions>>().Value.BasePath, ActionRuleSuggestionStore.RelativePath),
            sp.GetService<ILogger<ActionRuleSuggestionStore>>(),
            sp.GetService<TimeProvider>()));
        services.TryAddSingleton<ActionRuleTools>();
        // The shared decision model (Microsoft-Decision-1): second opinion for the gate and the other
        // deterministic checks. Does nothing until DecisionModel:Endpoint/ApiKey/Deployment are set.
        services.Configure<DecisionModelOptions>(_ => { });
        services.TryAddSingleton<IDecisionService, FoundryDecisionService>();
        services.TryAddSingleton<CorrectionDetector>();
        services.TryAddSingleton<TrailingOfferStripper>();
        services.TryAddSingleton<CompletionCheckClassifier>();
        services.TryAddSingleton<TierRoutingRefiner>();
        services.TryAddSingleton<IncompleteReplyCheck>();
        services.TryAddSingleton<FollowUpGate>();
        services.TryAddSingleton<SkillRecallPicker>();
        services.AddTransient<AgentLoopRunner>();
        // #893: plans handed off with subagent work; outlives the transient runner.
        services.TryAddSingleton<TaskListHandOffs>();
        // #670: which rarely used tool families each session has loaded; outlives the transient runner.
        services.TryAddSingleton(_ => new DeferredToolActivations());
        services.AddScoped<AgentContextBuilder>();
        services.AddSingleton<SessionStartTracker>();
        services.AddSingleton<SessionClientCapabilityStore>();
        services.AddSingleton<ReplyAttachmentBuffer>();
        // #841: kept in the profile directory (not conversations/, which the conversation store
        // reads as sessions), so a result that lands after a restart still has its anchor.
        services.AddSingleton(sp => new SessionOriginStore(
            Path.Combine(sp.GetRequiredService<IOptions<AgentProfileOptions>>().Value.BasePath, SessionOriginStore.FileName),
            sp.GetService<ILogger<SessionOriginStore>>(),
            sp.GetService<TimeProvider>()));
        services.AddSingleton<SessionClearTimes>();
        services.AddSingleton<SessionTierHistory>();
        // #665: per-conversation record of subagent results and artifacts.
        services.Configure<SessionWorkRegistryOptions>(_ => { });
        services.AddSingleton<ISessionWorkRegistry>(sp => new SessionWorkRegistry(
            sp.GetService<IOptions<SessionWorkRegistryOptions>>()?.Value,
            toolEffects: sp.GetService<ToolEffectClassifier>()));

        return services;
    }

    // Marks that AddRockBotAgentLoop ran, so a second call (AddRockBotHost plus an explicit
    // AddRockBotAgentLoop) doesn't register the loop's services twice.
    private sealed class AgentLoopRegisteredMarker;

    // Marks that AddRockBotCoreHost ran, for AddRockBotAgentLoop's call-order check. A marker,
    // not the AgentHost registration, so a host that replaces or removes AgentHost still counts.
    private sealed class CoreHostRegisteredMarker;

    /// <summary>
    /// Registers <see cref="ILlmClient"/> over the <see cref="TieredChatClientRegistry"/>. Called by
    /// <see cref="AddRockBotChatClient"/> and the tiered chat-client registration, which are what
    /// make a registry; an earlier <see cref="ILlmClient"/> registration is kept.
    /// </summary>
    public static IServiceCollection AddRockBotLlmClient(this IServiceCollection services)
    {
        services.TryAddTransient<ILlmClient, LlmClient>();
        return services;
    }

    /// <summary>
    /// Registers the <see cref="IChatClient"/> for the agent, optionally wrapping it in
    /// <see cref="RockBotFunctionInvokingChatClient"/> for native structured tool calling.
    /// When <see cref="ModelBehavior.UseTextBasedToolCalling"/> is true, the raw client is
    /// registered as-is and <see cref="AgentLoopRunner"/> handles the manual tool loop.
    /// <para>
    /// Uses <see cref="ServiceCollectionDescriptorExtensions.TryAddSingleton{TService}"/>
    /// for <see cref="ModelBehavior"/> so callers that pre-register it (e.g. with explicit
    /// overrides) take priority. When no prior registration exists, resolves from
    /// <see cref="IModelBehaviorProvider"/> using the inner client's model ID.
    /// </para>
    /// </summary>
    public static IServiceCollection AddRockBotChatClient(
        this IServiceCollection services,
        IChatClient innerClient)
    {
        // TryAdd: only registers ModelBehavior if not already present.
        // Agents that pre-register ModelBehavior (e.g. ResearchAgent with custom overrides)
        // or use AddModelBehaviors() will keep their existing registration.
        services.TryAddSingleton(sp =>
        {
            var provider = sp.GetService<IModelBehaviorProvider>();
            if (provider is not null)
            {
                var modelId = innerClient.GetService<ChatClientMetadata>()?.DefaultModelId;
                return provider.GetBehavior(modelId);
            }

            // No behavior provider registered — use defaults.
            return ModelBehavior.Default;
        });

        services.AddSingleton<IChatClient>(sp =>
        {
            var behavior = sp.GetRequiredService<ModelBehavior>();
            if (behavior.UseTextBasedToolCalling)
                // Tools stay in ChatOptions for AgentLoopRunner to dispatch parsed calls.
                // Only suppress them on the wire when the provider rejects a tools array
                // outright — see ToolStrippingChatClient.
                return behavior.SuppressToolSchemaInRequest
                    ? new ToolStrippingChatClient(innerClient)
                    : innerClient;

            return new RockBotFunctionInvokingChatClient(
                innerClient,
                sp.GetService<IToolProgressNotifier>(),
                sp.GetService<IToolCallLog>(),
                behavior,
                sp.GetRequiredService<LlmCostEstimator>(),
                // Optional: only stashes oversized tool results. An agent that registers no
                // working memory (e.g. one that never offers tools) still gets a client.
                sp.GetService<IWorkingMemory>(),
                sp.GetRequiredService<IOptions<AgentHostOptions>>(),
                sp.GetRequiredService<ILogger<RockBotFunctionInvokingChatClient>>(),
                sp.GetService<IncompleteReplyCheck>());
        });

        // LlmClient now requires TieredChatClientRegistry. When a single client is
        // configured (non-tiered path), register a registry that uses it for all tiers.
        services.AddSingleton(sp =>
        {
            var client = sp.GetRequiredService<IChatClient>();
            return new TieredChatClientRegistry(client, client, client);
        });
        services.AddRockBotLlmClient();

        return services;
    }
}
