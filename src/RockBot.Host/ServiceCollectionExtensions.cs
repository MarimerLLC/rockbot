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
    /// Registers the RockBot agent host runtime.
    /// </summary>
    public static IServiceCollection AddRockBotHost(
        this IServiceCollection services,
        Action<AgentHostBuilder> configure)
    {
        var builder = new AgentHostBuilder(services);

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
        // #846: per-run cost of scheduled tasks — the cost guard and the dream's tier-ceiling pass.
        services.Configure<ScheduledTaskCostOptions>(_ => { });
        services.TryAddSingleton<ScheduledTaskRunCosts>();
        services.Configure<LlmGatewayOptions>(_ => { });
        services.AddSingleton<ILlmGateway, LlmGateway>();
        services.AddTransient<ILlmClient, LlmClient>();
        services.AddSingleton<IToolProgressNotifier, ToolProgressNotifier>();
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

        return services;
    }
}
