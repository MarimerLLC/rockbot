using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenAI;
using RockBot.Host;
using RockBot.Llm;
using RockBot.Messaging.RabbitMQ;
using RockBot.Agent.McpBridge;
using RockBot.Agent.McpBridge.ArgGuards;
using RockBot.Scripts.Remote;
using RockBot.Agent;
using RockBot.Memory;
using RockBot.Observation;
using RockBot.Skills;
using RockBot.Tools;
using RockBot.Tools.Mcp;
using RockBot.A2A;
using RockBot.ServiceSearch;
using RockBot.Subagent;
using RockBot.Subagent.Worker;
using RockBot.Wisp;
using RockBot.Llm.Copilot;
using RockBot.Llm.Anthropic;
using GitHub.Copilot.SDK;
using RockBot.Tools.FileSystem;
using RockBot.Tools.Scheduling;
using RockBot.Tools.Web;
using RockBot.Telemetry;
using RockBot.UserProxy;

var builder = Host.CreateApplicationBuilder(args);

// Always load user secrets (CreateApplicationBuilder only loads them in Development)
builder.Configuration.AddUserSecrets<Program>();

// Load optional appsettings.json from the PVC so cluster-side config (e.g. HeartbeatPatrol:CronExpression)
// can be changed without rebuilding the image. Layered after env vars so it takes precedence.
{
    var pvcBase = builder.Configuration["AgentProfile__BasePath"] ?? builder.Configuration["AgentProfile:BasePath"];
    if (pvcBase is not null)
        builder.Configuration.AddJsonFile(Path.Combine(pvcBase, "appsettings.json"), optional: true, reloadOnChange: false);
}

// #922: configuration keys named after schedules still work for one release, read under their
// new names. Added after every other source and before any section is bound; logged once the host is built.
var (legacyConfigValues, legacyConfigWarnings) = LegacyConfigKeys.Resolve(builder.Configuration);
if (legacyConfigValues.Count > 0)
    builder.Configuration.AddInMemoryCollection(legacyConfigValues);

var agentName = builder.Configuration["Agent:Name"] ?? "RockBot";

builder.Services.AddRockBotRabbitMq(opts => builder.Configuration.GetSection("RabbitMq").Bind(opts));

// OpenTelemetry — enabled via Telemetry:Enabled config key (set in k8s ConfigMap)
// ServiceName defaults to the agent name so multi-instance deployments are
// distinguishable in Grafana dashboards without extra config.
if (builder.Configuration.GetValue<bool>("Telemetry:Enabled"))
{
    builder.Services.AddRockBotTelemetry(opts =>
    {
        builder.Configuration.GetSection("Telemetry").Bind(opts);
        if (opts.ServiceName == "rockbot")
            opts.ServiceName = agentName;
    });
}

// ── LLM configuration — three-tier (Low / Balanced / High) ──────────────────
// Reads from the "LLM" config section. Three-tier keys:
//   LLM__Balanced__Endpoint, LLM__Balanced__ApiKey, LLM__Balanced__ModelId
//   LLM__Low__Endpoint, LLM__Low__ApiKey, LLM__Low__ModelId        (optional, falls back to Balanced)
//   LLM__High__Endpoint, LLM__High__ApiKey, LLM__High__ModelId     (optional, falls back to Balanced)
// Backward-compat flat keys (LLM__Endpoint, LLM__ApiKey, LLM__ModelId) are mapped to Balanced.
var llmSection = builder.Configuration.GetSection("LLM");

var tierOptions = new LlmTierOptions();
llmSection.Bind(tierOptions);

// Backward compat: flat LLM__{Endpoint/ApiKey/ModelId} → Balanced
// Only apply if the flat key is set AND the structured key isn't already populated.
if (!tierOptions.Balanced.IsConfigured)
{
    if (!string.IsNullOrEmpty(llmSection["Endpoint"]))
        tierOptions.Balanced.Endpoint = llmSection["Endpoint"];
    if (!string.IsNullOrEmpty(llmSection["ApiKey"]))
        tierOptions.Balanced.ApiKey   = llmSection["ApiKey"];
    if (!string.IsNullOrEmpty(llmSection["ModelId"]))
        tierOptions.Balanced.ModelId  = llmSection["ModelId"];
}

// If BalancedModels is used exclusively (no single Balanced key), seed Balanced from
// the first entry so that Low/High tier fallback resolution continues to work.
if (!tierOptions.Balanced.IsConfigured && tierOptions.BalancedModels.Count > 0)
    tierOptions.Balanced = tierOptions.BalancedModels[0];

// Published to DI after all the compat fixups above, so anything reading it sees the same
// resolved tiers the chat clients were built from. Tools that hand bytes to a model consult
// SupportsImageInput here to find a tier that can actually see — see design/multimodal-input.md.
builder.Services.AddSingleton(tierOptions);

// ── Per-tier client builder — each tier can use a different provider ─────────
// Global provider default: LLM__Provider (Copilot | Anthropic | empty = OpenAI-compatible)
// Per-tier override: LLM__Low__Provider, LLM__Balanced__Provider, LLM__High__Provider
var globalProvider = llmSection["Provider"];

// Provider-wide Anthropic settings (prompt caching, cache TTL, default output cap):
// LLM__Anthropic__PromptCaching, LLM__Anthropic__CacheTtl, LLM__Anthropic__DefaultMaxOutputTokens
var anthropicOptions = new AnthropicProviderOptions();
llmSection.GetSection("Anthropic").Bind(anthropicOptions);

// Lazy-initialized Copilot singleton — created only if at least one tier uses Copilot.
CopilotClient? copilotClient = null;
CopilotChatClientOptions? copilotBaseOptions = null;
ILoggerFactory? copilotLoggerFactory = null;
CopilotUsageTracker? copilotUsageTracker = null;
ICopilotSessionEvents? copilotSessionEvents = null;

async Task<CopilotClient> GetOrCreateCopilotClientAsync()
{
    if (copilotClient is not null)
        return copilotClient;

    copilotBaseOptions = new CopilotChatClientOptions();
    llmSection.Bind(copilotBaseOptions);
    copilotLoggerFactory = LoggerFactory.Create(b =>
        b.AddConsole().SetMinimumLevel(LogLevel.Information));

    // Usage tracker writes metrics to the shared data volume for introspection MCP.
    var basePath = builder.Configuration["AgentProfile:BasePath"] ?? "/data/agent";
    copilotUsageTracker = new CopilotUsageTracker(Path.Combine(basePath, "copilot-usage.json"));

    // Session events bridge — deferred resolution of IToolProgressNotifier from DI.
    copilotSessionEvents = new CopilotSessionEventsBridge();

    copilotClient = await CopilotClientFactory.CreateAndStartAsync(copilotBaseOptions);
    return copilotClient;
}

IChatClient BuildOpenAIClient(LlmTierConfig config, bool sdkRetries = true)
{
    var clientOptions = new OpenAIClientOptions
    {
        Endpoint = new Uri(config.Endpoint!),
        // Extend from the 100s default — subagents with large tool sets generate
        // longer responses that can exceed the default before the body is fully read.
        NetworkTimeout = TimeSpan.FromMinutes(5)
    };

    // Inside a fallback chain the SDK's retry policy works against us: it silently waits
    // out each 429's retry-after (~30s on Azure) until FallbackChatClient's per-attempt
    // timeout fires, so a throttled model burned ~3 minutes per turn before failing over.
    // With retries off, the 429 reaches FallbackChatClient at once and it moves on.
    if (!sdkRetries)
        clientOptions.RetryPolicy = new ClientRetryPolicy(maxRetries: 0);

    // repetition_penalty has no ChatOptions equivalent, so it is injected into the
    // serialised body by a pipeline policy. Only registered when configured, so the
    // request shape is byte-identical to before for everyone who leaves it unset.
    var repetitionPenalty = builder.Configuration.GetValue<float?>("AgentHost:RepetitionPenalty");
    if (repetitionPenalty is > 0f)
    {
        clientOptions.AddPolicy(new RepetitionPenaltyPolicy(repetitionPenalty.Value),
            PipelinePosition.PerCall);
        // Logged because the failure mode is silent: an unbound or mistyped setting looks
        // exactly like a working one from the outside, and the symptom it treats (verbatim
        // looping) takes several turns to reappear.
        Console.WriteLine($"    repetition_penalty={repetitionPenalty.Value} (body-injected)");
    }

    // Reasoning effort is per-tier: a cheap Low tier and a deliberating High tier want
    // different budgets. Injected into the body for the same reason as repetition_penalty —
    // ChatOptions cannot express OpenRouter's nested reasoning object, and the flat
    // reasoning_effort field it *can* express is accepted and ignored by OpenRouter.
    var reasoningEffort = ReasoningEffortPolicy.Normalise(config.ReasoningEffort);
    if (reasoningEffort is not null)
    {
        clientOptions.AddPolicy(new ReasoningEffortPolicy(reasoningEffort),
            PipelinePosition.PerCall);
        Console.WriteLine($"    reasoning.effort={reasoningEffort} (body-injected)");
    }
    else if (!string.IsNullOrWhiteSpace(config.ReasoningEffort))
    {
        // Warned rather than thrown: the model still answers, it simply keeps its default
        // reasoning budget and the only visible effect is a bill that never came down.
        Console.WriteLine($"    WARNING: ignoring unrecognised ReasoningEffort " +
                          $"'{config.ReasoningEffort}' (expected minimal/low/medium/high/none)");
    }

    // GPT-5 verbosity: the provider's own answer-length dial (#730). Body-injected because
    // ChatOptions has no field for it.
    var verbosity = VerbosityPolicy.Normalise(config.Verbosity);
    if (verbosity is not null)
    {
        clientOptions.AddPolicy(new VerbosityPolicy(verbosity), PipelinePosition.PerCall);
        Console.WriteLine($"    verbosity={verbosity} (body-injected)");
    }
    else if (!string.IsNullOrWhiteSpace(config.Verbosity))
    {
        Console.WriteLine($"    WARNING: ignoring unrecognised Verbosity " +
                          $"'{config.Verbosity}' (expected low/medium/high)");
    }

    // OpenRouter attributes spend to whatever app the client names in its headers; without
    // them every call shows up as "unknown" on the activity dashboard. Registered only for
    // OpenRouter endpoints so the app name is not disclosed to unrelated providers.
    if (OpenRouterAttributionPolicy.IsOpenRouterEndpoint(config.Endpoint))
    {
        var appName = builder.Configuration["LLM:AppName"] is { Length: > 0 } n
            ? n : OpenRouterAttributionPolicy.DefaultAppName;
        var appUrl = builder.Configuration["LLM:AppUrl"] is { Length: > 0 } u
            ? u : OpenRouterAttributionPolicy.DefaultAppUrl;

        clientOptions.AddPolicy(
            new OpenRouterAttributionPolicy(appName, appUrl), PipelinePosition.PerCall);
        Console.WriteLine($"    OpenRouter attribution: {appName} <{appUrl}>");
    }

    return new OpenAIClient(new ApiKeyCredential(config.ApiKey!), clientOptions)
        .GetChatClient(config.ModelId!).AsIChatClient();
}

// Each concrete model client carries its own model's AdditionalSystemPrompt (#730). The
// context builder injects the startup model's prompt, which is wrong for every other model —
// fallback entries and the Low/High tiers. The behavior provider only exists once the host is
// built, so the wrapper resolves it through this deferred reference.
IModelBehaviorProvider? modelBehaviorProvider = null;
var modelBehaviorLogger = LoggerFactory.Create(b => b.AddConsole().SetMinimumLevel(LogLevel.Information))
    .CreateLogger<ModelBehaviorPromptChatClient>();

async Task<IChatClient> BuildClientForTierAsync(LlmTierConfig config, string tierName, bool sdkRetries = true)
{
    var client = await BuildRawClientForTierAsync(config, tierName, sdkRetries);
    var modelId = config.ModelId ?? copilotBaseOptions?.ModelId;
    return string.IsNullOrEmpty(modelId)
        ? client
        : new ModelBehaviorPromptChatClient(client, modelId,
            id => modelBehaviorProvider?.GetBehavior(id), modelBehaviorLogger);
}

async Task<IChatClient> BuildRawClientForTierAsync(LlmTierConfig config, string tierName, bool sdkRetries = true)
{
    if (config.IsCopilot(globalProvider))
    {
        var client = await GetOrCreateCopilotClientAsync();
        var modelId = config.ModelId ?? copilotBaseOptions!.ModelId;
        var opts = new CopilotChatClientOptions
        {
            ModelId = modelId,
            UseLoggedInUser = copilotBaseOptions!.UseLoggedInUser,
            GitHubToken = copilotBaseOptions.GitHubToken,
            RequestTimeout = copilotBaseOptions.RequestTimeout,
            MaxRetries = copilotBaseOptions.MaxRetries,
            RetryBaseDelay = copilotBaseOptions.RetryBaseDelay
        };
        Console.WriteLine($"  {tierName}: Copilot ({modelId})");
        return new CopilotChatClient(
            client, opts,
            copilotLoggerFactory!.CreateLogger<CopilotChatClient>(),
            copilotUsageTracker,
            copilotSessionEvents);
    }

    if (config.IsAnthropic(globalProvider))
    {
        if (string.IsNullOrEmpty(config.ApiKey) || string.IsNullOrEmpty(config.ModelId))
            throw new InvalidOperationException(
                $"{tierName}: the Anthropic provider needs both ApiKey and ModelId.");

        Console.WriteLine($"  {tierName}: Anthropic ({config.ModelId}" +
                          (string.IsNullOrEmpty(config.Endpoint) ? ")" : $" @ {config.Endpoint})"));
        Console.WriteLine(anthropicOptions.PromptCaching
            ? $"    prompt caching on (ttl={anthropicOptions.CacheTtl ?? "5m"})"
            : "    prompt caching OFF");
        if (!AnthropicChatClientFactory.TryParseEffort(config.ReasoningEffort, out var effort))
        {
            // Same reasoning as the OpenAI path: the model still answers, so a bad value only
            // shows up as a bill that never came down.
            Console.WriteLine($"    WARNING: ignoring ReasoningEffort '{config.ReasoningEffort}' " +
                              "(expected minimal/low/medium/high/xhigh/max; current Claude models can't disable thinking)");
        }
        else if (effort is not null)
        {
            Console.WriteLine($"    output_config.effort from ReasoningEffort={config.ReasoningEffort}");
        }

        return AnthropicChatClientFactory.Create(
            config.ApiKey, config.ModelId, config.Endpoint, config.ReasoningEffort,
            anthropicOptions, sdkRetries, timeout: TimeSpan.FromMinutes(5));
    }

    Console.WriteLine($"  {tierName}: OpenAI-compatible ({config.ModelId} @ {config.Endpoint})");
    return BuildOpenAIClient(config, sdkRetries);
}

// Determine whether any tier is configured.
var anyConfigured = tierOptions.Balanced.IsConfigured
    || (tierOptions.Balanced.IsAnthropic(globalProvider) && tierOptions.Balanced.HasModelId)
    || tierOptions.BalancedModels.Count > 0
    || !string.IsNullOrEmpty(globalProvider)
    || tierOptions.Low.IsCopilot(globalProvider)
    || tierOptions.High.IsCopilot(globalProvider);

if (anyConfigured)
{
    Console.WriteLine("LLM tier configuration:");

    // Build the balanced inner client: use FallbackChatClient when multiple models are listed.
    IChatClient balancedInner;
    if (tierOptions.BalancedModels.Count > 1)
    {
        var fallbackLoggerFactory = LoggerFactory.Create(b =>
            b.AddConsole().SetMinimumLevel(LogLevel.Warning));
        var fallbackLogger = fallbackLoggerFactory.CreateLogger<FallbackChatClient>();

        var entries = new List<(string ModelId, IChatClient Client)>();
        // Every entry but the last fails over on 429 instead of waiting it out; the last
        // has nowhere to go, so it keeps the SDK's retry-after handling.
        var lastIndex = tierOptions.BalancedModels.Count - 1;
        foreach (var cfg in tierOptions.BalancedModels)
            entries.Add((cfg.ModelId!, await BuildClientForTierAsync(cfg, $"Balanced[{entries.Count}]",
                sdkRetries: entries.Count == lastIndex)));

        var agentHostOpts = new AgentHostOptions();
        builder.Configuration.GetSection("AgentHost").Bind(agentHostOpts);

        // Image requests go only to entries that can read them (#818).
        var chainImageSupport = tierOptions.BalancedChainImageSupport();
        Console.WriteLine("  Balanced chain image input: " + string.Join(", ",
            chainImageSupport.Select((sees, i) => $"[{i}] {(sees ? "yes" : "no")}")));
        if (tierOptions.UsesLegacyBalancedImageFlag)
        {
            Console.WriteLine("    WARNING: LLM:Balanced:SupportsImageInput is set but no BalancedModels entry " +
                              "sets its own, so every fallback is assumed to read images. Set " +
                              "LLM:BalancedModels:<n>:SupportsImageInput on each entry that can.");
        }

        balancedInner = new FallbackChatClient(entries, fallbackLogger,
            perAttemptTimeout: agentHostOpts.LlmCallTimeout,
            supportsImageInput: chainImageSupport);
    }
    else if (tierOptions.BalancedModels.Count == 1)
    {
        balancedInner = await BuildClientForTierAsync(tierOptions.BalancedModels[0], "Balanced");
    }
    else
    {
        balancedInner = await BuildClientForTierAsync(tierOptions.Balanced, "Balanced");
    }

    var lowConfig = tierOptions.Resolve(ModelTier.Low);
    var highConfig = tierOptions.Resolve(ModelTier.High);

    // AddRockBotTieredChatClients must be called BEFORE AddModelBehaviors so that
    // its TryAddSingleton<ModelBehavior> (which uses the inner client closure directly)
    // wins over AddModelBehaviors' factory (which resolves IChatClient from DI and would
    // create a circular dependency: IChatClient → TieredChatClientRegistry → ModelBehavior
    // → IChatClient → deadlock).
    builder.Services.AddRockBotTieredChatClients(
        lowInnerClient:      await BuildClientForTierAsync(lowConfig, "Low"),
        balancedInnerClient: balancedInner,
        highInnerClient:     await BuildClientForTierAsync(highConfig, "High"));

    builder.Services.AddModelBehaviors(opts =>
        builder.Configuration.GetSection("ModelBehaviors").Bind(opts));

    // LLM:FixedTier pins every request to one tier, bypassing keyword classification.
    // Useful when tiers hold genuinely different models rather than quality grades of the
    // same one — e.g. a creative agent whose conversation must always use the model chosen
    // for its voice, while a background service points at another tier for a different job.
    var fixedTier = builder.Configuration["LLM:FixedTier"];
    if (!string.IsNullOrWhiteSpace(fixedTier)
        && Enum.TryParse<ModelTier>(fixedTier, ignoreCase: true, out var pinnedTier))
    {
        builder.Services.AddSingleton<ILlmTierSelector>(_ => new FixedTierSelector(pinnedTier));
        Console.WriteLine($"LLM tier selection pinned to {pinnedTier} (LLM:FixedTier)");
    }
    else
    {
        builder.Services.AddSingleton<ILlmTierSelector, KeywordTierSelector>();
    }
}
else
{
    builder.Services.AddRockBotChatClient(new EchoChatClient());
    builder.Services.AddSingleton<ILlmTierSelector>(_ => new FixedTierSelector(ModelTier.Balanced));
    Console.WriteLine("No LLM config found — using EchoChatClient.");
    Console.WriteLine("Set LLM:Balanced:Endpoint (or legacy LLM:Endpoint), LLM:Balanced:ApiKey, and LLM:Balanced:ModelId to configure.");
}

// Tier routing logger — appends routing decisions to tier-routing-log.jsonl for dream self-correction
builder.Services.AddSingleton<TierRoutingLogger>();

// Optional text-embedding model for hybrid BM25 + vector search.
// When Embedding:Endpoint is set, stores use cosine similarity alongside BM25.
builder.Services.Configure<EmbeddingOptions>(builder.Configuration.GetSection("Embedding"));
var embeddingOptions = new EmbeddingOptions();
builder.Configuration.GetSection("Embedding").Bind(embeddingOptions);
if (embeddingOptions.IsConfigured)
{
    var embeddingClient = new OpenAIClient(
            new ApiKeyCredential(embeddingOptions.ApiKey ?? "unused"),
            new OpenAIClientOptions { Endpoint = new Uri(embeddingOptions.Endpoint!) })
        .GetEmbeddingClient(embeddingOptions.Model!)
        .AsIEmbeddingGenerator();

    builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddingClient);
    Console.WriteLine($"Embedding model configured: {embeddingOptions.Model} @ {embeddingOptions.Endpoint}");
}
else
{
    Console.WriteLine("No embedding config found — using BM25-only search.");
    Console.WriteLine("Set Embedding:Endpoint and Embedding:Model to enable hybrid vector search.");
}

// Key-free description of the models above, written to the profile volume at startup so the
// introspection sidecar (which has no access to the LLM secret) can tell the agent what it runs on.
builder.Services.AddSingleton(LlmConfigSnapshot.Create(
    tierOptions,
    globalProvider,
    embeddingOptions,
    fixedTier: builder.Configuration["LLM:FixedTier"],
    agentVersion: typeof(Program).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
        .FirstOrDefault()?.InformationalVersion.Split('+')[0],
    llmConfigured: anyConfigured,
    now: DateTimeOffset.UtcNow) with
{
    // Bound here as well as by Configure<DecisionModelOptions> below; the config is env-only,
    // so both read the same values.
    DecisionModel = (builder.Configuration.GetSection("DecisionModel").Get<DecisionModelOptions>()
                     ?? new DecisionModelOptions()).ToSnapshot()
});
builder.Services.AddHostedService<LlmConfigSnapshotWriter>();

// Register memory tools as singleton — AIFunction instances are built once at construction
builder.Services.AddSingleton<MemoryTools>();
// Rules tools — requires WithRules() in the agent builder below
builder.Services.AddSingleton<RulesTools>();
// Tracks which memory IDs have been injected per session, enabling delta recall across topic shifts
builder.Services.AddSingleton<InjectedMemoryTracker>();
// Skill index tracker (SkillTools is created per-session in UserMessageHandler)
builder.Services.AddSingleton<SkillIndexTracker>();
builder.Services.AddSingleton<SkillRecallTracker>();
// Tool guides for memory and skill subsystems
builder.Services.AddSingleton<IToolSkillProvider, MemoryToolSkillProvider>();
builder.Services.AddSingleton<IToolSkillProvider, SkillToolSkillProvider>();
builder.Services.AddSingleton<IToolSkillProvider, PresentationsSkillProvider>();
// #872: authenticated browsing through Foragent's MCP tools.
builder.Services.AddSingleton<IToolSkillProvider, BrowserTaskSkillProvider>();

builder.Services.AddRockBotHost(agent =>
{
    agent.WithIdentity(agentName);
    agent.WithProfile();
    agent.WithRules();
    agent.WithMemory();
    agent.WithConversationMemory(opts => builder.Configuration.GetSection("ConversationMemory").Bind(opts));
    agent.WithConversationLog();
    agent.WithFeedback(opts => builder.Configuration.GetSection("Feedback").Bind(opts));
    agent.WithSkills();
    agent.WithKnowledgeGraph();
    agent.WithFailureClusterStore();
    agent.WithRepairTickets();
    agent.WithDreaming(opts => builder.Configuration.GetSection("Dream").Bind(opts));
    agent.WithMemoryAudit(opts => builder.Configuration.GetSection("MemoryAudit").Bind(opts));
    agent.AddToolHandler();
    // #685: convert_time, so cross-zone times use the DST rules of the date in question.
    agent.AddTimeTools();
    // #740: follow the user's timezone and coarse whereabouts. Registers nothing unless
    // UserLocation:OwnTracks:BaseUrl is set.
    agent.WithUserLocation(o => builder.Configuration.GetSection("UserLocation").Bind(o));
    // The proxy must outwait the bridge: the bridge caps a tool call at MaxTimeoutMs
    // (15 min) and answers with a timeout response of its own. If the proxy gave up
    // first the caller would see a transport failure instead of that response.
    //
    // Configurable because the response wait is also how long the agent blocks when the
    // bridge does not answer at all (process down, message lost) — a deployment with no
    // slow MCP servers will want that far below the 930s default.
    var mcpProxySection = builder.Configuration.GetSection("McpToolProxy");
    agent.AddMcpToolProxy(
        requestTimeout: TimeSpan.FromSeconds(
            mcpProxySection.GetValue("RequestTimeoutSeconds", 60)),
        responseTimeout: TimeSpan.FromSeconds(
            mcpProxySection.GetValue("ResponseTimeoutSeconds", 930)));
    agent.AddFileSystemTools(opts => builder.Configuration.GetSection("FileSystem").Bind(opts));
    agent.AddWebTools(opts =>
    {
        // render_screenshot reads and writes the same shared volume as the file tools.
        opts.SharedBasePath = builder.Configuration["FileSystem:BasePath"] ?? "/rockbot/shared";
        builder.Configuration.GetSection("WebTools").Bind(opts);
    });
    agent.AddSchedulingTools();
    agent.AddHeartbeatBootstrap(opts =>
        builder.Configuration.GetSection("HeartbeatPatrol").Bind(opts));
    agent.AddSubagents();
    agent.AddWorkers();
    agent.AddWisps(opts =>
        opts.SharedVolumePath = builder.Configuration["FileSystem:BasePath"] ?? "/rockbot/shared");
    var a2aBasePath = builder.Configuration["AgentProfile:BasePath"]
        ?? builder.Configuration["AgentProfile__BasePath"]
        ?? AppContext.BaseDirectory;
    agent.AddA2A(opts =>
    {
        opts.Card = new AgentCard
        {
            AgentName = agentName,
            Description = "Personal AI agent — accepts notifications and availability queries",
            Version = "1.0",
            Skills =
            [
                new AgentSkill { Id = "notify-user", Name = "Notify User",
                    Description = "Send a notification to the user" },
                new AgentSkill { Id = "query-availability", Name = "Query Availability",
                    Description = "Check if the user is available (free/busy)" },
                new AgentSkill { Id = "negotiate-meeting", Name = "Negotiate Meeting",
                    Description = "Multi-turn meeting negotiation — proposes available times and confirms when the caller selects one" }
            ]
        };
        opts.TrustStorePath = Path.Combine(a2aBasePath, "agent-trust.json");

        // Shared options — AddA2A registers A2AOptions first (AddSingleton);
        // AddA2ACaller uses TryAddSingleton so it reuses this instance.
        opts.DirectoryPersistencePath = Path.Combine(a2aBasePath, "known-agents.json");

        // Well-known agents loaded from a JSON file on the PVC so the list can be
        // updated without rebuilding the image.
        var wellKnownPath = Path.Combine(a2aBasePath, "well-known-agents.json");
        if (File.Exists(wellKnownPath))
        {
            try
            {
                var json = File.ReadAllText(wellKnownPath);
                var cards = System.Text.Json.JsonSerializer.Deserialize<List<AgentCard>>(json,
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (cards is { Count: > 0 })
                    opts.WellKnownAgents = cards;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[warn] Could not load well-known agents from {wellKnownPath}: {ex.Message}");
            }
        }
    });
    agent.Services.AddScoped<IAgentTaskHandler, RockBot.Agent.A2A.RockBotTaskHandler>();
    agent.AddA2ACaller();
    agent.AddServiceSearch();
    agent.HandleMessage<ScheduleFiredMessage, ScheduleHandler>();
    // #922: a fire the previous release published as ScheduledTaskMessage, still in flight at the upgrade.
    agent.AcceptMessageType<ScheduleFiredMessage>(ScheduleFiredMessage.LegacyMessageType);
    // #841: copies other sessions' results the user was shown into the session they reply in.
    agent.Services.AddSingleton<RelatedReplyImporter>();
    agent.HandleMessage<UserMessage, UserMessageHandler>();
    agent.HandleMessage<UserFeedback, UserFeedbackHandler>();
    agent.HandleMessage<McpQuestionAnswer, McpQuestionAnswerHandler>();
    agent.HandleMessage<McpTaskResult, McpTaskResultHandler>();
    // #871: calls the consequential-action gate holds back wait for the user's approval.
    agent.Services.AddSingleton(sp => new RockBot.Agent.ActionGate.PendingActionStore(
        Path.Combine(sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentProfileOptions>>().Value.BasePath, "action-gate", "pending.json"),
        sp.GetRequiredService<ILogger<RockBot.Agent.ActionGate.PendingActionStore>>(),
        sp.GetService<TimeProvider>()));
    agent.Services.AddSingleton(sp => new RockBot.Agent.ActionGate.PendingActionAuditLog(
        Path.Combine(sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentProfileOptions>>().Value.BasePath, ActionGateAudit.RelativePath),
        sp.GetService<ILogger<RockBot.Agent.ActionGate.PendingActionAuditLog>>(),
        sp.GetService<TimeProvider>()));
    // #880: the dream's log-retention pass keeps the audit bounded; it read nothing before the suggestion pass.
    agent.Services.AddSingleton<IPrunableLog>(sp => sp.GetRequiredService<RockBot.Agent.ActionGate.PendingActionAuditLog>());
    agent.Services.AddSingleton<RockBot.Agent.ActionGate.PendingActionExecutors>();
    // #896: user notifications. One publisher (dedupe, rate limit, quiet hours, routing, landing)
    // and the in-process ntfy sink; notify_user registers only when AgentHost:Notifications:Enabled.
    RockBot.Agent.Notifications.NotificationServiceCollectionExtensions.AddUserNotifications(agent.Services);
    // #881: push notifications for approvals from runs no user is watching; off by default.
    agent.Services.AddSingleton<RockBot.Agent.ActionGate.ApprovalPushService>();
    agent.Services.AddHostedService(sp => sp.GetRequiredService<RockBot.Agent.ActionGate.ApprovalPushService>());
    agent.Services.AddSingleton<RockBot.Agent.ActionGate.PendingActionService>();
    agent.Services.AddSingleton<IPendingActionQueue>(sp => sp.GetRequiredService<RockBot.Agent.ActionGate.PendingActionService>());
    agent.Services.AddHostedService(sp => sp.GetRequiredService<RockBot.Agent.ActionGate.PendingActionService>());
    agent.HandleMessage<PendingActionDecision, RockBot.Agent.ActionGate.PendingActionDecisionHandler>();
    agent.HandleMessage<PendingActionListRequest, RockBot.Agent.ActionGate.PendingActionListRequestHandler>();
    agent.HandleMessage<CancelSessionRequest, CancelSessionHandler>();
    agent.HandleMessage<ClearContextRequest, ClearContextHandler>();
    agent.HandleMessage<ConversationHistoryRequest, ConversationHistoryRequestHandler>();
    agent.HandleMessage<AgentInfoRequest, AgentInfoRequestHandler>();
    agent.HandleMessage<ActiveStatusRequest, ActiveStatusRequestHandler>();
    agent.HandleMessage<AgentIntrospectionRequest, AgentIntrospectionRequestHandler>();
    agent.WithSavedResponses(opts => builder.Configuration.GetSection("SavedResponses").Bind(opts));
    agent.HandleMessage<SaveResponseRequest, SaveResponseRequestHandler>();
    agent.HandleMessage<ListSavedResponsesRequest, ListSavedResponsesRequestHandler>();
    agent.HandleMessage<GetSavedResponseRequest, GetSavedResponseRequestHandler>();
    agent.HandleMessage<DeleteSavedResponseRequest, DeleteSavedResponseRequestHandler>();
    agent.HandleMessage<AttachmentUploadRequest, AttachmentUploadHandler>();
    agent.SubscribeTo($"{UserProxyTopics.UserMessage}.{agentName}");
    agent.SubscribeTo($"{UserProxyTopics.UserFeedback}.{agentName}");
    agent.SubscribeTo($"{UserProxyTopics.McpAnswer}.{agentName}");
    agent.SubscribeTo($"{UserProxyTopics.ActionDecision}.{agentName}");
    agent.SubscribeTo($"{McpTaskResult.TopicPrefix}.{agentName}");
    agent.SubscribeTo($"{UserProxyTopics.CancelSession}.{agentName}");
    agent.SubscribeTo($"{UserProxyTopics.ClearContext}.{agentName}");
    agent.SubscribeTo($"{UserProxyTopics.ConversationHistoryRequest}.{agentName}");
    agent.SubscribeTo($"{UserProxyTopics.AgentInfoRequest}.{agentName}");
    agent.SubscribeTo($"{UserProxyTopics.ActiveStatusRequest}.{agentName}");
    agent.SubscribeTo($"{UserProxyTopics.AgentIntrospectionRequest}.{agentName}");
    agent.SubscribeTo($"{UserProxyTopics.SaveResponseRequest}.{agentName}");
    agent.SubscribeTo($"{UserProxyTopics.ListSavedResponsesRequest}.{agentName}");
    agent.SubscribeTo($"{UserProxyTopics.GetSavedResponseRequest}.{agentName}");
    agent.SubscribeTo($"{UserProxyTopics.DeleteSavedResponseRequest}.{agentName}");
    agent.SubscribeTo($"{UserProxyTopics.AttachmentUploadRequest}.{agentName}");
});

// Bind AgentProfileOptions from the AgentProfile config section so AgentProfile__BasePath
// (set in the k8s ConfigMap) overrides the default "agent" relative path → /data/agent (PVC).
builder.Services.Configure<AgentProfileOptions>(builder.Configuration.GetSection("AgentProfile"));

// Allow MaxToolIterations and other AgentHostOptions to be overridden via appsettings.json or env vars.
builder.Services.Configure<AgentHostOptions>(builder.Configuration.GetSection("AgentHost"));

// Shared decision model (Microsoft-Decision-1) — e.g. DecisionModel__Endpoint, DecisionModel__ApiKey,
// DecisionModel__Deployment, DecisionModel__Uses__Correction__Enabled=false. Off until configured.
builder.Services.Configure<DecisionModelOptions>(builder.Configuration.GetSection("DecisionModel"));

// Working memory — e.g. WorkingMemory__SnapshotStaleAfter=08:00:00 or
// WorkingMemory__SnapshotKeyPrefixes__0=shared/patrol/ (issue #668). Composes with the
// defaults registered by WithMemory(); unset keys keep their defaults.
builder.Services.Configure<WorkingMemoryOptions>(builder.Configuration.GetSection("WorkingMemory"));

// LLM pricing — loaded from a JSON file on the agent PVC so prices can be refreshed
// without rebuilding the image. LlmPricing__ConfigPath in the ConfigMap overrides the default.
builder.Services.Configure<LlmPricingOptions>(builder.Configuration.GetSection("LlmPricing"));

// #846: schedule run costs — the cost guard's multiplier and the dream's tier-ceiling thresholds.
builder.Services.Configure<ScheduleCostOptions>(builder.Configuration.GetSection("ScheduleCost"));

// Shared attachments storage — the filesystem facade over ${ROCKBOT_SHARED_PATH}/attachments.
// Used by the attach_image reply tool to validate model-named files before referencing them.
// McpBridgeService keeps its own Lazy instance; this registration limits blast radius.
builder.Services.AddSingleton<RockBot.Agent.McpBridge.Attachments.IAttachmentStorage,
    RockBot.Agent.McpBridge.Attachments.AttachmentStorage>();

// Inbound attachments — the single validate-and-write door for files a person sends, shared by
// the bus handler and the HTTP endpoint so the two transports cannot drift apart.
builder.Services.AddSingleton<InboundAttachmentService>();

// HTTP upload endpoint. Preferred over the bus for anything screenshot-sized: RabbitMQ holds
// message bodies in memory until they are acked, and a file being moved to a volume the agent
// already mounts is not a message. Clients without a route to it fall back to the bus.
var attachmentUploadOptions = new AttachmentUploadEndpointOptions();
builder.Configuration.GetSection("AttachmentUpload").Bind(attachmentUploadOptions);
builder.Services.AddSingleton(attachmentUploadOptions);
builder.Services.AddHostedService<AttachmentUploadEndpoint>();

// #795: clears user interfaces still showing subagents or workers from before a restart.
builder.Services.AddHostedService<ActiveWorkStartupAnnouncer>();

// MCP bridge (replaces external RockBot.Tools.Mcp.Bridge process)
var mcpBridgeSection = builder.Configuration.GetSection("McpBridge");
builder.Services.Configure<McpBridgeOptions>(mcpBridgeSection);
// The model-facing tool surface reads the same section: McpBridge:WrapperMode selects typed wrappers.
builder.Services.Configure<RockBot.Tools.Mcp.McpToolSurfaceOptions>(mcpBridgeSection);
// ConfigurationBinder cannot bind the elicitation defaults dictionary; read it explicitly.
builder.Services.PostConfigure<McpBridgeOptions>(options =>
    (options.DefaultElicitation ??= new()).Defaults = McpBridgeOptions.ReadElicitationDefaults(mcpBridgeSection));
builder.Services.AddSingleton(new McpArgGuardRegistration(
    PathPrefixArgGuard.HandlerName, new PathPrefixArgGuard()));
builder.Services.AddSingleton<IMcpArgGuardRegistry, McpArgGuardRegistry>();

// Answers the questions MCP servers ask mid-tool-call (elicitation/create). Registered as an
// interface so a deployment that can reach a person inside a tool-call timeout can swap in a
// responder that asks them instead of answering from the call's own arguments. Also registered
// under its key so a server's `elicitation.responder` can name it; other responders are added as
// keyed services and chosen per server the same way.
builder.Services.AddSingleton<RockBot.Tools.Mcp.Elicitation.LlmElicitationResponder>();
builder.Services.AddSingleton<RockBot.Tools.Mcp.Elicitation.IMcpElicitationResponder>(
    sp => sp.GetRequiredService<RockBot.Tools.Mcp.Elicitation.LlmElicitationResponder>());
builder.Services.AddKeyedSingleton<RockBot.Tools.Mcp.Elicitation.IMcpElicitationResponder>(
    RockBot.Tools.Mcp.Elicitation.LlmElicitationResponder.Key,
    (sp, _) => sp.GetRequiredService<RockBot.Tools.Mcp.Elicitation.LlmElicitationResponder>());
// Opt-in per server ("responder": "conversation"): answers from the calling conversation, for
// questions the call's own arguments cannot settle. Never the default.
builder.Services.AddKeyedSingleton<RockBot.Tools.Mcp.Elicitation.IMcpElicitationResponder,
    ConversationElicitationResponder>(ConversationElicitationResponder.Key);

// Background MCP tasks (servers with "tasks": true): the bridge's registry of running tasks, shared
// with the awaiter that lets a subagent wait for its own tasks before it reports, as it does for A2A.
builder.Services.AddSingleton<RockBot.Agent.McpBridge.Tasks.McpTaskRegistry>();
builder.Services.AddSingleton<ISessionA2AAwaiter, RockBot.Agent.McpBridge.Tasks.McpTaskSessionAwaiter>();

// A singleton as well as the hosted service, so introspection (#834) can read its server states.
builder.Services.AddSingleton<McpBridgeService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<McpBridgeService>());

// Remote script runner — delegates script execution to the Script Manager pod via RabbitMQ
builder.Services.AddRemoteScriptRunner("RockBot");

// Observation framework — registers core services (state store, extractor,
// evaluator, pipeline phases, coordinator) plus the default theory-of-self
// and theory-of-user targets. The dream cycle's RunObservationPassAsync
// drives the pipeline once per dream when DreamOptions.ObservationEnabled
// is true. Markdown copies are written under {profile}/observation/ for
// inspection; promoted theories are also published as long-term memory
// entries (category="observation/theory/{name}") so SearchMemory finds them.
{
    var profileBasePath = builder.Configuration["AgentProfile:BasePath"]
        ?? builder.Configuration["AgentProfile__BasePath"]
        ?? "agent";
    var resolvedProfileBasePath = Path.IsPathRooted(profileBasePath)
        ? profileBasePath
        : Path.Combine(AppContext.BaseDirectory, profileBasePath);

    // The observation/theory pipeline clusters proposed observations by vector
    // similarity, so it hard-requires an IEmbeddingGenerator. Register it only
    // when embeddings are configured; otherwise DreamService's optional
    // coordinator stays null and the observation pass is skipped — keeping the
    // BM25-only path startable, as documented.
    if (embeddingOptions.IsConfigured)
    {
        builder.Services.AddRockBotObservation();
        builder.Services.AddDefaultObservationTargets(resolvedProfileBasePath);
    }
    else
    {
        Console.WriteLine("No embedding config — observation/theory dream pass disabled (BM25-only mode).");
    }
}

var app = builder.Build();

if (legacyConfigWarnings.Count > 0)
{
    var configLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("RockBot.Agent.Configuration");
    foreach (var warning in legacyConfigWarnings)
        configLogger.LogWarning("{Warning}", warning);
}

// Wire the deferred behavior provider for the per-model prompt wrappers (#730).
modelBehaviorProvider = app.Services.GetService<IModelBehaviorProvider>();

// Wire the deferred service provider for Copilot session event bridge.
(copilotSessionEvents as CopilotSessionEventsBridge)?.SetServiceProvider(app.Services);

await app.RunAsync();
