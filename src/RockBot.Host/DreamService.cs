using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cronos;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RockBot.Messaging;
using RockBot.Tools;

namespace RockBot.Host;

/// <summary>
/// Periodic background service that consolidates the agent's long-term memory corpus —
/// finding duplicates, merging them into better entries, refining categories, and pruning noise.
/// </summary>
internal sealed partial class DreamService : IHostedService, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly ILongTermMemory _memory;
    private readonly ISkillStore? _skillStore;
    private readonly IFeedbackStore? _feedbackStore;
    private readonly ISkillUsageStore? _skillUsageStore;
    private readonly IConversationLog? _conversationLog;
    private readonly TierRoutingLogger? _tierRoutingLogger;
    private readonly IDlqSampler? _dlqSampler;
    private readonly IToolCallLog? _toolCallLog;
    private readonly IWispExecutionLog? _wispExecutionLog;
    private readonly IMcpSkillSurface? _mcpSkillSurface;
    private readonly IMcpToolDirectory? _mcpToolDirectory;
    private readonly IKnowledgeGraph? _knowledgeGraph;
    private readonly IWorkingMemory? _workingMemory;
    private readonly ILlmClient _llmClient;
    private readonly TieredChatClientRegistry? _tieredRegistry;
    private readonly IAgentWorkSerializer _workSerializer;
    private readonly IUserActivityMonitor _userActivityMonitor;
    private readonly AgentClock _clock;
    private readonly DreamOptions _options;
    private readonly AgentProfileOptions _profileOptions;
    private readonly ILogger<DreamService> _logger;
    private readonly RockBot.Observation.IObservationPipelineCoordinator? _observationCoordinator;
    private readonly ConversationLogTranscriptAdapter? _observationTranscriptAdapter;
    private readonly IMemoryContradictionDetector? _contradictionDetector;
    private readonly IFailureClusterStore? _failureClusterStore;
    private readonly ISkillResourceUsageStore? _skillResourceUsageStore;
    private readonly IRepairTicketStore? _repairTicketStore;
    private readonly IReadOnlyDictionary<RepairTarget, IRepairTargetApplier>? _repairAppliers;
    private readonly IRepairTicketVerifier? _repairTicketVerifier;
    private readonly RepairTicketOptions? _repairOptions;
    private readonly IReadOnlyList<IToolSkillProvider> _toolSkillProviders;
    private readonly IReadOnlyList<IPrunableLog> _prunableLogs;
    private readonly IMemoryDeduplicator? _memoryDeduplicator;

    // Presence of this file stops consolidation. Resolved once: the audit writes it, and the
    // path must not move underneath a running dream cycle.
    private readonly string _consolidationPausePath;
    private Timer? _timer;
    private CronExpression? _cron;
    private string? _dreamDirective;
    private string? _skillDreamDirective;
    private string? _skillOptimizeDirective;
    private string? _prefDreamDirective;
    private string? _skillGapDirective;
    private string? _memoryMiningDirective;
    private string? _castVoiceDirective;
    private string? _episodeDirective;
    private string? _tierRoutingDirective;
    private string? _sequenceSkillDirective;
    private string? _entityExtractionDirective;
    private string? _graphConsolidationDirective;
    private MergeCoverageVocabulary _mergeVocabulary = MergeCoverageVocabulary.Default;
    private string? _dlqDirective;
    private string? _identityDirective;
    private string? _wispFailureDirective;
    private string? _mcpSkillRefreshDirective;
    private string? _wispSuccessDirective;
    private string? _toolSuccessLearningDirective;
    private string? _contradictionSweepDirective;
    private string? _repairTicketCreationDirective;
    private IReadOnlyList<LlmPricingRow>? _pricingRows;
    private DreamPassLedger? _passLedger;
    private readonly IScheduledTaskStore? _scheduledTaskStore;
    private readonly ScheduledTaskRunCosts? _scheduledTaskRunCosts;
    private readonly ScheduledTaskCostOptions _scheduledTaskCostOptions;
    private int _contentionRetries;

    // Fires at StopAsync so an in-flight cycle unwinds through its existing
    // OperationCanceledException path instead of running on into a disposed host.
    private readonly CancellationTokenSource _stopping = new();

    // The timer callback's task, kept (rather than discarded) so StopAsync can wait
    // on a cycle that is already running. Guarded by _cycleLock.
    private readonly object _cycleLock = new();
    private Task _cycleTask = Task.CompletedTask;

    public DreamService(
        ILongTermMemory memory,
        IEnumerable<ISkillStore> skillStores,
        ILlmClient llmClient,
        IAgentWorkSerializer workSerializer,
        IUserActivityMonitor userActivityMonitor,
        AgentClock clock,
        IOptions<DreamOptions> options,
        IOptions<AgentProfileOptions> profileOptions,
        ILogger<DreamService> logger,
        IFeedbackStore? feedbackStore = null,
        ISkillUsageStore? skillUsageStore = null,
        IConversationLog? conversationLog = null,
        TierRoutingLogger? tierRoutingLogger = null,
        IDlqSampler? dlqSampler = null,
        IToolCallLog? toolCallLog = null,
        IKnowledgeGraph? knowledgeGraph = null,
        IWispExecutionLog? wispExecutionLog = null,
        IWorkingMemory? workingMemory = null,
        RockBot.Observation.IObservationPipelineCoordinator? observationCoordinator = null,
        ConversationLogTranscriptAdapter? observationTranscriptAdapter = null,
        IMemoryContradictionDetector? contradictionDetector = null,
        IFailureClusterStore? failureClusterStore = null,
        ISkillResourceUsageStore? skillResourceUsageStore = null,
        IRepairTicketStore? repairTicketStore = null,
        IEnumerable<IRepairTargetApplier>? repairAppliers = null,
        IRepairTicketVerifier? repairTicketVerifier = null,
        IOptions<RepairTicketOptions>? repairOptions = null,
        IEnumerable<IToolSkillProvider>? toolSkillProviders = null,
        TieredChatClientRegistry? tieredRegistry = null,
        IEnumerable<IPrunableLog>? prunableLogs = null,
        IMemoryDeduplicator? memoryDeduplicator = null,
        IOptions<MemoryAuditOptions>? memoryAuditOptions = null,
        IMcpSkillSurface? mcpSkillSurface = null,
        IMcpToolDirectory? mcpToolDirectory = null,
        IScheduledTaskStore? scheduledTaskStore = null,
        ScheduledTaskRunCosts? scheduledTaskRunCosts = null,
        IOptions<ScheduledTaskCostOptions>? scheduledTaskCostOptions = null,
        ISavedWispRunner? savedWispRunner = null,
        ISavedResponseStore? savedResponseStore = null,
        IActionRuleSource? actionRuleSource = null,
        ActionRuleSuggestionStore? actionRuleSuggestionStore = null,
        IMessagePublisher? publisher = null,
        AgentIdentity? agentIdentity = null,
        IConversationMemory? conversationMemory = null)
    {
        _actionRuleSource = actionRuleSource;
        _actionRuleSuggestionStore = actionRuleSuggestionStore;
        _publisher = publisher;
        _agentIdentity = agentIdentity;
        _conversationMemory = conversationMemory;
        _savedWispRunner = savedWispRunner;
        _savedResponseStore = savedResponseStore;
        _scheduledTaskStore = scheduledTaskStore;
        _scheduledTaskRunCosts = scheduledTaskRunCosts;
        _scheduledTaskCostOptions = scheduledTaskCostOptions?.Value ?? new ScheduledTaskCostOptions();
        _memory = memory;
        _skillStore = skillStores.FirstOrDefault();
        _feedbackStore = feedbackStore;
        _skillUsageStore = skillUsageStore;
        _conversationLog = conversationLog;
        _tierRoutingLogger = tierRoutingLogger;
        _dlqSampler = dlqSampler;
        _toolCallLog = toolCallLog;
        _knowledgeGraph = knowledgeGraph;
        _wispExecutionLog = wispExecutionLog;
        _workingMemory = workingMemory;
        _llmClient = llmClient;
        _tieredRegistry = tieredRegistry;
        _workSerializer = workSerializer;
        _userActivityMonitor = userActivityMonitor;
        _clock = clock;
        _options = options.Value;
        _profileOptions = profileOptions.Value;
        _logger = logger;
        _observationCoordinator = observationCoordinator;
        _observationTranscriptAdapter = observationTranscriptAdapter;
        _contradictionDetector = contradictionDetector;
        _failureClusterStore = failureClusterStore;
        _skillResourceUsageStore = skillResourceUsageStore;
        _repairTicketStore = repairTicketStore;
        _repairTicketVerifier = repairTicketVerifier;
        _repairOptions = repairOptions?.Value;
        if (repairAppliers is not null)
        {
            var map = new Dictionary<RepairTarget, IRepairTargetApplier>();
            foreach (var applier in repairAppliers)
                map[applier.Target] = applier;
            _repairAppliers = map;
        }
        _toolSkillProviders = toolSkillProviders?.ToList() ?? (IReadOnlyList<IToolSkillProvider>)Array.Empty<IToolSkillProvider>();
        _prunableLogs = prunableLogs?.ToList() ?? (IReadOnlyList<IPrunableLog>)Array.Empty<IPrunableLog>();
        _memoryDeduplicator = memoryDeduplicator;
        _mcpSkillSurface = mcpSkillSurface;
        _mcpToolDirectory = mcpToolDirectory;
        _consolidationPausePath = ResolvePath(
            Path.Combine(
                (memoryAuditOptions?.Value.BasePath ?? MemoryAuditFiles.DefaultBasePath),
                MemoryAuditFiles.ConsolidationPausedFile),
            _profileOptions.BasePath);
    }

    /// <summary>
    /// Saves through the deduplicator when one is registered, so a mined fact the corpus already
    /// holds reinforces that entry instead of adding a near-copy for the next consolidation pass
    /// to merge away.
    /// </summary>
    /// <remarks>
    /// Only the passes that mint genuinely new facts route through here. Merges, identity
    /// reflection and consolidation writes carry their own ids and provenance and must land
    /// exactly as written.
    /// </remarks>
    private async Task<MemorySaveOutcome> SaveOrReinforceAsync(MemoryEntry entry, CancellationToken ct)
    {
        if (_memoryDeduplicator is not null)
            return await _memoryDeduplicator.SaveOrReinforceAsync(entry, ct);

        await _memory.SaveAsync(entry, ct);
        return new MemorySaveOutcome(MemorySaveAction.Created, entry.Id);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("DreamService: dreaming is disabled; skipping timer setup");
            return Task.CompletedTask;
        }

        LoadDirectives(initialLoad: true);
        WarnIfRuleSuggestionWindowOutlivesTheAudit();

        try
        {
            _cron = CronExpression.Parse(_options.CronSchedule,
                _options.CronSchedule.Split(' ').Length == 6
                    ? CronFormat.IncludeSeconds
                    : CronFormat.Standard);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "DreamService: invalid cron expression '{Cron}'; dreaming disabled",
                _options.CronSchedule);
            return Task.CompletedTask;
        }

        _timer = new Timer(
            state =>
            {
                // Keep the task so StopAsync can wait for a cycle already in flight.
                // OnTimerTickAsync never throws, so this is not an unobserved fault.
                lock (_cycleLock)
                    _cycleTask = OnTimerTickAsync();
            },
            null,
            _options.InitialDelay,
            Timeout.InfiniteTimeSpan);

        _logger.LogInformation(
            "DreamService: scheduled — first cycle in {InitialDelay}, then on cron '{Cron}'",
            _options.InitialDelay, _options.CronSchedule);

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Disarm first so no new cycle starts while we are waiting for the current one.
        try
        {
            _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Already torn down; nothing left to disarm.
        }

        _stopping.Cancel();

        Task cycle;
        lock (_cycleLock)
            cycle = _cycleTask;

        if (cycle.IsCompleted)
            return;

        _logger.LogInformation("DreamService: waiting for the in-flight dream cycle to unwind");

        try
        {
            // Bounded by the host's shutdown token so a pass that ignores its own
            // cancellation cannot hang shutdown indefinitely.
            await cycle.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning(
                "DreamService: dream cycle did not finish within the shutdown timeout; abandoning the wait");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "DreamService: dream cycle faulted during shutdown");
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();

        Task cycle;
        lock (_cycleLock)
            cycle = _cycleTask;

        // A cycle that outran the shutdown timeout still holds _stopping.Token.
        // Leaking the CTS is cheaper than handing that cycle a disposed one.
        if (cycle.IsCompleted)
            _stopping.Dispose();
    }

    /// <summary>
    /// Re-reads every dream-pass directive file from disk into the in-memory fields.
    /// Called once at StartAsync and again at the top of every dream cycle so live edits
    /// to /data/agent/*-dream.md, skill-optimize.md, etc. take effect without a pod
    /// restart. The cost is ~18 small file reads per cycle (negligible).
    /// </summary>
    /// <param name="initialLoad">
    /// True on first load from <see cref="StartAsync"/>; false on per-cycle reload.
    /// Only used to choose between an Information ("loading") and Debug ("reloading") log line
    /// — per-file load messages are always Debug so the per-cycle reload does not spam logs.
    /// </param>
    private void LoadDirectives(bool initialLoad)
    {
        // Once per cycle (every 12h) — keep at Information so the per-cycle reload
        // is visible in default logs without elevating the namespace to Debug.
        _logger.LogInformation(
            "DreamService: {Mode} dream directives from disk",
            initialLoad ? "loading" : "reloading");

        // Load shared memory rules (if present) to prepend to the dream directive
        var memoryRulesPath = ResolvePath("memory-rules.md", _profileOptions.BasePath);
        var memoryRules = File.Exists(memoryRulesPath) ? File.ReadAllText(memoryRulesPath) : string.Empty;
        if (!string.IsNullOrEmpty(memoryRules))
            _logger.LogDebug("DreamService: loaded memory-rules from {Path}", memoryRulesPath);

        // Merge-coverage vocabulary. Deployment-specific by nature: an operational assistant and
        // a storytelling agent disagree about which capitalized words are ordinary language, and
        // getting it wrong in the storytelling direction strips coverage from character names.
        var vocabularyPath = ResolvePath(_options.MergeCoverageVocabularyPath, _profileOptions.BasePath);
        _mergeVocabulary = MergeCoverageVocabularyFile.Load(vocabularyPath, _logger);

        var directivePath = ResolvePath(_options.DirectivePath, _profileOptions.BasePath);
        var dreamDirective = File.Exists(directivePath)
            ? File.ReadAllText(directivePath)
            : BuiltInDirective;
        if (!File.Exists(directivePath))
            _logger.LogWarning("DreamService: dream directive not found at {Path}; using built-in fallback", directivePath);
        else
            _logger.LogDebug("DreamService: loaded dream directive from {Path}", directivePath);

        _dreamDirective = string.IsNullOrEmpty(memoryRules)
            ? dreamDirective
            : memoryRules + "\n\n---\n\n" + dreamDirective;

        if (_skillStore is not null)
        {
            var skillDirectivePath = ResolvePath(_options.SkillDirectivePath, _profileOptions.BasePath);
            _skillDreamDirective = File.Exists(skillDirectivePath)
                ? File.ReadAllText(skillDirectivePath)
                : BuiltInSkillDirective;
            if (!File.Exists(skillDirectivePath))
                _logger.LogWarning("DreamService: skill directive not found at {Path}; using built-in fallback", skillDirectivePath);
            else
                _logger.LogDebug("DreamService: loaded skill directive from {Path}", skillDirectivePath);

            var skillOptimizeDirectivePath = ResolvePath(_options.SkillOptimizeDirectivePath, _profileOptions.BasePath);
            _skillOptimizeDirective = File.Exists(skillOptimizeDirectivePath)
                ? File.ReadAllText(skillOptimizeDirectivePath)
                : BuiltInSkillOptimizeDirective;
            if (!File.Exists(skillOptimizeDirectivePath))
                _logger.LogWarning("DreamService: skill optimize directive not found at {Path}; using built-in fallback", skillOptimizeDirectivePath);
            else
                _logger.LogDebug("DreamService: loaded skill optimize directive from {Path}", skillOptimizeDirectivePath);
        }

        if (_conversationLog is not null)
        {
            var prefDirectivePath = ResolvePath(_options.PreferenceDirectivePath, _profileOptions.BasePath);
            _prefDreamDirective = File.Exists(prefDirectivePath)
                ? File.ReadAllText(prefDirectivePath)
                : BuiltInPrefDirective;
            if (!File.Exists(prefDirectivePath))
                _logger.LogWarning("DreamService: pref directive not found at {Path}; using built-in fallback", prefDirectivePath);
            else
                _logger.LogDebug("DreamService: loaded pref directive from {Path}", prefDirectivePath);
        }

        if (_conversationLog is not null)
        {
            var memoryMiningDirectivePath = ResolvePath(_options.MemoryMiningDirectivePath, _profileOptions.BasePath);
            _memoryMiningDirective = File.Exists(memoryMiningDirectivePath)
                ? File.ReadAllText(memoryMiningDirectivePath)
                : null;
            if (!File.Exists(memoryMiningDirectivePath))
                _logger.LogDebug("DreamService: memory mining directive not found at {Path}; using built-in", memoryMiningDirectivePath);
            else
                _logger.LogDebug("DreamService: loaded memory mining directive from {Path}", memoryMiningDirectivePath);

            var castVoiceDirectivePath = ResolvePath(_options.CastVoiceDirectivePath, _profileOptions.BasePath);
            _castVoiceDirective = File.Exists(castVoiceDirectivePath)
                ? File.ReadAllText(castVoiceDirectivePath)
                : null;

            var episodeDirectivePath = ResolvePath(_options.EpisodeDirectivePath, _profileOptions.BasePath);
            _episodeDirective = File.Exists(episodeDirectivePath)
                ? File.ReadAllText(episodeDirectivePath)
                : null;
            if (!File.Exists(episodeDirectivePath))
                _logger.LogDebug("DreamService: episode directive not found at {Path}; using built-in", episodeDirectivePath);
            else
                _logger.LogDebug("DreamService: loaded episode directive from {Path}", episodeDirectivePath);
        }

        if (_knowledgeGraph is not null)
        {
            var entityDirectivePath = ResolvePath(_options.EntityExtractionDirectivePath, _profileOptions.BasePath);
            _entityExtractionDirective = File.Exists(entityDirectivePath)
                ? File.ReadAllText(entityDirectivePath)
                : null;
            if (!File.Exists(entityDirectivePath))
                _logger.LogDebug("DreamService: entity extraction directive not found at {Path}; using built-in", entityDirectivePath);
            else
                _logger.LogDebug("DreamService: loaded entity extraction directive from {Path}", entityDirectivePath);

            var graphConsolidationPath = ResolvePath(_options.GraphConsolidationDirectivePath, _profileOptions.BasePath);
            _graphConsolidationDirective = File.Exists(graphConsolidationPath)
                ? File.ReadAllText(graphConsolidationPath)
                : null;
            if (!File.Exists(graphConsolidationPath))
                _logger.LogDebug("DreamService: graph consolidation directive not found at {Path}; using built-in", graphConsolidationPath);
            else
                _logger.LogDebug("DreamService: loaded graph consolidation directive from {Path}", graphConsolidationPath);
        }

        if (_skillStore is not null && _conversationLog is not null)
        {
            var skillGapDirectivePath = ResolvePath(_options.SkillGapDirectivePath, _profileOptions.BasePath);
            _skillGapDirective = File.Exists(skillGapDirectivePath)
                ? File.ReadAllText(skillGapDirectivePath)
                : BuiltInSkillGapDirective;
            if (!File.Exists(skillGapDirectivePath))
                _logger.LogWarning("DreamService: skill gap directive not found at {Path}; using built-in fallback", skillGapDirectivePath);
            else
                _logger.LogDebug("DreamService: loaded skill gap directive from {Path}", skillGapDirectivePath);
        }

        if (_options.TierRoutingReviewEnabled)
        {
            var tierRoutingDirectivePath = ResolvePath(_options.TierRoutingDirectivePath, _profileOptions.BasePath);
            _tierRoutingDirective = File.Exists(tierRoutingDirectivePath)
                ? File.ReadAllText(tierRoutingDirectivePath)
                : null;
            if (!File.Exists(tierRoutingDirectivePath))
                _logger.LogDebug("DreamService: tier routing directive not found at {Path}; using built-in", tierRoutingDirectivePath);
            else
                _logger.LogDebug("DreamService: loaded tier routing directive from {Path}", tierRoutingDirectivePath);

            // Load the pricing table so the routing analyzer can compute USD cost.
            // Optional — if the file is missing or malformed, the analyzer returns null
            // cost fields and the LLM proceeds without that signal. Reloaded on every
            // LoadDirectives call so operator edits to llm-pricing.json take effect at
            // the next dream cycle without restarting the agent.
            var pricingPath = ResolvePath("llm-pricing.json", _profileOptions.BasePath);
            if (File.Exists(pricingPath))
            {
                try
                {
                    var pricingJson = File.ReadAllText(pricingPath);
                    // Same cache-read fallback as LlmCostEstimator: an older PVC file without
                    // cachedInputPerM still gets the built-in discount (#845).
                    _pricingRows = JsonSerializer.Deserialize<List<LlmPricingRow>>(pricingJson, JsonOptions)?
                        .Select(r => r with
                        {
                            CachedInputPerM = r.CachedInputPerM
                                ?? (LlmCostEstimator.CachedRateOrBuiltIn(r.Prefix, (double)r.InputPerM, null) is { } c
                                    ? (decimal)c : null),
                        })
                        .ToList();
                    if (initialLoad)
                        _logger.LogInformation(
                            "DreamService: loaded {Count} pricing rows from {Path}",
                            _pricingRows?.Count ?? 0, pricingPath);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "DreamService: failed to parse pricing file {Path}; cost analysis will be skipped", pricingPath);
                }
            }
        }

        if (_options.SequenceSkillDetectionEnabled && _toolCallLog is not null && _skillStore is not null)
        {
            var sequenceSkillDirectivePath = ResolvePath(_options.SequenceSkillDirectivePath, _profileOptions.BasePath);
            _sequenceSkillDirective = File.Exists(sequenceSkillDirectivePath)
                ? File.ReadAllText(sequenceSkillDirectivePath)
                : null;
            if (!File.Exists(sequenceSkillDirectivePath))
                _logger.LogDebug("DreamService: sequence skill directive not found at {Path}; using built-in", sequenceSkillDirectivePath);
            else
                _logger.LogDebug("DreamService: loaded sequence skill directive from {Path}", sequenceSkillDirectivePath);
        }

        if (_options.DlqReviewEnabled && _dlqSampler is not null)
        {
            var dlqDirectivePath = ResolvePath(_options.DlqDirectivePath, _profileOptions.BasePath);
            _dlqDirective = File.Exists(dlqDirectivePath)
                ? File.ReadAllText(dlqDirectivePath)
                : null;
            if (!File.Exists(dlqDirectivePath))
                _logger.LogDebug("DreamService: DLQ directive not found at {Path}; using built-in", dlqDirectivePath);
            else
                _logger.LogDebug("DreamService: loaded DLQ directive from {Path}", dlqDirectivePath);
        }

        if (_options.IdentityReflectionEnabled)
        {
            var identityDirectivePath = ResolvePath(_options.IdentityDirectivePath, _profileOptions.BasePath);
            _identityDirective = File.Exists(identityDirectivePath)
                ? File.ReadAllText(identityDirectivePath)
                : null;
            if (!File.Exists(identityDirectivePath))
                _logger.LogDebug("DreamService: identity directive not found at {Path}; using built-in", identityDirectivePath);
            else
                _logger.LogDebug("DreamService: loaded identity directive from {Path}", identityDirectivePath);
        }

        if (_options.WispFailureAnalysisEnabled && _wispExecutionLog is not null && _skillStore is not null)
        {
            var wispDirectivePath = ResolvePath(_options.WispFailureDirectivePath, _profileOptions.BasePath);
            _wispFailureDirective = File.Exists(wispDirectivePath)
                ? File.ReadAllText(wispDirectivePath)
                : null;
            if (!File.Exists(wispDirectivePath))
                _logger.LogDebug("DreamService: wisp failure directive not found at {Path}; using built-in", wispDirectivePath);
            else
                _logger.LogDebug("DreamService: loaded wisp failure directive from {Path}", wispDirectivePath);
        }

        if (_options.McpSkillRefreshEnabled && _mcpSkillSurface is not null && _skillStore is not null)
        {
            var refreshDirectivePath = ResolvePath(_options.McpSkillRefreshDirectivePath, _profileOptions.BasePath);
            _mcpSkillRefreshDirective = File.Exists(refreshDirectivePath)
                ? File.ReadAllText(refreshDirectivePath)
                : null;
            if (_mcpSkillRefreshDirective is null)
                _logger.LogDebug("DreamService: mcp skill refresh directive not found at {Path}; using built-in", refreshDirectivePath);
            else
                _logger.LogDebug("DreamService: loaded mcp skill refresh directive from {Path}", refreshDirectivePath);
        }

        if (_options.WispSuccessAnalysisEnabled && _wispExecutionLog is not null && _skillStore is not null)
        {
            var wispSuccessPath = ResolvePath(_options.WispSuccessDirectivePath, _profileOptions.BasePath);
            _wispSuccessDirective = File.Exists(wispSuccessPath)
                ? File.ReadAllText(wispSuccessPath)
                : null;
            if (!File.Exists(wispSuccessPath))
                _logger.LogDebug("DreamService: wisp success directive not found at {Path}; using built-in", wispSuccessPath);
            else
                _logger.LogDebug("DreamService: loaded wisp success directive from {Path}", wispSuccessPath);
        }

        LoadScheduledTaskEfficiencyDirective();
        LoadTaskDomainRulesDirective();

        if (_options.ToolSuccessLearningEnabled && _toolCallLog is not null)
        {
            var path = ResolvePath(_options.ToolSuccessLearningDirectivePath, _profileOptions.BasePath);
            _toolSuccessLearningDirective = File.Exists(path)
                ? File.ReadAllText(path)
                : null;
            if (!File.Exists(path))
                _logger.LogDebug("DreamService: tool-success-learning directive not found at {Path}; using built-in", path);
            else
                _logger.LogDebug("DreamService: loaded tool-success-learning directive from {Path}", path);
        }

        if (_options.ContradictionSweepEnabled)
        {
            var path = ResolvePath(_options.ContradictionSweepDirectivePath, _profileOptions.BasePath);
            _contradictionSweepDirective = File.Exists(path)
                ? File.ReadAllText(path)
                : null;
            if (!File.Exists(path))
                _logger.LogDebug("DreamService: contradiction sweep directive not found at {Path}; using built-in", path);
            else
                _logger.LogDebug("DreamService: loaded contradiction sweep directive from {Path}", path);
        }

        if (RepairLoopEnabled)
        {
            var path = ResolvePath(_repairOptions!.CreationDirectivePath, _profileOptions.BasePath);
            _repairTicketCreationDirective = File.Exists(path)
                ? File.ReadAllText(path)
                : null;
            if (!File.Exists(path))
                _logger.LogDebug("DreamService: repair-ticket creation directive not found at {Path}; using built-in", path);
            else
                _logger.LogDebug("DreamService: loaded repair-ticket creation directive from {Path}", path);
        }
    }

    /// <summary>How a cycle ended, which decides whether the next timer is a retry or the cron.</summary>
    internal enum DreamCycleOutcome
    {
        /// <summary>The cycle ran to completion, or failed in a way retrying will not help.</summary>
        Finished,

        /// <summary>Another piece of agent work held the slot, or took it back mid-cycle.</summary>
        Deferred,
    }

    private async Task OnTimerTickAsync()
    {
        // Nothing observes this task except StopAsync, so anything that escapes here
        // would surface as an unhandled exception on the timer thread.
        try
        {
            var outcome = await DreamAsync();

            if (outcome == DreamCycleOutcome.Deferred && TryArmContentionRetry())
                return;

            _contentionRetries = 0;
            ArmNextCronTimer();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "DreamService: dream timer tick failed");
        }
    }

    /// <summary>
    /// Delay before contention retry number <paramref name="attempt"/> (0-based), growing
    /// geometrically and capped. Computed in double space and clamped so a large attempt count or
    /// an operator-supplied multiplier cannot overflow the <see cref="TimeSpan"/>.
    /// </summary>
    internal static TimeSpan ComputeContentionRetryDelay(
        int attempt, TimeSpan initial, double multiplier, TimeSpan max)
    {
        if (initial <= TimeSpan.Zero) return TimeSpan.Zero;
        if (max < initial) max = initial;
        if (attempt <= 0 || multiplier <= 1.0) return initial;

        var scaled = initial.TotalMilliseconds * Math.Pow(multiplier, attempt);
        if (double.IsNaN(scaled) || double.IsInfinity(scaled) || scaled >= max.TotalMilliseconds)
            return max;

        return TimeSpan.FromMilliseconds(scaled);
    }

    /// <summary>
    /// Arms a backoff retry for a cycle that could not run. Returns false when the cycle should
    /// fall back to the ordinary cron instead — retries disabled, budget exhausted, or the next
    /// scheduled cycle arriving sooner than the retry would.
    /// </summary>
    private bool TryArmContentionRetry()
    {
        if (!_options.DeferDreamOnContention || _timer is null)
            return false;

        if (_stopping.IsCancellationRequested)
            return false;

        if (_contentionRetries >= _options.DreamContentionMaxRetries)
        {
            _logger.LogWarning(
                "DreamService: still blocked after {Count} retry attempt(s); waiting for the next scheduled cycle",
                _contentionRetries);
            return false;
        }

        var delay = ComputeContentionRetryDelay(
            _contentionRetries,
            _options.DreamContentionRetryInitialDelay,
            _options.DreamContentionRetryMultiplier,
            _options.DreamContentionRetryMaxDelay);

        // Never let a retry push past the schedule it is standing in for. If the next cron slot
        // lands first, that slot is the better attempt and the retry has nothing to add.
        var next = _cron?.GetNextOccurrence(_clock.Now, _clock.Zone);
        if (next is not null && next.Value <= _clock.Now + delay)
            return false;

        try
        {
            _timer.Change(delay, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Host shut down between the check above and here.
            return false;
        }

        _contentionRetries++;
        _logger.LogInformation(
            "DreamService: cycle blocked by other agent work; retry {Attempt} of {Max} in {Delay:g}",
            _contentionRetries, _options.DreamContentionMaxRetries, delay);
        return true;
    }

    private void ArmNextCronTimer()
    {
        if (_cron is null) return;
        if (_stopping.IsCancellationRequested) return;

        var next = _cron.GetNextOccurrence(_clock.Now, _clock.Zone);
        if (next is null)
        {
            _logger.LogWarning("DreamService: cron '{Cron}' has no future occurrences; dreaming stopped",
                _options.CronSchedule);
            return;
        }

        var delay = next.Value - _clock.Now;
        if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;

        try
        {
            _timer?.Change(delay, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Host shut down between the check above and here.
            return;
        }

        _logger.LogInformation("DreamService: next dream cycle at {Next} (in {Delay:g})", next.Value, delay);
    }

    private async Task<DreamCycleOutcome> DreamAsync()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // Acquire the work serializer slot so user messages can preempt the dream.
        // TryAcquireForScheduledAsync is non-blocking: if something else holds the slot, defer.
        // The token is _stopping rather than None so cancelling it unwinds the cycle.
        IScheduledTaskSlot? slot;
        try
        {
            slot = await _workSerializer.TryAcquireForScheduledAsync("dream cycle", _stopping.Token);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException)
        {
            // The host tore down between the timer firing and this call.
            _logger.LogInformation("DreamService: host shutting down, skipping dream cycle");
            return DreamCycleOutcome.Deferred;
        }

        if (slot is null)
        {
            _logger.LogInformation("DreamService: agent busy with {Holder}, deferring dream cycle",
                _workSerializer.CurrentHolder ?? "other work");
            return DreamCycleOutcome.Deferred;
        }

        var outcome = DreamCycleOutcome.Finished;

        // Clear before loading so the finally below cannot re-save the previous cycle's
        // ledger if the load itself throws.
        _passLedger = null;

        try
        {
            // Re-read directives from disk so live edits to /data/agent/*-dream.md and
            // skill-optimize.md take effect without a pod restart. Cheap (~18 small file
            // reads) and runs once per cycle.
            LoadDirectives(initialLoad: false);

            // Read the change-gate ledger once per cycle. Passes consult it before spending an
            // LLM call on a corpus that has not moved since they last looked at it.
            _passLedger = await DreamPassLedger.LoadAsync(
                ResolvePath(DreamPassLedger.FileName, _profileOptions.BasePath), _logger);

            _logger.LogInformation("DreamService: dream cycle starting");

            var ct = slot.Token;

            // Log retention runs first — append-only JSONL logs must be capped even on
            // cycles where there is nothing to consolidate.
            await RunLogRetentionPassAsync(ct);

            // Reap archived memory that has outlived the recovery window. Runs before
            // consolidation so the window is measured from the archive event, not from
            // whatever this cycle is about to archive.
            await RunArchivePurgePassAsync(ct);

            // Consolidation is one pass among many and must not gate the rest of the
            // cycle. It lives in its own method precisely so that its early exits (too
            // few entries to merge, or a failed LLM call) return from *it* rather than
            // aborting the cycle. Inlining it here previously deadlocked a fresh agent:
            // consolidation needs >=2 memory entries, memory mining is what creates
            // them, and mining runs after consolidation — so an empty store skipped the
            // cycle at this point and memory could never become non-empty.
            var (deleted, saved) = await RunMemoryConsolidationPassAsync(ct);

            if (_skillStore is not null)
            { ct.ThrowIfCancellationRequested(); await RunSkillGapDetectionPassAsync(ct); }

            if (_skillStore is not null)
            { ct.ThrowIfCancellationRequested(); await ConsolidateSkillsAsync(ct); }

            ct.ThrowIfCancellationRequested(); await RunEpisodeExtractionPassAsync(ct);

            ct.ThrowIfCancellationRequested(); await RunEntityExtractionPassAsync(ct);

            ct.ThrowIfCancellationRequested(); await RunGraphConsolidationPassAsync(ct);

            ct.ThrowIfCancellationRequested(); await RunMemoryMiningPassAsync(ct);

            ct.ThrowIfCancellationRequested(); await RunCastVoiceEnrichmentPassAsync(ct);

            // Observation framework reads the same conversation log used by
            // memory mining and preference inference, so it must run before
            // RunPreferenceInferencePassAsync (which clears the log in its
            // finally block).
            ct.ThrowIfCancellationRequested(); await RunObservationPassAsync(ct);

            ct.ThrowIfCancellationRequested(); await RunPreferenceInferencePassAsync(ct);

            ct.ThrowIfCancellationRequested(); await RunSequenceSkillDetectionPassAsync(ct);

            ct.ThrowIfCancellationRequested(); await RunWispFailureAnalysisPassAsync(ct);
            ct.ThrowIfCancellationRequested(); await RunMcpSkillRefreshPassAsync(ct);

            ct.ThrowIfCancellationRequested(); await RunWispSuccessAnalysisPassAsync(ct);

            ct.ThrowIfCancellationRequested(); await RunWispToolDriftPassAsync(ct);
            ct.ThrowIfCancellationRequested(); await RunProvisionalValidationPassAsync(ct);

            ct.ThrowIfCancellationRequested(); await RunToolSuccessLearningPassAsync(ct);

            ct.ThrowIfCancellationRequested(); await RunTierRoutingReviewPassAsync(ct);

            ct.ThrowIfCancellationRequested(); await RunScheduledTaskTierPassAsync(ct);
            ct.ThrowIfCancellationRequested(); await RunScheduledTaskEfficiencyPassAsync(ct);
            ct.ThrowIfCancellationRequested(); await RunActionRuleSuggestionPassAsync(ct);
            ct.ThrowIfCancellationRequested(); await RunTaskDomainRulesPassAsync(ct);

            ct.ThrowIfCancellationRequested(); await RunDlqReviewPassAsync(ct);

            ct.ThrowIfCancellationRequested(); await RunIdentityReflectionPassAsync(ct);

            ct.ThrowIfCancellationRequested(); await RunContradictionSweepPassAsync(ct);

            ct.ThrowIfCancellationRequested(); await RunRepairTicketCreationPassAsync(ct);

            ct.ThrowIfCancellationRequested(); await RunRepairTicketApplyPassAsync(ct);

            sw.Stop();
            _logger.LogInformation(
                "DreamService: dream cycle complete — {Deleted} deleted, {Saved} saved, elapsed {Elapsed}",
                deleted, saved, sw.Elapsed);
        }
        catch (OperationCanceledException)
        {
            // Preemption is contention that arrived late. Retrying is worth it and cheap: passes
            // that finished have already stamped the ledger, so the retry resumes rather than
            // repeating the work.
            _logger.LogInformation("DreamService: dream cycle preempted by other agent work");
            outcome = DreamCycleOutcome.Deferred;
        }
        catch (Exception ex)
        {
            // A genuine failure is not contention; retrying on a backoff would just repeat it.
            _logger.LogError(ex, "DreamService: dream cycle failed");
        }
        finally
        {
            // Persist in the finally so a preempted or failed cycle still keeps the stamps of
            // the passes that did complete — otherwise a cycle that dies late re-runs every
            // gated pass next time.
            if (_passLedger is not null)
                await _passLedger.SaveAsync();

            await slot.DisposeAsync();
        }

        return outcome;
    }

    /// <summary>
    /// Hard-deletes memory entries archived longer ago than
    /// <see cref="DreamOptions.MemoryArchiveRetention"/>, except those above the high-value
    /// floor. No-op when the store has no archive tier or retention is disabled.
    /// </summary>
    /// <remarks>
    /// This is the only remaining path that destroys long-term memory, so the same floor that
    /// stops consolidation pruning a high-value entry outright applies here too. Note that
    /// importance is frozen at archive time and never decays afterwards, so in practice it is the
    /// reinforcement half of the floor that does the work — an entry observed dozens of times and
    /// then archived by an unreviewed merge is exactly what should outlive the retention window.
    /// </remarks>
    private async Task RunArchivePurgePassAsync(CancellationToken ct)
    {
        if (_memory is not IArchivedMemoryMaintenance maintenance)
            return;

        if (_options.MemoryArchiveRetention <= TimeSpan.Zero)
            return;

        await RunPassAsync("archive purge", async () =>
        {
            var result = await maintenance.PurgeArchivedAsync(
                _options.MemoryArchiveRetention,
                e => IsProtectedFromPruning(e, _options),
                ct);

            if (result.Purged > 0 || result.Kept > 0)
                _logger.LogInformation(
                    "DreamService: archive purge — {Purged} purged, {Kept} kept above the high-value floor " +
                    "(archived over {Days:F0} days ago)",
                    result.Purged, result.Kept, _options.MemoryArchiveRetention.TotalDays);
        });
    }

    /// <summary>Metadata key listing the IDs a merged entry was built from (comma-separated).</summary>
    /// <remarks>
    /// Those sources are archived rather than deleted, so for the retention window these IDs
    /// resolve via <see cref="ILongTermMemory.GetAsync"/> and the merge can be audited against
    /// what it actually replaced. After the purge they dangle, by design — provenance is a
    /// recovery aid, not a permanent record.
    /// </remarks>
    internal const string MergedFromKey = "mergedFrom";

    /// <summary>Metadata key holding when a merged entry was produced.</summary>
    internal const string MergedAtKey = "mergedAt";

    /// <summary>
    /// Archive reason prefix for a source that a merge replaced; the replacement's id follows.
    /// </summary>
    /// <remarks>
    /// A constant because the memory audit reads it back: a source archived "merged into X"
    /// where X exists nowhere means the fact has no surviving copy, which is the shape issue
    /// #506 found and the one thing a reader of the archive tier cannot recover from.
    /// </remarks>
    internal const string MergedIntoReasonPrefix = "merged into ";

    /// <summary>
    /// Metadata key holding the cluster identity of a merge the coverage check refused —
    /// a short hash of the sorted source ids.
    /// </summary>
    /// <remarks>
    /// A rejection used to exist only as a log line, which meant "the same cluster is rejected
    /// every cycle forever" was invisible to anything but a human grepping Loki inside its
    /// retention window. Stamping the sources makes the treadmill observable on disk, at the
    /// cost of one metadata write per rejected source.
    /// </remarks>
    internal const string ConsolidationRejectedClusterKey = "consolidationRejectedCluster";

    /// <summary>Metadata key holding when this entry was last a rejected merge's source.</summary>
    internal const string ConsolidationRejectedAtKey = "consolidationRejectedAt";

    /// <summary>
    /// Stable short identity for a set of entries — a rejected merge's sources or a declined
    /// duplicate cluster's members — order-independent so the same set hashes the same however
    /// it happens to be listed.
    /// </summary>
    internal static string ClusterHash(IEnumerable<string> ids)
    {
        var ordered = string.Join(",", ids.OrderBy(id => id, StringComparer.Ordinal));
        var bytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(ordered));
        return Convert.ToHexString(bytes.AsSpan(0, 8));
    }

    /// <summary>
    /// True when an entry is valuable enough that consolidation may not discard it outright.
    /// Merging is still allowed — that preserves the content, subject to the coverage check.
    /// </summary>
    /// <remarks>
    /// Added because importance and reinforcement demonstrably conferred no protection: a
    /// corpus lost entries scored 0.99 and reinforced 214, 106 and 80 times in a single pass,
    /// while the directive already told the model reinforcement signals importance. Guidance
    /// the model can ignore is not a safeguard; this is a deterministic floor it cannot.
    /// </remarks>
    internal static bool IsProtectedFromPruning(MemoryEntry entry, DreamOptions options) =>
        entry.ImportanceScore >= options.PruningProtectionImportance
        || entry.ReinforcementCount >= options.PruningProtectionReinforcementCount;

    /// <summary>Metadata key holding the content hash as of the last consolidation review.</summary>
    internal const string ConsolidationReviewedHashKey = "consolidationReviewedHash";

    /// <summary>Metadata key holding the timestamp of the last consolidation review (human-facing).</summary>
    internal const string ConsolidationReviewedAtKey = "consolidationReviewedAt";

    /// <summary>
    /// Stable short hash of an entry's content, used to detect whether it has changed since
    /// its last consolidation review. Any edit by any path — reinforcement, tool update, a
    /// previous merge — changes the hash and makes the entry eligible again.
    /// </summary>
    internal static string ContentFingerprint(string? content)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(content ?? string.Empty));
        return Convert.ToHexString(bytes.AsSpan(0, 8));
    }

    /// <summary>
    /// True when the entry was reviewed by an earlier consolidation pass and its content has
    /// not changed since.
    /// </summary>
    internal static bool IsReviewedAndUnchanged(MemoryEntry entry) =>
        entry.Metadata is { } m
        && m.TryGetValue(ConsolidationReviewedHashKey, out var hash)
        && string.Equals(hash, ContentFingerprint(entry.Content), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Metadata key holding the identity (<see cref="ClusterHash"/> of its member ids) of the
    /// near-duplicate cluster this entry was last offered in and left unmerged.
    /// </summary>
    /// <remarks>
    /// Read back by <see cref="SettledClusterReopenAt"/> to schedule the next offer, and by the
    /// memory audit to count declined clusters that are still live rather than inferring them
    /// from a near-duplicate sample that happens not to move.
    /// </remarks>
    internal const string ConsolidationDeclinedClusterKey = "consolidationDeclinedCluster";

    /// <summary>Metadata key holding when this entry's cluster was last left unmerged.</summary>
    internal const string ConsolidationDeclinedAtKey = "consolidationDeclinedAt";

    /// <summary>Metadata key holding how many consecutive passes left this entry's cluster unmerged.</summary>
    internal const string ConsolidationDeclinedCountKey = "consolidationDeclinedCount";

    /// <summary>What <see cref="SelectConsolidationCandidatesAsync"/> lets one consolidation pass see.</summary>
    /// <param name="Eligible">Entries shown to the model, in store order.</param>
    /// <param name="OfferedClusters">
    /// Near-duplicate clusters shown whole this pass — reopened ones and ones opened by a new or
    /// edited member. A cluster the pass leaves entirely intact is stamped as declined.
    /// </param>
    /// <param name="MergeOnlyIds">
    /// Members of reopened settled clusters. They are shown so a merge is possible, and may not
    /// be pruned on their own.
    /// </param>
    /// <param name="ReopenedClusters">How many settled clusters were reopened.</param>
    internal sealed record ConsolidationCandidates(
        List<MemoryEntry> Eligible,
        IReadOnlyList<IReadOnlyList<string>> OfferedClusters,
        IReadOnlySet<string> MergeOnlyIds,
        int ReopenedClusters);

    /// <summary>
    /// Chooses which entries consolidation is allowed to act on this cycle. An entry qualifies
    /// when it is new or changed since its last review, when it sits in a near-duplicate
    /// cluster with such an entry (a fresh entry can duplicate an old one, so the old one has to
    /// be visible for the merge to be possible), or when it sits in a settled cluster whose
    /// reopen interval has elapsed.
    /// </summary>
    /// <remarks>
    /// Everything else is withheld and therefore safe. That bound is the point: exposure to a
    /// deletion decision becomes roughly once per entry per content change, instead of once
    /// per entry per cycle forever. Reopened clusters do not loosen it — their members come back
    /// merge-only.
    /// </remarks>
    internal static async Task<ConsolidationCandidates> SelectConsolidationCandidatesAsync(
        ILongTermMemory memory,
        DreamOptions options,
        ILogger logger,
        IReadOnlyList<MemoryEntry> all,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var eligibleIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reviewedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var byId = new Dictionary<string, MemoryEntry>(StringComparer.OrdinalIgnoreCase);
        var offered = new List<IReadOnlyList<string>>();
        var mergeOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reopened = 0;

        foreach (var e in all)
        {
            byId[e.Id] = e;
            if (IsReviewedAndUnchanged(e))
                reviewedIds.Add(e.Id);
            else
                eligibleIds.Add(e.Id);
        }

        var unreviewed = eligibleIds.Count;

        if (memory is IMemoryDuplicateCandidates duplicates)
        {
            try
            {
                var clusters = await duplicates.FindNearDuplicateClustersAsync(
                    options.ConsolidationSimilarityThreshold,
                    options.ConsolidationMaxClusterSize,
                    ct);

                var settled = 0;
                var due = new List<(IReadOnlyList<string> Cluster, DateTimeOffset At)>();

                foreach (var cluster in clusters)
                {
                    // A cluster in which every member is reviewed-and-unchanged was, by
                    // construction, already shown to consolidation as a group: a cluster becomes
                    // eligible the moment any member is new or edited, and every member shown
                    // gets stamped on that cycle. Re-offering it every cycle re-asks a question
                    // the model has already answered, twice a day, forever — which undoes the
                    // reviewed-and-unchanged gate for exactly the entries most likely to sit in a
                    // cluster. But never re-asking made one "leave them separate" answer
                    // permanent, and reworded duplicates of one fact stayed live for good. So a
                    // settled cluster comes back after a cooldown that doubles per decline.
                    if (cluster.Count > 0 && cluster.All(reviewedIds.Contains))
                    {
                        if (SettledClusterReopenAt([.. cluster.Select(id => byId[id])], options) is { } at
                            && at <= now)
                            due.Add((cluster, at));
                        else
                            settled++;
                        continue;
                    }

                    foreach (var id in cluster)
                        eligibleIds.Add(id);
                    offered.Add(cluster);
                }

                foreach (var (cluster, _) in due
                             .OrderBy(d => d.At)
                             .Take(Math.Max(0, options.SettledClusterReopenMaxPerCycle)))
                {
                    foreach (var id in cluster)
                        if (eligibleIds.Add(id))
                            mergeOnly.Add(id);
                    offered.Add(cluster);
                    reopened++;
                }

                settled += due.Count - reopened;

                logger.LogDebug(
                    "DreamService: {Unreviewed} unreviewed + {Clustered} pulled in from {Clusters} duplicate cluster(s) " +
                    "({Reopened} settled cluster(s) reopened merge-only, {Settled} skipped as already reviewed together)",
                    unreviewed, eligibleIds.Count - unreviewed, clusters.Count, reopened, settled);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // Degrade to unreviewed-only rather than falling back to the whole corpus.
                // A clustering failure must not silently re-expose everything to deletion.
                logger.LogWarning(ex,
                    "DreamService: near-duplicate scan failed; consolidating unreviewed entries only");
            }
        }

        // Preserve the store's ordering so the prompt stays stable between cycles.
        return new ConsolidationCandidates(
            [.. all.Where(e => eligibleIds.Contains(e.Id))], offered, mergeOnly, reopened);
    }

    /// <summary>
    /// When a settled near-duplicate cluster — every member reviewed and unchanged — may next be
    /// offered to consolidation, or <c>null</c> when reopening is disabled.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When every member carries a decline stamp for exactly this membership, the wait runs from
    /// the latest decline and doubles with each one: interval × 2^(declines − 1), capped at
    /// <see cref="DreamOptions.SettledClusterReopenMaxInterval"/>. A genuine "these are different"
    /// answer soon stops costing anything, while a model miss still gets retried.
    /// </para>
    /// <para>
    /// Otherwise — a cluster settled before decline stamps existed, or one whose membership has
    /// shifted since — the wait is one interval from the members' latest review.
    /// </para>
    /// </remarks>
    internal static DateTimeOffset? SettledClusterReopenAt(IReadOnlyList<MemoryEntry> members, DreamOptions options)
    {
        if (options.SettledClusterReopenInterval <= TimeSpan.Zero || members.Count == 0)
            return null;

        var hash = ClusterHash(members.Select(m => m.Id));
        var declines = members.Select(ReadDecline).ToList();

        if (declines.All(d => d is { } x && string.Equals(x.Cluster, hash, StringComparison.OrdinalIgnoreCase)))
            return declines.Max(d => d!.Value.At) + SettledClusterReopenWait(declines.Max(d => d!.Value.Count), options);

        var reviewedAt = members.Max(m => ReadTimestamp(m, ConsolidationReviewedAtKey) ?? DateTimeOffset.MinValue);
        return reviewedAt == DateTimeOffset.MinValue
            ? DateTimeOffset.MinValue
            : reviewedAt + options.SettledClusterReopenInterval;
    }

    /// <summary>
    /// The cooldown after <paramref name="declines"/> consecutive declines of one cluster:
    /// the reopen interval doubled per decline after the first, capped.
    /// </summary>
    internal static TimeSpan SettledClusterReopenWait(int declines, DreamOptions options)
    {
        var interval = options.SettledClusterReopenInterval;
        var cap = options.SettledClusterReopenMaxInterval > interval
            ? options.SettledClusterReopenMaxInterval
            : interval;

        var ticks = interval.Ticks * Math.Pow(2, Math.Clamp(declines - 1, 0, 32));
        return ticks >= cap.Ticks ? cap : TimeSpan.FromTicks((long)ticks);
    }

    private static (string Cluster, DateTimeOffset At, int Count)? ReadDecline(MemoryEntry entry)
    {
        if (entry.Metadata is not { } m
            || !m.TryGetValue(ConsolidationDeclinedClusterKey, out var cluster)
            || string.IsNullOrWhiteSpace(cluster)
            || ReadTimestamp(entry, ConsolidationDeclinedAtKey) is not { } at
            || !m.TryGetValue(ConsolidationDeclinedCountKey, out var rawCount)
            || !int.TryParse(rawCount, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
            || count < 1)
            return null;

        return (cluster, at, count);
    }

    private static DateTimeOffset? ReadTimestamp(MemoryEntry entry, string key) =>
        entry.Metadata is { } m
        && m.TryGetValue(key, out var raw)
        && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? at
            : null;

    /// <summary>
    /// Records that an entry was shown to consolidation and survived, so later cycles skip it
    /// until its content changes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="MemoryEntry.UpdatedAt"/> is deliberately left alone. The importance decay
    /// pass uses it as its "time since last decay applied" anchor, so bumping it once per
    /// cycle for bookkeeping would stall decay entirely.
    /// </para>
    /// <para>
    /// Entries are re-read rather than stamped from the caller's snapshot. That snapshot is
    /// taken before the decay pass runs, so writing it back would revert the importance and
    /// <c>UpdatedAt</c> decay just wrote.
    /// </para>
    /// </remarks>
    private async Task StampReviewedAsync(IEnumerable<string> ids, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        var stamped = 0;

        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();

            var entry = await _memory.GetAsync(id, ct);
            if (entry is null || IsReviewedAndUnchanged(entry))
                continue;

            var metadata = entry.Metadata is null
                ? []
                : new Dictionary<string, string>(entry.Metadata, StringComparer.OrdinalIgnoreCase);

            metadata[ConsolidationReviewedHashKey] = ContentFingerprint(entry.Content);
            metadata[ConsolidationReviewedAtKey] = now;

            await _memory.SaveAsync(entry with { Metadata = metadata }, ct);
            stamped++;
        }

        if (stamped > 0)
            _logger.LogDebug("DreamService: stamped {Count} entries as consolidation-reviewed", stamped);
    }

    /// <summary>
    /// Records on each source of a refused merge which cluster it belonged to and when. Purely
    /// observational: nothing in consolidation reads these back, and an entry is neither
    /// protected nor penalised by carrying them.
    /// </summary>
    /// <remarks>
    /// Written by the dream rather than by the auditor because only the dream knows which
    /// entries it proposed together. An auditor re-deriving clusters would be guessing at a
    /// decision an LLM already made, and would report a different set.
    /// </remarks>
    private async Task StampRejectedAsync(
        IReadOnlyList<MemoryEntry> sources, string clusterHash, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");

        foreach (var source in sources)
        {
            ct.ThrowIfCancellationRequested();

            var metadata = source.Metadata is null
                ? []
                : new Dictionary<string, string>(source.Metadata, StringComparer.OrdinalIgnoreCase);

            metadata[ConsolidationRejectedClusterKey] = clusterHash;
            metadata[ConsolidationRejectedAtKey] = now;

            // Metadata only — content is untouched, so the entry's review fingerprint still
            // matches and this write does not make it eligible for consolidation all over again.
            await _memory.SaveAsync(source with { Metadata = metadata }, ct);
        }
    }

    /// <summary>
    /// Stamps every member of each offered near-duplicate cluster the pass left entirely intact
    /// — nothing merged away, folded into or pruned — as a decline of that cluster.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A merge the coverage check rejected counts as a decline too: its sources are just as live,
    /// and the backoff should govern that treadmill as well.
    /// </para>
    /// <para>
    /// Metadata only, so the review fingerprint still matches. Entries are re-read for the same
    /// reason <see cref="StampReviewedAsync"/> re-reads them: the caller's snapshot predates decay.
    /// </para>
    /// </remarks>
    private async Task<int> StampDeclinedAsync(
        IReadOnlyList<IReadOnlyList<string>> offeredClusters,
        IReadOnlyDictionary<string, string> archiveReasons,
        IReadOnlySet<string> actedOn,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        var declined = 0;

        foreach (var cluster in offeredClusters)
        {
            ct.ThrowIfCancellationRequested();

            if (cluster.Count < 2 || cluster.Any(id => archiveReasons.ContainsKey(id) || actedOn.Contains(id)))
                continue;

            var members = new List<MemoryEntry>(cluster.Count);
            foreach (var id in cluster)
                if (await _memory.GetAsync(id, ct) is { ArchivedAt: null } entry)
                    members.Add(entry);

            if (members.Count != cluster.Count)
                continue;

            var hash = ClusterHash(cluster);
            var previous = members.Select(ReadDecline).ToList();
            var count = previous.All(d => d is { } x && string.Equals(x.Cluster, hash, StringComparison.OrdinalIgnoreCase))
                ? previous.Max(d => d!.Value.Count) + 1
                : 1;

            foreach (var member in members)
            {
                var metadata = member.Metadata is null
                    ? []
                    : new Dictionary<string, string>(member.Metadata, StringComparer.OrdinalIgnoreCase);

                metadata[ConsolidationDeclinedClusterKey] = hash;
                metadata[ConsolidationDeclinedAtKey] = now;
                metadata[ConsolidationDeclinedCountKey] = count.ToString(CultureInfo.InvariantCulture);

                await _memory.SaveAsync(member with { Metadata = metadata }, ct);
            }

            declined++;
        }

        if (declined > 0)
            _logger.LogDebug("DreamService: stamped {Count} near-duplicate cluster(s) as declined", declined);

        return declined;
    }

    /// <summary>Metadata key listing the IDs of exact duplicates folded into an entry (comma-separated).</summary>
    /// <remarks>
    /// Kept apart from <see cref="MergedFromKey"/> on purpose. The audit reads that key as "this
    /// text is model prose built from these sources" — it drives merge-chain depth and the eval's
    /// merge sample — and a fold wrote no new text at all.
    /// </remarks>
    internal const string FoldedFromKey = "foldedFrom";

    /// <summary>Metadata key holding when exact duplicates were last folded into an entry.</summary>
    internal const string FoldedAtKey = "foldedAt";

    /// <summary>
    /// Metadata a folded copy never contributes to its survivor: per-entry bookkeeping that
    /// describes that copy's own history rather than the fact both copies state.
    /// </summary>
    private static readonly HashSet<string> NonFoldableMetadataKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        MergedFromKey,
        MergedAtKey,
        FoldedFromKey,
        FoldedAtKey,
        ConsolidationReviewedHashKey,
        ConsolidationReviewedAtKey,
        ConsolidationRejectedClusterKey,
        ConsolidationRejectedAtKey,
        ConsolidationDeclinedClusterKey,
        ConsolidationDeclinedAtKey,
        ConsolidationDeclinedCountKey,
    };

    /// <summary>
    /// Groups live entries that are exact duplicates: same category, same content once
    /// whitespace runs are collapsed. Each group is ordered survivor first — the earliest
    /// created, ties broken by id — and only groups of two or more are returned.
    /// </summary>
    /// <remarks>
    /// Comparison is ordinal and case-sensitive on purpose. Anything looser is a judgement about
    /// whether two texts mean the same thing, and that judgement belongs to consolidation.
    /// Category must match too: it decides where an entry surfaces (an <c>active-plans/</c>
    /// entry is read by the patrol, a preference is not), so identical text filed in two places
    /// is not provably one fact. Feedback and capability-claim entries are skipped for the same
    /// reason <see cref="MemoryDeduplicator"/> skips them — their own passes act on them by id.
    /// </remarks>
    internal static IReadOnlyList<IReadOnlyList<MemoryEntry>> FindExactDuplicateGroups(
        IReadOnlyList<MemoryEntry> entries)
    {
        return [.. entries
            .Where(IsExactDuplicateEligible)
            .GroupBy(ExactDuplicateKey)
            .Where(g => g.Count() > 1)
            .Select(g => (IReadOnlyList<MemoryEntry>)[.. g
                .OrderBy(e => e.CreatedAt)
                .ThenBy(e => e.Id, StringComparer.Ordinal)])
            .OrderBy(g => g[0].Id, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Category prefix of observation theories. The theory state owns those entries by id — aging
    /// archives them and refinement upserts them — so neither the fold nor the save-time check may
    /// fold one into another entry.
    /// </summary>
    private const string ObservationTheoryCategoryPrefix = "observation/theory/";

    /// <summary>
    /// Whether an entry takes part in exact-duplicate detection at all: live, non-blank, and not in
    /// a category whose own pass acts on its entries by id.
    /// </summary>
    /// <remarks>
    /// Shared by the dream's fold and its save-time check so the two can never disagree about
    /// what "identical" covers.
    /// </remarks>
    internal static bool IsExactDuplicateEligible(MemoryEntry entry) =>
        entry.ArchivedAt is null
        && entry.SupersededBy is null
        && !string.IsNullOrWhiteSpace(entry.Content)
        && !FeedbackMemoryCategories.IsFeedbackMemory(entry.Category)
        && !CapabilityClaimCategories.IsCapabilityClaim(entry.Category)
        && !(entry.Category?.Trim().StartsWith(ObservationTheoryCategoryPrefix, StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>
    /// The identity two exact duplicates share: category trimmed and lower-cased, content with its
    /// whitespace runs collapsed. Content case is kept — see <see cref="FindExactDuplicateGroups"/>.
    /// </summary>
    internal static (string Category, string Content) ExactDuplicateKey(MemoryEntry entry) => (
        Category: entry.Category?.Trim().ToLowerInvariant() ?? string.Empty,
        Content: CollapseWhitespace(entry.Content));

    private static string CollapseWhitespace(string text) =>
        Regex.Replace(text, @"\s+", " ").Trim();

    /// <summary>
    /// The oldest live entry that is an exact duplicate of <paramref name="candidate"/>, or
    /// <see langword="null"/> when there is none, the candidate isn't eligible, or
    /// <see cref="DreamOptions.MemoryExactDuplicateFoldEnabled"/> is off.
    /// </summary>
    /// <param name="candidate">The entry about to be written.</param>
    /// <param name="excludeIds">Ids that must not be matched, besides the candidate's own.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// A query-less category search is an in-memory index filter on the file store, so this costs
    /// no ranking and no embedding. The category criterion is a prefix match, hence the exact key
    /// comparison after it; an uncategorized candidate searches the whole corpus and keeps only
    /// uncategorized entries. The oldest match wins, the same survivor the fold would pick.
    /// </remarks>
    private async Task<MemoryEntry?> FindExactDuplicateAsync(
        MemoryEntry candidate, ISet<string>? excludeIds, CancellationToken ct)
    {
        if (!_options.MemoryExactDuplicateFoldEnabled || !IsExactDuplicateEligible(candidate))
            return null;

        var category = string.IsNullOrWhiteSpace(candidate.Category) ? null : candidate.Category.Trim();
        var matches = await _memory.SearchAsync(
            new MemorySearchCriteria(Category: category, MaxResults: int.MaxValue), ct);

        var key = ExactDuplicateKey(candidate);

        return matches
            .Where(e => !string.Equals(e.Id, candidate.Id, StringComparison.OrdinalIgnoreCase))
            .Where(e => excludeIds is null || !excludeIds.Contains(e.Id))
            .Where(IsExactDuplicateEligible)
            .Where(e => ExactDuplicateKey(e) == key)
            .OrderBy(e => e.CreatedAt)
            .ThenBy(e => e.Id, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    /// <summary>
    /// Saves <paramref name="entry"/>, or reinforces the live entry that already holds exactly the
    /// same text in the same category.
    /// </summary>
    /// <remarks>
    /// For dream passes that write new entries without any duplicate check. When a pass restates a
    /// fact it stored on an earlier cycle, the old write produced a byte-identical copy for the fold
    /// to clean up afterwards. Only identical text is matched: anything looser would need the
    /// fuzzy deduplicator, whose extend step appends text, and these passes must not rewrite what
    /// is already stored.
    /// </remarks>
    internal async Task<MemorySaveOutcome> SaveOrReinforceExactAsync(MemoryEntry entry, CancellationToken ct)
    {
        var existing = await FindExactDuplicateAsync(entry, excludeIds: null, ct);
        if (existing is null)
        {
            await _memory.SaveAsync(entry, ct);
            return new MemorySaveOutcome(MemorySaveAction.Created, entry.Id);
        }

        var reinforced = MemoryDeduplicator.Reinforce(existing, entry, DateTimeOffset.UtcNow);
        await _memory.SaveAsync(reinforced, ct);

        _logger.LogInformation(
            "DreamService: reinforced {Id} instead of creating an identical copy ({Category}, reinforced={Count}×): {Content}",
            existing.Id, existing.Category ?? "(none)", reinforced.ReinforcementCount, existing.Content);

        return new MemorySaveOutcome(MemorySaveAction.Reinforced, existing.Id);
    }

    /// <summary>
    /// The survivor of an exact-duplicate group with every other copy's evidence folded in.
    /// Its content is untouched, so its consolidation-reviewed stamp stays valid.
    /// </summary>
    /// <remarks>
    /// Counters follow the merge arithmetic: reinforcement sums, importance and last-seen take
    /// the maximum, first-seen the minimum. <see cref="MemoryEntry.UpdatedAt"/> is left alone
    /// for the reason <see cref="MemoryDeduplicator.Reinforce"/> gives — it anchors importance
    /// decay, and no text changed. Metadata the survivor lacks is copied from the others, first
    /// value wins, except bookkeeping that belongs to one copy's own history.
    /// </remarks>
    internal static MemoryEntry FoldExactDuplicates(
        MemoryEntry survivor, IReadOnlyList<MemoryEntry> copies, DateTimeOffset now)
    {
        var tags = new List<string>(survivor.Tags);
        var metadata = survivor.Metadata is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(survivor.Metadata, StringComparer.OrdinalIgnoreCase);

        foreach (var copy in copies)
        {
            foreach (var tag in copy.Tags)
                if (!tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                    tags.Add(tag);

            foreach (var (key, value) in copy.Metadata ?? new Dictionary<string, string>())
                if (!NonFoldableMetadataKeys.Contains(key) && !metadata.ContainsKey(key))
                    metadata[key] = value;
        }

        var foldedFrom = metadata.TryGetValue(FoldedFromKey, out var existing) && !string.IsNullOrWhiteSpace(existing)
            ? existing.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
            : [];
        foreach (var copy in copies)
            if (!foldedFrom.Contains(copy.Id, StringComparer.OrdinalIgnoreCase))
                foldedFrom.Add(copy.Id);

        metadata[FoldedFromKey] = string.Join(",", foldedFrom);
        metadata[FoldedAtKey] = now.ToString("O");

        // Identical text seen several times: like a reinforcement, the best source wins.
        var source = copies.Aggregate(MemoryProvenance.Get(survivor.Metadata),
            (best, copy) => MemoryProvenance.MostTrusted(best, MemoryProvenance.Get(copy.Metadata)));

        return survivor with
        {
            Tags = tags,
            Metadata = source is null ? metadata : MemoryProvenance.With(metadata, source),
            CreatedAt = copies.Select(c => c.CreatedAt).Append(survivor.CreatedAt).Min(),
            ImportanceScore = copies.Select(c => c.ImportanceScore).Append(survivor.ImportanceScore).Max(),
            LastSeenAt = copies.Select(c => c.LastSeenAt).Append(survivor.LastSeenAt).Max(),
            ReinforcementCount = survivor.ReinforcementCount + copies.Sum(c => c.ReinforcementCount),
        };
    }

    /// <summary>
    /// An existing live entry with a consolidation merge folded in, for a merge whose text
    /// turned out to be exactly what that entry already says.
    /// </summary>
    /// <param name="existing">The live entry the merge text duplicates.</param>
    /// <param name="merged">The merge entry as it would have been saved; its counters already sum its sources.</param>
    /// <param name="sources">The merge's sources, which will be archived into <paramref name="existing"/>.</param>
    /// <param name="now">Stamp for <see cref="MergedAtKey"/>.</param>
    /// <remarks>
    /// Same arithmetic as <see cref="FoldExactDuplicates"/>, and the text and
    /// <see cref="MemoryEntry.UpdatedAt"/> stay untouched for the same reasons. The difference is
    /// provenance: the sources were genuinely merged into this text, so their ids go on
    /// <see cref="MergedFromKey"/>, appended to any the entry already carries, and the audit's
    /// merge-chain check can follow their <c>"merged into"</c> archive reason to a live entry.
    /// </remarks>
    internal static MemoryEntry FoldMergeIntoExisting(
        MemoryEntry existing, MemoryEntry merged, IReadOnlyList<MemoryEntry> sources, DateTimeOffset now)
    {
        var tags = new List<string>(existing.Tags);
        foreach (var tag in merged.Tags)
            if (!tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                tags.Add(tag);

        var metadata = existing.Metadata is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(existing.Metadata, StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in merged.Metadata ?? new Dictionary<string, string>())
            if (!NonFoldableMetadataKeys.Contains(key) && !metadata.ContainsKey(key))
                metadata[key] = value;

        var mergedFrom = metadata.TryGetValue(MergedFromKey, out var prior) && !string.IsNullOrWhiteSpace(prior)
            ? prior.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
            : [];
        foreach (var source in sources)
            if (!mergedFrom.Contains(source.Id, StringComparer.OrdinalIgnoreCase))
                mergedFrom.Add(source.Id);

        if (mergedFrom.Count > 0)
        {
            metadata[MergedFromKey] = string.Join(",", mergedFrom);
            metadata[MergedAtKey] = now.ToString("O");
        }

        // The sources were genuinely merged into this text: it is no more trusted than the
        // weakest of them.
        var provenance = MemoryProvenance.LeastTrusted(
            [MemoryProvenance.Get(existing.Metadata), MemoryProvenance.Get(merged.Metadata)]);

        return existing with
        {
            Tags = tags,
            Metadata = MemoryProvenance.With(metadata, provenance),
            CreatedAt = merged.CreatedAt < existing.CreatedAt ? merged.CreatedAt : existing.CreatedAt,
            ImportanceScore = Math.Max(existing.ImportanceScore, merged.ImportanceScore),
            LastSeenAt = merged.LastSeenAt > existing.LastSeenAt ? merged.LastSeenAt : existing.LastSeenAt,
            ReinforcementCount = existing.ReinforcementCount + merged.ReinforcementCount,
        };
    }

    /// <summary>
    /// Folds exact-duplicate live entries into one without an LLM call. Returns how many copies
    /// were archived.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Identical text needs no judgement to merge, and leaving it to the model has a measured
    /// failure: once every member of a duplicate cluster carries a matching reviewed stamp,
    /// <see cref="SelectConsolidationCandidatesAsync"/> treats the cluster as settled and never
    /// offers it again, so a pass that declined to merge byte-identical copies once left them
    /// live for good. A live corpus held 14 such groups, several a month old.
    /// </para>
    /// <para>
    /// Same ordering as a merge: the survivor is saved before any copy is archived, and copies
    /// are archived <c>"merged into"</c> it rather than deleted, which keeps them recoverable and
    /// keeps the audit's <c>merge-chain-unbroken</c> check meaningful.
    /// </para>
    /// </remarks>
    private async Task<int> FoldExactDuplicatesAsync(IReadOnlyList<MemoryEntry> all, CancellationToken ct)
    {
        var groups = FindExactDuplicateGroups(all);
        if (groups.Count == 0) return 0;

        var now = DateTimeOffset.UtcNow;
        var archived = 0;

        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();

            var survivor = group[0];
            var copies = group.Skip(1).ToList();

            await _memory.SaveAsync(FoldExactDuplicates(survivor, copies, now), ct);

            foreach (var copy in copies)
            {
                await _memory.ArchiveAsync(copy.Id, $"{MergedIntoReasonPrefix}{survivor.Id}", ct);
                archived++;
            }

            _logger.LogInformation(
                "DreamService: folded {Count} exact duplicate(s) [{Copies}] into {Survivor} ({Category}): {Content}",
                copies.Count, string.Join(", ", copies.Select(c => c.Id)), survivor.Id,
                survivor.Category ?? "(none)", survivor.Content);
        }

        _logger.LogInformation(
            "DreamService: exact-duplicate fold — {Archived} copy(s) folded across {Groups} group(s)",
            archived, groups.Count);

        return archived;
    }

    /// <summary>
    /// Merges and prunes long-term memory entries via the "memory dream" pass.
    /// Returns the number of entries deleted and saved.
    /// </summary>
    /// <remarks>
    /// Deliberately a separate method rather than inline in <c>DreamAsync</c>: both of
    /// its early exits — fewer than two entries to merge, and a failed LLM call — used
    /// to <c>return</c> straight out of the dream cycle, silently skipping every later
    /// pass including memory mining. That deadlocked a fresh agent, whose memory store
    /// only becomes non-empty once mining has run.
    /// </remarks>
    internal async Task<(int Deleted, int Saved)> RunMemoryConsolidationPassAsync(CancellationToken ct)
    {
        if (!_options.MemoryConsolidationEnabled && !_options.MemoryExactDuplicateFoldEnabled)
        {
            _logger.LogInformation("DreamService: memory consolidation disabled; skipping");
            return (0, 0);
        }

        // The memory audit's circuit breaker. Checked here rather than at the top of the cycle
        // so a pause stops only the pass that destroys things — mining, extraction and the
        // retention sweeps keep running while a human works out what happened.
        if (File.Exists(_consolidationPausePath))
        {
            _logger.LogWarning(
                "DreamService: memory consolidation is PAUSED by the memory audit — {Path} exists. " +
                "Delete it, or call resume_memory_consolidation, to resume.",
                _consolidationPausePath);
            return (0, 0);
        }

        var all = await _memory.SearchAsync(new MemorySearchCriteria(MaxResults: 1000));

        // Before anything else reads the snapshot: the decay pass below writes entries back from
        // it, and would revert a survivor's folded counters if it ran on the pre-fold copy.
        var folded = 0;
        if (_options.MemoryExactDuplicateFoldEnabled && all.Count >= 2)
        {
            folded = await FoldExactDuplicatesAsync(all, ct);
            if (folded > 0)
                all = await _memory.SearchAsync(new MemorySearchCriteria(MaxResults: 1000));
        }

        if (!_options.MemoryConsolidationEnabled)
        {
            _logger.LogInformation("DreamService: memory consolidation disabled; skipping");
            return (folded, 0);
        }

        if (all.Count < 2)
        {
            _logger.LogInformation(
                "DreamService: only {Count} memory entries — nothing to consolidate; skipping consolidation",
                all.Count);
            return (folded, 0);
        }

        _logger.LogDebug("DreamService: fetched {Count} memory entries for consolidation", all.Count);

        // Apply importance decay to unreferenced entries before consolidation
        await RunImportanceDecayPassAsync(all);

        // Gate what the LLM is allowed to see. Anything withheld here cannot be archived this
        // cycle, which is the whole point: an entry that has already been reviewed and left
        // alone must not be re-tried for deletion twice a day forever.
        var candidates = await SelectConsolidationCandidatesAsync(_memory, _options, _logger, all, _clock.Now, ct);
        var eligible = candidates.Eligible;
        var withheld = all.Count - eligible.Count;

        if (eligible.Count < 2)
        {
            _logger.LogInformation(
                "DreamService: {Withheld} of {Total} entries already reviewed and unchanged with no duplicate siblings — nothing eligible to consolidate",
                withheld, all.Count);
            return (folded, 0);
        }

        // A dream cycle fires five minutes after every process start, so a day of deploys is a
        // day of consolidation passes — ten restarts across three days produced roughly fifteen
        // cycles and 121 archives in a single day. Nothing about the corpus justified that
        // cadence; the deploy schedule did. The ledger already knows when this pass last
        // completed, so the fix is to consult it.
        if (_passLedger is not null && _options.ConsolidationMinInterval > TimeSpan.Zero)
        {
            var record = _passLedger.Get(ConsolidationLedgerPassName);
            if (DreamPassLedger.ShouldSkip(
                    record, ConsolidationLedgerFingerprint, _clock.Now, _options.ConsolidationMinInterval))
            {
                _logger.LogInformation(
                    "DreamService: memory consolidation skipped — last completed {Age:g} ago, minimum interval {Interval:g}",
                    _clock.Now - record!.LastRunAt, _options.ConsolidationMinInterval);
                return (folded, 0);
            }
        }

        // Read before the pass records its own completion below, so "created since last run" is
        // measured against the previous run rather than against this one.
        var previousRunAt = _passLedger?.Get(ConsolidationLedgerPassName)?.LastRunAt;

        _logger.LogInformation(
            "DreamService: consolidation reviewing {Eligible} of {Total} entries ({Withheld} withheld as reviewed-and-unchanged)",
            eligible.Count, all.Count, withheld);

        // Build user message: numbered list with IDs, categories, tags, content
        var userMessage = new StringBuilder();
        userMessage.AppendLine(
            $"The agent has {all.Count} memory entries. {eligible.Count} of them are shown below — " +
            "either new or changed since the last pass, or near-duplicates of each other. " +
            $"The other {withheld} were reviewed on an earlier pass, have not changed since, and are " +
            "deliberately withheld. Consolidate only what is shown:");
        if (candidates.ReopenedClusters > 0)
            userMessage.AppendLine(
                "Some of the near-duplicates below were left separate on an earlier pass and are offered " +
                "again. Merge them if they state the same fact; leave them if they genuinely differ.");
        userMessage.AppendLine();

        // Append recent feedback signals so the dream LLM has quality context
        if (_feedbackStore is not null)
        {
            var recentFeedback = await _feedbackStore.QueryRecentAsync(
                since: DateTimeOffset.UtcNow.AddDays(-7),
                maxResults: 50);

            if (recentFeedback.Count > 0)
            {
                userMessage.AppendLine();
                userMessage.AppendLine("Recent feedback signals (last 7 days):");
                foreach (var fb in recentFeedback)
                {
                    var detail = string.IsNullOrWhiteSpace(fb.Detail) ? string.Empty : $" (\"{fb.Detail}\")";
                    userMessage.AppendLine($"- [{fb.SignalType}] session {fb.SessionId}: {fb.Summary}{detail}");
                }
                userMessage.AppendLine();
                _logger.LogDebug("DreamService: injected {Count} feedback signal(s) into dream prompt", recentFeedback.Count);
            }
        }

        for (var i = 0; i < eligible.Count; i++)
        {
            var e = eligible[i];
            var tags = e.Tags.Count > 0 ? string.Join(", ", e.Tags) : "(none)";
            var subjectTime = FormatSubjectTimeForPrompt(e.Metadata);
            userMessage.AppendLine(
                $"{i + 1}. [ID:{e.Id}] category={e.Category ?? "uncategorized"} " +
                $"importance={e.ImportanceScore:F2} reinforced={e.ReinforcementCount}× " +
                $"first={e.CreatedAt:yyyy-MM-dd} last={e.LastSeenAt:yyyy-MM-dd}" +
                $"{subjectTime}{MemoryProvenance.Format(e.Metadata)} tags=[{tags}]");
            userMessage.AppendLine($"   {e.Content}");
        }

        var result = await InvokeDreamPassAsync<DreamResultDto>(
            "memory dream",
            _dreamDirective!,
            userMessage.ToString(),
            ct);
        if (result is null) return (folded, 0);

        var deleted = folded;
        var saved = 0;
        var rejectedMerges = 0;
        var repairedMerges = 0;
        var repairsAttempted = 0;
        var protectedFromPruning = 0;
        var mergeOnlyRefused = 0;

        // Sources belonging to a merge the coverage check refused. They must survive the
        // standalone-removal loop below.
        var rejectedMergeSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Source lookup for merge arithmetic, keyed only on entries that were actually shown.
        // This is what enforces the gate: an ID the LLM invents, remembers from a previous
        // cycle, or otherwise names without having been offered it is not in this map, so it
        // can be neither merged from nor archived.
        var byId = new Dictionary<string, MemoryEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in eligible)
            byId[e.Id] = e;

        // Sources are retired only after their replacement is durably saved, and only for
        // merges that actually produced one. The previous order — delete everything first,
        // then save — lost the sources outright whenever a toSave entry was skipped for
        // blank content or the pass threw between the two loops.
        var archiveReasons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Live entries a merge was folded into. They just absorbed their sources, so the model
        // pruning one in the same response would discard the merge with nothing in its place.
        var foldTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dto in result.ToSave ?? [])
        {
            if (string.IsNullOrWhiteSpace(dto.Content))
            {
                _logger.LogWarning(
                    "DreamService: dropping merge with blank content; its {Count} source(s) are kept",
                    (dto.SourceIds ?? []).Count);
                continue;
            }

            var sourceIds = dto.SourceIds ?? [];
            var sources = sourceIds
                .Where(id => byId.ContainsKey(id))
                .Select(id => byId[id])
                .ToList();

            // A merge that drops a name, a date or a number is a failed merge, not a tidier
            // one — and once the sources are archived nobody can tell it happened. Reject it
            // and leave the sources alone; a surviving duplicate is the cheaper mistake.
            var missing = MergeCoverage.FindMissingSpecifics(sources, dto.Content, _mergeVocabulary);
            var applied = dto;

            if (missing.Count > 0)
            {
                // A rejection used to be terminal, and the same cluster came back next cycle to
                // be rejected the same way — a live corpus rejected one six-source merge five
                // times in eight cycles. The model is not being asked to think again; it is
                // being told exactly which strings it dropped and asked to put them back, which
                // is a far narrower task than the merge itself.
                string? repaired = null;
                if (_options.MergeRepairEnabled && repairsAttempted < _options.MergeRepairMaxPerCycle)
                {
                    repairsAttempted++;
                    repaired = await TryRepairMergeAsync(sources, dto.Content, missing, ct);
                }

                var stillMissing = repaired is null
                    ? missing
                    : MergeCoverage.FindMissingSpecifics(sources, repaired, _mergeVocabulary);

                if (repaired is not null && stillMissing.Count == 0)
                {
                    repairedMerges++;
                    _logger.LogInformation(
                        "DreamService: repaired merge of [{Sources}] — restored {Count} specific(s): {Missing}",
                        string.Join(", ", sources.Select(s => s.Id)),
                        missing.Count,
                        string.Join(", ", missing));

                    applied = dto with { Content = repaired };
                }
                else
                {
                    // The directive requires every sourceId to also appear in toDelete, so these
                    // IDs are sitting in the standalone-removal list too. Without this the
                    // ephemeral path would archive them anyway and the rejection would achieve
                    // nothing — worse than merging, since nothing replaces them at all.
                    foreach (var srcId in sourceIds)
                        rejectedMergeSources.Add(srcId);

                    await StampRejectedAsync(sources, ClusterHash(sourceIds), ct);

                    rejectedMerges++;
                    _logger.LogWarning(
                        "DreamService: rejected merge of [{Sources}]{AfterRepair} — dropped {Count} specific(s): {Missing}. Sources kept. Merged text was: {Content}",
                        string.Join(", ", sources.Select(s => s.Id)),
                        repaired is null ? string.Empty : " after repair",
                        stillMissing.Count,
                        string.Join(", ", stillMissing),
                        (repaired ?? dto.Content).Trim());
                    continue;
                }
            }

            // CreatedAt = earliest source (first-seen preserved); UpdatedAt = now (record rewritten)
            var firstSeen = sources.Count > 0 ? sources.Min(s => s.CreatedAt) : DateTimeOffset.UtcNow;

            // LastSeenAt = most recent source reinforcement; never "now" on dream housekeeping
            var lastSeen = sources.Count > 0 ? sources.Max(s => s.LastSeenAt) : DateTimeOffset.UtcNow;

            // ReinforcementCount = sum of source counts; singleton merge (1 source) preserves its count
            var reinforcementCount = sources.Count > 0 ? sources.Sum(s => s.ReinforcementCount) : 1;

            // LLM-provided importance wins; otherwise carry forward max from sources
            var importance = applied.Importance
                ?? (sources.Count > 0 ? sources.Max(s => s.ImportanceScore) : 0.5f);

            var mergedMetadata = MergeSubjectTimeMetadata(sources);

            // Provenance. The source text is not copied here — the sources are archived rather
            // than deleted, so they stay retrievable by these IDs for the retention window and
            // duplicating their prose would only give a later pass more to re-embellish.
            if (sources.Count > 0)
            {
                var withProvenance = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (mergedMetadata is not null)
                    foreach (var (key, value) in mergedMetadata)
                        withProvenance[key] = value;

                withProvenance[MergedFromKey] = string.Join(",", sources.Select(s => s.Id));
                withProvenance[MergedAtKey] = DateTimeOffset.UtcNow.ToString("O");

                // Merged text is no more trusted than its weakest source, so a merge cannot
                // launder an inferred fact into a trusted one.
                mergedMetadata = MemoryProvenance.With(withProvenance,
                    MemoryProvenance.LeastTrusted(sources.Select(s => MemoryProvenance.Get(s.Metadata))));
            }

            var entry = new MemoryEntry(
                Id: Guid.NewGuid().ToString("N")[..12],
                Content: applied.Content.Trim(),
                Category: string.IsNullOrWhiteSpace(applied.Category) ? null : applied.Category.Trim(),
                Tags: applied.Tags ?? [],
                CreatedAt: firstSeen,
                UpdatedAt: DateTimeOffset.UtcNow,
                Metadata: mergedMetadata,
                ImportanceScore: Math.Clamp(importance, 0f, 1f))
            {
                LastSeenAt = lastSeen,
                ReinforcementCount = reinforcementCount
            };

            // A merge that restates a live entry verbatim would otherwise leave two identical
            // copies for the next cycle's fold. Its own sources are excluded, so a merge that
            // keeps one source's text still lands as a new entry, and so is anything already
            // due to be archived — folding into an entry about to be retired would orphan it.
            var foldTarget = await FindExactDuplicateAsync(
                entry,
                new HashSet<string>(sourceIds.Concat(archiveReasons.Keys), StringComparer.OrdinalIgnoreCase),
                ct);

            if (foldTarget is not null)
            {
                var absorbed = FoldMergeIntoExisting(foldTarget, entry, sources, DateTimeOffset.UtcNow);
                await _memory.SaveAsync(absorbed, ct);
                saved++;
                foldTargets.Add(foldTarget.Id);

                // A later merge in this pass may name the target as a source; its arithmetic
                // must start from the folded counters, not the pre-fold snapshot.
                if (byId.ContainsKey(foldTarget.Id))
                    byId[foldTarget.Id] = absorbed;

                _logger.LogInformation(
                    "DreamService: merge of [{Sources}] folded into existing {Id} — identical text ({Category}, reinforced={Count}×): {Content}",
                    string.Join(", ", sources.Select(s => s.Id)), foldTarget.Id,
                    foldTarget.Category ?? "(none)", absorbed.ReinforcementCount, foldTarget.Content);

                foreach (var srcId in sourceIds)
                    if (byId.ContainsKey(srcId))
                        archiveReasons[srcId] = $"{MergedIntoReasonPrefix}{foldTarget.Id}";

                continue;
            }

            await _memory.SaveAsync(entry);
            saved++;
            _logger.LogDebug("DreamService: saved entry {Id} ({Category}, importance={Importance:F2}, reinforced={Count}×): {Content}",
                entry.Id, entry.Category ?? "(none)", entry.ImportanceScore, entry.ReinforcementCount, entry.Content);

            // Now that the replacement exists, its sources can be retired.
            foreach (var srcId in sourceIds)
                if (byId.ContainsKey(srcId))
                    archiveReasons[srcId] = $"{MergedIntoReasonPrefix}{entry.Id}";
        }

        // Standalone removals (ephemeral content the LLM flagged) that no merge accounted for.
        // Unlike a merge, this discards a fact with nothing put in its place, so the
        // high-value floor applies: an entry the agent has re-observed many times, or scored
        // as core, is not something to drop on one model's say-so. Such entries can still be
        // merged — their content survives that, and the coverage check enforces it.
        foreach (var id in result.ToDelete ?? [])
        {
            if (!byId.TryGetValue(id, out var candidate) || archiveReasons.ContainsKey(id))
                continue;

            if (rejectedMergeSources.Contains(id))
                continue;

            if (foldTargets.Contains(id))
            {
                _logger.LogInformation(
                    "DreamService: ignored prune of {Id} — a merge in this pass was folded into it", id);
                continue;
            }

            // A reopened settled cluster is back to re-ask one question — are these the same
            // fact? — not to put its members in front of a deletion decision again.
            if (candidates.MergeOnlyIds.Contains(id))
            {
                mergeOnlyRefused++;
                _logger.LogInformation(
                    "DreamService: ignored prune of {Id} — reopened duplicate cluster is merge-only: {Content}",
                    candidate.Id, candidate.Content);
                continue;
            }

            if (IsProtectedFromPruning(candidate, _options))
            {
                protectedFromPruning++;
                _logger.LogInformation(
                    "DreamService: refused to prune {Id} ({Category}, importance={Importance:F2}, reinforced={Count}×) — above the high-value floor: {Content}",
                    candidate.Id, candidate.Category ?? "(none)", candidate.ImportanceScore,
                    candidate.ReinforcementCount, candidate.Content);
                continue;
            }

            archiveReasons[id] = EphemeralArchiveReason;
        }

        foreach (var (id, reason) in archiveReasons)
        {
            // Archive, never delete. Consolidation is automated judgment applied in bulk to
            // content that has no other copy; a wrong call here should cost recall until
            // someone notices, not the fact itself. The retention purge does the real
            // deleting, on a delay long enough to notice.
            await _memory.ArchiveAsync(id, reason, ct);
            deleted++;
        }

        // Only survivors of a pass that actually ran get stamped. A failed LLM call returns
        // earlier, so a bad cycle never marks the corpus reviewed.
        await StampReviewedAsync(
            eligible.Select(e => e.Id).Where(id => !archiveReasons.ContainsKey(id)),
            ct);

        var declinedClusters = await StampDeclinedAsync(
            candidates.OfferedClusters, archiveReasons, foldTargets, ct);

        if (rejectedMerges > 0 || protectedFromPruning > 0 || repairedMerges > 0 || mergeOnlyRefused > 0)
            _logger.LogInformation(
                "DreamService: consolidation safeguards fired — {Rejected} merge(s) rejected for dropping specifics, " +
                "{Repaired} merge(s) repaired, {Protected} entry(s) protected from pruning, " +
                "{MergeOnly} prune(s) of reopened duplicates ignored",
                rejectedMerges, repairedMerges, protectedFromPruning, mergeOnlyRefused);

        // Recorded only on a pass that actually reviewed something. A disabled pass, an empty
        // corpus, nothing eligible or a failed LLM call all return earlier, so the minimum
        // interval measures time between real consolidations rather than between cycles.
        _passLedger?.Record(ConsolidationLedgerPassName, ConsolidationLedgerFingerprint, _clock.Now);

        var createdSinceLastRun = previousRunAt is { } since
            ? all.Count(e => e.CreatedAt > since)
            : 0;

        // One line per completed pass, carrying the numbers that say whether the corpus is
        // converging or churning. Before this, "828 live entries" and "885 archived by merge"
        // had to be reconstructed off the volume after the fact.
        _logger.LogInformation(
            "DreamService: consolidation summary — live {Live}, reviewed {Reviewed}, created since last run {Created}, " +
            "merged {Merged}, repaired {Repaired}, rejected {Rejected}, ephemeral {Ephemeral}, protected {Protected}, " +
            "duplicate clusters reopened {Reopened}, declined {Declined}",
            all.Count, eligible.Count, createdSinceLastRun, saved, repairedMerges, rejectedMerges,
            archiveReasons.Count(r => r.Value == EphemeralArchiveReason),
            protectedFromPruning, candidates.ReopenedClusters, declinedClusters);

        return (deleted, saved);
    }

    /// <summary>
    /// Archive reason for an entry consolidation dropped outright rather than merging. A constant
    /// because the summary line counts these apart from merge sources.
    /// </summary>
    internal const string EphemeralArchiveReason = "flagged ephemeral by consolidation";

    /// <summary>Ledger pass name for the consolidation minimum-interval gate.</summary>
    internal const string ConsolidationLedgerPassName = "memory consolidation";

    /// <summary>
    /// Sentinel fingerprint for the consolidation ledger entry. The ledger's gate compares a
    /// fingerprint and then a time floor; feeding it a constant collapses it to the pure time
    /// gate this pass wants, without a second mechanism that would then need its own persistence
    /// and its own restart behaviour.
    /// </summary>
    internal const string ConsolidationLedgerFingerprint = "completed";

    /// <summary>
    /// Asks the model to restore the specifics a merge dropped, keeping everything else. Returns
    /// the revised text, or <c>null</c> when the pass produced nothing usable.
    /// </summary>
    /// <remarks>
    /// Deliberately ungated by the change-gate ledger: the input is one rejected merge, which is
    /// different every time it is asked about, and a gate keyed on it would never fire anyway
    /// while adding a way for a repair to be silently skipped.
    /// </remarks>
    private async Task<string?> TryRepairMergeAsync(
        List<MemoryEntry> sources,
        string rejectedContent,
        IReadOnlyList<string> missing,
        CancellationToken ct)
    {
        var result = await InvokeDreamPassAsync<MergeRepairResultDto>(
            "memory merge repair",
            BuiltInMergeRepairDirective,
            BuildMergeRepairPrompt(sources, rejectedContent, missing),
            ct);

        var content = result?.Content?.Trim();
        return string.IsNullOrWhiteSpace(content) ? null : content;
    }

    /// <summary>
    /// Builds the merge-repair user message: the rejected text, the sources it was built from,
    /// and the exact strings it dropped. Pure so the prompt can be asserted without an LLM.
    /// </summary>
    internal static string BuildMergeRepairPrompt(
        IReadOnlyList<MemoryEntry> sources,
        string rejectedContent,
        IReadOnlyList<string> missing)
    {
        var sb = new StringBuilder();
        sb.AppendLine("A proposed merged memory entry dropped details its sources carried. Restore them.");
        sb.AppendLine();
        sb.AppendLine("## Proposed merged text");
        sb.AppendLine(rejectedContent.Trim());
        sb.AppendLine();
        sb.AppendLine("## Source entries it was built from");
        for (var i = 0; i < sources.Count; i++)
            sb.AppendLine($"{i + 1}. {sources[i].Content}");
        sb.AppendLine();
        sb.AppendLine("## Missing — each must appear verbatim in your revision");
        foreach (var specific in missing)
            sb.AppendLine($"- {specific}");

        return sb.ToString();
    }

    private sealed record MergeRepairResultDto(string? Content);

    private const string BuiltInMergeRepairDirective = """
        You are repairing a merged memory entry that dropped specific details its sources carried.

        Rules:
        - Every string in the "Missing" list MUST appear verbatim in your revision.
        - Keep everything the proposed merged text already says. You are adding back what it lost,
          not rewriting it.
        - Do not add any fact that is not in the proposed text or in the source entries.
        - Keep it a single coherent memory entry, as concise as restoring the details allows.

        Return ONLY valid JSON in this shape and nothing else:
        { "content": "the repaired merged entry" }
        """;

    internal async Task ConsolidateSkillsAsync(CancellationToken ct)
    {
        var all = await _skillStore!.ListAsync();
        var protectedNames = ProtectedSkillNames(all);

        // Prune skills that have not been used in 18 months
        var threshold = DateTimeOffset.UtcNow.AddMonths(-18);
        var pruned = 0;
        var requiredSomewhere = await RequiredSkillNamesAsync(all);
        foreach (var skill in all)
        {
            if (protectedNames.Contains(skill.Name))
                continue;

            // #910: a skill another skill or a scheduled task requires is in use as shared rules.
            if (requiredSomewhere.Contains(skill.Name))
                continue;

            var lastActivity = skill.LastUsedAt ?? skill.UpdatedAt ?? skill.CreatedAt;
            if (lastActivity < threshold)
            {
                await _skillStore!.DeleteAsync(skill.Name);
                pruned++;
                _logger.LogInformation(
                    "DreamService: pruned stale skill '{Name}' (last activity: {Date})",
                    skill.Name, lastActivity);
            }
        }

        if (pruned > 0)
            all = await _skillStore!.ListAsync();

        // Code-owned tool guides are maintained in code (#699): the LLM never sees them, so it
        // can't merge, rewrite or delete them.
        all = all.Where(s => !protectedNames.Contains(s.Name)).ToList();

        if (all.Count < 2)
        {
            _logger.LogInformation(
                "DreamService: only {Count} skill(s) — nothing to consolidate; skipping",
                all.Count);
            return;
        }

        _logger.LogDebug("DreamService: fetched {Count} skills for consolidation", all.Count);

        // Load recent usage events and build annotation maps
        var usageEvents = _skillUsageStore is not null
            ? await _skillUsageStore.QueryRecentAsync(DateTimeOffset.UtcNow.AddDays(-30), maxResults: 10000)
            : (IReadOnlyList<SkillInvocationEvent>)Array.Empty<SkillInvocationEvent>();

        var usageCount = usageEvents
            .GroupBy(e => e.SkillName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        // Build co-occurrence map: for each session, which skills were invoked together
        var skillsBySession = usageEvents
            .GroupBy(e => e.SessionId)
            .ToDictionary(g => g.Key, g => g.Select(e => e.SkillName).Distinct(StringComparer.OrdinalIgnoreCase).ToList());

        var coOccurrences = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, skills) in skillsBySession)
        {
            var sortedSkills = skills.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
            for (var i = 0; i < sortedSkills.Count; i++)
                for (var j = i + 1; j < sortedSkills.Count; j++)
                {
                    var pair = $"{sortedSkills[i]}|{sortedSkills[j]}";
                    coOccurrences.TryGetValue(pair, out var cnt);
                    coOccurrences[pair] = cnt + 1;
                }
        }

        // Build per-skill co-occurrence list (skills that appear together more than once)
        var coUsed = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (pair, cnt) in coOccurrences.OrderByDescending(p => p.Value))
        {
            var parts = pair.Split('|');
            if (!coUsed.ContainsKey(parts[0])) coUsed[parts[0]] = [];
            if (!coUsed.ContainsKey(parts[1])) coUsed[parts[1]] = [];
            coUsed[parts[0]].Add(parts[1]);
            coUsed[parts[1]].Add(parts[0]);
        }

        var singletonPrefixes = GetSingletonPrefixes(_toolSkillProviders);

        var userMessage = BuildSkillConsolidationUserMessage(
            all, usageCount, coUsed, coOccurrences, singletonPrefixes, DateTimeOffset.UtcNow);

        var result = await InvokeDreamPassAsync<SkillDreamResultDto>(
            "skill consolidation",
            _skillDreamDirective!,
            userMessage,
            ct,
            SkillCorpusFingerprint(all, singletonPrefixes, protectedNames));
        if (result is null) return;

        var deleted = 0;
        var saved = 0;

        // Union of explicit toDelete names and all sourceNames referenced by saved skills,
        // less anything code-owned. Mirrors the exhaustive-deletion contract used for memory
        // consolidation.
        var (toSave, allToDelete) = WithoutCodeOwnedSkills(result, protectedNames, "skill consolidation");

        // Safety guard: refuse to delete skills when nothing is being saved in return.
        // The directive says "never delete without replacement" — enforce it in code so an
        // LLM that violates the rule cannot silently destroy the skill library.
        if (allToDelete.Count > 0 && toSave.Count == 0)
        {
            _logger.LogWarning(
                "DreamService: skill consolidation LLM proposed deleting {Count} skill(s) with no replacements — refusing to execute (possible LLM directive violation)",
                allToDelete.Count);
            return;
        }

        // Capture attached resources from sources BEFORE deletion. By default the
        // merge unions all attachments from the source skills onto the merged skill;
        // the LLM can narrow this via dto.Resources (an allowlist of filenames).
        // Without this capture step, merges into a new name silently destroy attached
        // wisps and scripts since FileSkillStore's manifest-preserve only fires when
        // the destination already exists on disk.
        var capturedResourcesByDto = new Dictionary<string, IReadOnlyList<SkillResourceInput>>(StringComparer.OrdinalIgnoreCase);
        foreach (var dto in toSave)
        {
            if (string.IsNullOrWhiteSpace(dto.Name) || dto.SourceNames is null || dto.SourceNames.Count == 0)
                continue;
            var captured = await CaptureResourceInputsAsync(dto.SourceNames, dto.Resources, ct);
            if (captured.Count > 0)
                capturedResourcesByDto[dto.Name.Trim()] = captured;
        }

        foreach (var name in allToDelete)
        {
            await _skillStore!.DeleteAsync(name);
            deleted++;
            _logger.LogDebug("DreamService: deleted skill '{Name}'", name);
        }

        // Carry forward the earliest CreatedAt and most recent LastUsedAt from merged source skills
        var createdAtByName = all.ToDictionary(
            s => s.Name, s => s.CreatedAt,
            StringComparer.OrdinalIgnoreCase);

        var lastUsedAtByName = all.ToDictionary(
            s => s.Name, s => s.LastUsedAt,
            StringComparer.OrdinalIgnoreCase);

        // A merge doesn't look at the server's schema, so it can't make an mcp/{server} skill any
        // fresher than its sources: carry their baseline forward (#615).
        var baselineByName = all.ToDictionary(
            s => s.Name, s => s.SurfaceBaseline,
            StringComparer.OrdinalIgnoreCase);

        // #910: requires links are kept through a merge (the merged skill requires what its
        // sources did), and links to a merged-away name are pointed at the merged skill.
        var requiresByName = all.ToDictionary(
            s => s.Name, s => s.Requires,
            StringComparer.OrdinalIgnoreCase);
        var mergedInto = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dto in toSave)
        {
            if (string.IsNullOrWhiteSpace(dto.Name) || string.IsNullOrWhiteSpace(dto.Content))
                continue;

            var sourceNames = dto.SourceNames ?? [];
            var minCreatedAt = sourceNames.Count > 0
                ? sourceNames
                    .Where(createdAtByName.ContainsKey)
                    .Select(n => createdAtByName[n])
                    .DefaultIfEmpty(DateTimeOffset.UtcNow)
                    .Min()
                : DateTimeOffset.UtcNow;

            var maxLastUsedAt = sourceNames.Count > 0
                ? sourceNames
                    .Where(n => lastUsedAtByName.ContainsKey(n) && lastUsedAtByName[n].HasValue)
                    .Select(n => lastUsedAtByName[n])
                    .DefaultIfEmpty(null)
                    .Max()
                : null;

            var seeAlso = dto.SeeAlso?
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n.Trim())
                .ToList();

            var mergedName = dto.Name.Trim();
            var requires = MergedRequires(mergedName, dto.Requires, sourceNames, requiresByName);
            foreach (var source in sourceNames)
            {
                if (!string.IsNullOrWhiteSpace(source))
                    mergedInto[source.Trim()] = mergedName;
            }

            var skill = new Skill(
                Name: mergedName,
                Summary: dto.Summary?.Trim() ?? string.Empty,
                Content: dto.Content.Trim(),
                CreatedAt: minCreatedAt,
                UpdatedAt: DateTimeOffset.UtcNow,
                LastUsedAt: maxLastUsedAt,
                SeeAlso: seeAlso is { Count: > 0 } ? seeAlso : null,
                SurfaceBaseline: CarriedSurfaceBaseline(dto.Name.Trim(), sourceNames, baselineByName),
                Requires: requires.Count > 0 ? requires : null);

            if (capturedResourcesByDto.TryGetValue(skill.Name, out var carriedResources))
            {
                await _skillStore!.SaveAsync(skill, carriedResources.ToList());
                _logger.LogDebug("DreamService: saved merged skill '{Name}' with {Count} carried resource(s) (seeAlso: {SeeAlso})",
                    skill.Name, carriedResources.Count,
                    skill.SeeAlso is { Count: > 0 } ? string.Join(", ", skill.SeeAlso) : "none");
            }
            else
            {
                await _skillStore!.SaveAsync(skill);
                _logger.LogDebug("DreamService: saved merged skill '{Name}' (seeAlso: {SeeAlso})",
                    skill.Name, skill.SeeAlso is { Count: > 0 } ? string.Join(", ", skill.SeeAlso) : "none");
            }
            saved++;
        }

        // #910: links to a deleted name follow it into the skill it was merged into, or go away.
        foreach (var name in allToDelete)
        {
            var newName = mergedInto.GetValueOrDefault(name);
            if (newName is not null && newName.Equals(name, StringComparison.OrdinalIgnoreCase))
                continue;
            await RewriteSkillReferencesAsync(name, newName);
        }

        await OptimizeSkillsAsync(ct);

        _logger.LogInformation(
            "DreamService: skill consolidation complete — {Deleted} deleted, {Saved} saved",
            deleted, saved);
    }

    /// <summary>
    /// The requires list of merged skill <paramref name="mergedName"/>: what the LLM proposed plus
    /// what each source and the skill itself required before (#910), without the merged names.
    /// </summary>
    internal static IReadOnlyList<string> MergedRequires(
        string mergedName,
        IReadOnlyList<string>? proposed,
        IReadOnlyList<string> sourceNames,
        IReadOnlyDictionary<string, IReadOnlyList<string>?> requiresByName)
    {
        var merged = new HashSet<string>(sourceNames.Select(n => n.Trim()), StringComparer.OrdinalIgnoreCase) { mergedName };
        var carried = sourceNames.Append(mergedName)
            .SelectMany(n => requiresByName.GetValueOrDefault(n.Trim()) ?? []);
        return SkillRequires.Clean((proposed ?? []).Concat(carried))
            .Where(n => !merged.Contains(n))
            .ToList();
    }

    /// <summary>
    /// Points stored requires links (skills and scheduled tasks, #910) at <paramref name="newName"/>,
    /// or removes them when it is null, and logs what changed. Never throws.
    /// </summary>
    private async Task RewriteSkillReferencesAsync(string oldName, string? newName)
    {
        try
        {
            var skills = await SkillRequires.RewriteReferencesAsync(_skillStore!, oldName, newName);
            var tasks = _scheduledTaskStore is not null
                ? await ScheduledTaskSkills.RewriteReferencesAsync(_scheduledTaskStore, oldName, newName)
                : [];
            if (skills.Count + tasks.Count > 0)
            {
                _logger.LogInformation(
                    "DreamService: links to skill '{Old}' {Action} in skills [{Skills}] and tasks [{Tasks}]",
                    oldName, newName is null ? "removed (skill deleted)" : $"now point at '{newName}'",
                    string.Join(", ", skills), string.Join(", ", tasks));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "DreamService: updating links to skill '{Old}' failed", oldName);
        }
    }

    /// <summary>
    /// Names some skill's <see cref="Skill.Requires"/> or some scheduled task's skills list (#910)
    /// links to. The stale prune keeps them.
    /// </summary>
    private async Task<HashSet<string>> RequiredSkillNamesAsync(IReadOnlyList<Skill> all)
    {
        var names = new HashSet<string>(
            all.SelectMany(s => s.Requires ?? []), StringComparer.OrdinalIgnoreCase);
        if (_scheduledTaskStore is not null)
        {
            try
            {
                foreach (var task in await _scheduledTaskStore.ListAsync())
                    names.UnionWith(task.Skills ?? []);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "DreamService: reading scheduled tasks' skills failed");
            }
        }
        return names;
    }

    /// <summary>
    /// The surface baseline a merged or rewritten <paramref name="targetName"/> inherits from its
    /// sources (and from itself, when it is rewritten in place). Only sources documenting the
    /// same MCP server count. If any of them has no baseline the result has none — merged-in
    /// text of unknown provenance makes the whole skill unknown; otherwise the oldest baseline
    /// wins, so a merge never reads fresher than its stalest input.
    /// </summary>
    internal static SkillSurfaceBaseline? CarriedSurfaceBaseline(
        string targetName,
        IEnumerable<string> sourceNames,
        IReadOnlyDictionary<string, SkillSurfaceBaseline?> baselineByName)
    {
        if (!McpSkillNames.TryGetServerName(targetName, out var server))
            return null;

        var candidates = sourceNames
            .Append(targetName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(n => baselineByName.ContainsKey(n)
                        && McpSkillNames.TryGetServerName(n, out var s)
                        && string.Equals(s, server, StringComparison.OrdinalIgnoreCase))
            .Select(n => baselineByName[n])
            .ToList();

        if (candidates.Count == 0 || candidates.Any(b => b is null))
            return null;

        return candidates.MinBy(b => b!.RecordedAt);
    }

    // ── Code-owned skills (#699) ──────────────────────────────────────────────

    /// <summary>
    /// Skill names no dream pass may create, rewrite, merge or delete: every registered tool
    /// guide plus any skill flagged <see cref="Skill.CodeOwned"/>.
    /// </summary>
    private HashSet<string> ProtectedSkillNames(IEnumerable<Skill> skills) =>
        CodeOwnedSkills.Names(_toolSkillProviders.Select(p => p.Name), skills);

    private void LogCodeOwnedRefusal(string passName, string skillName) =>
        _logger.LogWarning(
            "DreamService: {Pass} refused to change code-owned skill '{Name}'", passName, skillName);

    /// <summary>
    /// Strips code-owned names out of a consolidation or optimization result: a save under a
    /// protected name is dropped, protected names leave every <c>sourceNames</c> list, and they
    /// never reach the deletion set. A source consumed only by a dropped save keeps its skill,
    /// since its replacement was the save that was refused. Returns the saves to apply and the
    /// names to delete (explicit deletions plus the kept saves' sources).
    /// </summary>
    private (List<SkillDreamEntryDto> ToSave, HashSet<string> ToDelete) WithoutCodeOwnedSkills(
        SkillDreamResultDto result, IReadOnlySet<string> protectedNames, string passName)
    {
        var toSave = new List<SkillDreamEntryDto>();
        var refusedSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var refused = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dto in result.ToSave ?? [])
        {
            if (dto.Name is not null && protectedNames.Contains(dto.Name.Trim()))
            {
                refused.Add(dto.Name.Trim());
                refusedSources.UnionWith(dto.SourceNames ?? []);
                continue;
            }

            if (dto.SourceNames is { Count: > 0 } sources && sources.Any(n => protectedNames.Contains(n.Trim())))
            {
                refused.UnionWith(sources.Where(n => protectedNames.Contains(n.Trim())).Select(n => n.Trim()));
                toSave.Add(dto with { SourceNames = sources.Where(n => !protectedNames.Contains(n.Trim())).ToList() });
                continue;
            }

            toSave.Add(dto);
        }

        var toDelete = new HashSet<string>(result.ToDelete ?? [], StringComparer.OrdinalIgnoreCase);
        var keptSources = new HashSet<string>(
            toSave.SelectMany(d => d.SourceNames ?? []), StringComparer.OrdinalIgnoreCase);
        toDelete.UnionWith(keptSources);
        toDelete.RemoveWhere(n => refusedSources.Contains(n) && !keptSources.Contains(n));

        foreach (var name in toDelete.Where(n => protectedNames.Contains(n.Trim())).ToList())
        {
            refused.Add(name.Trim());
            toDelete.Remove(name);
        }

        foreach (var name in refused)
            LogCodeOwnedRefusal(passName, name);

        return (toSave, toDelete);
    }

    /// <summary>
    /// Loads the built-in skill consolidation and optimization directives without reading
    /// any directive files, so tests can drive the skill passes directly.
    /// </summary>
    internal void UseBuiltInSkillDirectives()
    {
        _skillDreamDirective = BuiltInSkillDirective;
        _skillOptimizeDirective = BuiltInSkillOptimizeDirective;
    }

    /// <summary>
    /// Identifies skills associated with poor-quality sessions and asks the LLM to improve them.
    /// Skipped when the skill usage store or feedback store is unavailable, or no at-risk skills are found.
    /// </summary>
    internal async Task OptimizeSkillsAsync(CancellationToken ct)
    {
        if (_skillUsageStore is null || _feedbackStore is null || _skillOptimizeDirective is null)
            return;

        var allSkills = await _skillStore!.ListAsync();
        var protectedNames = ProtectedSkillNames(allSkills);

        var since = DateTimeOffset.UtcNow.AddDays(-30);

        var usageEvents = await _skillUsageStore.QueryRecentAsync(since, maxResults: 10000);
        if (usageEvents.Count == 0)
        {
            _logger.LogDebug("DreamService: no skill usage events in last 30 days; skipping optimization pass");
            return;
        }

        var recentFeedback = await _feedbackStore.QueryRecentAsync(since, maxResults: 1000);

        // Sessions that invoked at least one skill
        var sessionsWithSkills = usageEvents
            .Select(e => e.SessionId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Mark sessions as at-risk if they have Correction signals or poor/fair SessionSummary
        var atRiskSessions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var feedbackBySession = new Dictionary<string, List<FeedbackEntry>>(StringComparer.OrdinalIgnoreCase);

        foreach (var fb in recentFeedback)
        {
            if (!sessionsWithSkills.Contains(fb.SessionId)) continue;

            if (!feedbackBySession.TryGetValue(fb.SessionId, out var list))
            {
                list = [];
                feedbackBySession[fb.SessionId] = list;
            }
            list.Add(fb);

            if (fb.SignalType is FeedbackSignalType.Correction or FeedbackSignalType.UserThumbsDown)
                atRiskSessions.Add(fb.SessionId);
            else if (fb.SignalType == FeedbackSignalType.SessionSummary && IsLowQualitySessionSummary(fb))
                atRiskSessions.Add(fb.SessionId);
        }

        // Tool-retry signal: sessions that called the same tool repeatedly with different args
        // until one succeeded indicate the guiding skill left an ambiguity. The arg pair
        // (failed → succeeded) is exactly the context the optimizer needs to tighten the skill.
        var toolRetryNotesBySession =
            await DetectToolRetrySessionsAsync(sessionsWithSkills, since);
        foreach (var sessionId in toolRetryNotesBySession.Keys)
            atRiskSessions.Add(sessionId);

        if (atRiskSessions.Count == 0)
        {
            _logger.LogDebug("DreamService: no at-risk sessions found; skipping optimization pass");
            return;
        }

        // Collect at-risk skill names from those sessions. Code-owned tool guides are
        // maintained in code (#699) and never offered for a rewrite.
        var atRiskSkillNames = usageEvents
            .Where(e => atRiskSessions.Contains(e.SessionId))
            .Select(e => e.SkillName)
            .Where(n => !protectedNames.Contains(n))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Load full content of at-risk skills
        var atRiskSkills = new List<Skill>();
        foreach (var name in atRiskSkillNames)
        {
            var skill = await _skillStore!.GetAsync(name);
            if (skill is not null)
                atRiskSkills.Add(skill);
        }

        // Also include structurally sparse skills for proactive review, even without failure signals.
        // A sparse skill (very short content, not brand-new) may have been recalled many times
        // but never actually improved — the agent should add examples or steps.
        var sparseCutoff = DateTimeOffset.UtcNow.AddDays(-7);
        var sparseSkills = allSkills
            .Where(s => s.Content.Length < 200 && s.CreatedAt < sparseCutoff
                        && !atRiskSkillNames.Contains(s.Name)
                        && !protectedNames.Contains(s.Name))
            .ToList();

        if (atRiskSkills.Count == 0 && sparseSkills.Count == 0)
        {
            _logger.LogDebug("DreamService: no at-risk or sparse skills found; skipping optimization pass");
            return;
        }

        _logger.LogInformation(
            "DreamService: optimization pass — {SkillCount} at-risk skill(s) from {SessionCount} at-risk session(s), {SparseCount} sparse skill(s)",
            atRiskSkills.Count, atRiskSessions.Count, sparseSkills.Count);

        // Build the optimization prompt
        var userMessage = new StringBuilder();
        userMessage.AppendLine($"The following skill(s) need review.");
        userMessage.AppendLine("At-risk skills were used in sessions with quality problems; improve them based on failure context.");
        userMessage.AppendLine("Sparse skills have minimal content and should be expanded with concrete examples or steps.");
        userMessage.AppendLine();

        foreach (var skill in atRiskSkills)
        {
            var attachedAnnotation = FormatAttachedAnnotation(skill.Manifest);
            userMessage.AppendLine($"## Skill: {skill.Name}{attachedAnnotation}");
            const int OptimizeCap = 800;
            var displayContent = skill.Content.Length > OptimizeCap
                ? skill.Content[..OptimizeCap] + "\n[... truncated ...]"
                : skill.Content;
            userMessage.AppendLine(displayContent);
            userMessage.AppendLine();

            // Gather feedback from sessions that used this skill and were at-risk
            var sessionsUsingSkill = usageEvents
                .Where(e => e.SkillName.Equals(skill.Name, StringComparison.OrdinalIgnoreCase) && atRiskSessions.Contains(e.SessionId))
                .Select(e => e.SessionId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var relevantFeedback = sessionsUsingSkill
                .Where(feedbackBySession.ContainsKey)
                .SelectMany(s => feedbackBySession[s])
                .ToList();

            if (relevantFeedback.Count > 0)
            {
                userMessage.AppendLine("### Associated failure context:");
                foreach (var fb in relevantFeedback)
                {
                    var detail = string.IsNullOrWhiteSpace(fb.Detail) ? string.Empty : $" — \"{fb.Detail}\"";
                    userMessage.AppendLine($"- [{fb.SignalType}] {fb.Summary}{detail}");
                }
                userMessage.AppendLine();
            }

            // Tool-retry context: failed→succeeded arg pairs from sessions that used this skill.
            // These show exactly which ambiguity in the skill caused costly retries.
            var retryNotesForSkill = sessionsUsingSkill
                .Where(toolRetryNotesBySession.ContainsKey)
                .SelectMany(s => toolRetryNotesBySession[s])
                .ToList();

            if (retryNotesForSkill.Count > 0)
            {
                userMessage.AppendLine("### Tool retry-until-success patterns (skill ambiguity signals):");
                foreach (var note in retryNotesForSkill)
                    userMessage.AppendLine($"- {note}");
                userMessage.AppendLine();
                userMessage.AppendLine(
                    "Consider tightening the skill to specify the verified argument value(s) above, " +
                    "replacing any hedging language (\"typically X and sometimes Y\") with the concrete answer.");
                userMessage.AppendLine();
            }
        }

        // Add sparse skills with a structural review context (no failure context, just expansion needed)
        if (sparseSkills.Count > 0)
        {
            userMessage.AppendLine("## Sparse skills (need expansion — add examples, steps, or clarifying detail):");
            userMessage.AppendLine();
            foreach (var skill in sparseSkills)
            {
                var attachedAnnotation = FormatAttachedAnnotation(skill.Manifest);
                userMessage.AppendLine($"## Skill: {skill.Name} [SPARSE]{attachedAnnotation}");
                userMessage.AppendLine(skill.Content);
                userMessage.AppendLine();
                userMessage.AppendLine("### Review note: This skill has minimal content. Expand it with concrete steps, examples, and edge cases.");
                userMessage.AppendLine();
            }
        }

        var result = await InvokeDreamPassAsync<SkillDreamResultDto>(
            "skill optimization",
            _skillOptimizeDirective,
            userMessage.ToString(),
            ct,
            // Watermarked on the usage and feedback logs it reads, not on the at-risk set derived
            // from them: that set is computed over a rolling 30-day window and drifts on its own.
            CorpusFingerprint([
                "usage:" + EventWatermarkFingerprint(usageEvents.Select(e => e.Timestamp)),
                "feedback:" + EventWatermarkFingerprint(recentFeedback.Select(f => f.Timestamp)),
            ]));
        if (result is null) return;

        var deleted = 0;
        var saved = 0;

        var (toSave, allToDelete) = WithoutCodeOwnedSkills(result, protectedNames, "skill optimization");

        // Capture attachments BEFORE deletion so the improved skill carries them
        // forward. Optimize is the surgical-prose path — it rewrites content for
        // the same name — but the source must be deleted first so the new save
        // takes the slot. Without this capture the rewrite orphans every
        // attached wisp and script.
        var capturedResourcesByDto = new Dictionary<string, IReadOnlyList<SkillResourceInput>>(StringComparer.OrdinalIgnoreCase);
        foreach (var dto in toSave)
        {
            if (string.IsNullOrWhiteSpace(dto.Name) || dto.SourceNames is null || dto.SourceNames.Count == 0)
                continue;
            var captured = await CaptureResourceInputsAsync(dto.SourceNames, dto.Resources, ct);
            if (captured.Count > 0)
                capturedResourcesByDto[dto.Name.Trim()] = captured;
        }

        // Rewording a skill doesn't re-verify it against its MCP server; keep the baseline (#615).
        var beforeOptimize = await _skillStore!.ListAsync();
        var baselineByName = beforeOptimize
            .ToDictionary(s => s.Name, s => s.SurfaceBaseline, StringComparer.OrdinalIgnoreCase);
        // #910: rewording keeps the skill's requires links.
        var requiresByName = beforeOptimize
            .ToDictionary(s => s.Name, s => s.Requires, StringComparer.OrdinalIgnoreCase);
        var rewrittenAs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var name in allToDelete)
        {
            await _skillStore!.DeleteAsync(name);
            deleted++;
            _logger.LogDebug("DreamService: optimization deleted skill '{Name}'", name);
        }

        var createdAtByName = (await _skillStore!.ListAsync())
            .ToDictionary(s => s.Name, s => s.CreatedAt, StringComparer.OrdinalIgnoreCase);

        foreach (var dto in toSave)
        {
            if (string.IsNullOrWhiteSpace(dto.Name) || string.IsNullOrWhiteSpace(dto.Content))
                continue;

            var sourceNames = dto.SourceNames ?? [];
            var minCreatedAt = sourceNames.Count > 0
                ? sourceNames
                    .Where(createdAtByName.ContainsKey)
                    .Select(n => createdAtByName[n])
                    .DefaultIfEmpty(DateTimeOffset.UtcNow)
                    .Min()
                : DateTimeOffset.UtcNow;

            var optimizedName = dto.Name.Trim();
            var requires = MergedRequires(optimizedName, dto.Requires, sourceNames, requiresByName);
            foreach (var source in sourceNames)
            {
                if (!string.IsNullOrWhiteSpace(source))
                    rewrittenAs[source.Trim()] = optimizedName;
            }

            var skill = new Skill(
                Name: optimizedName,
                Summary: dto.Summary?.Trim() ?? string.Empty,
                Content: dto.Content.Trim(),
                CreatedAt: minCreatedAt,
                UpdatedAt: DateTimeOffset.UtcNow,
                LastUsedAt: null,
                SurfaceBaseline: CarriedSurfaceBaseline(dto.Name.Trim(), sourceNames, baselineByName),
                Requires: requires.Count > 0 ? requires : null);

            if (capturedResourcesByDto.TryGetValue(skill.Name, out var carriedResources))
            {
                await _skillStore!.SaveAsync(skill, carriedResources.ToList());
                _logger.LogDebug("DreamService: optimization saved improved skill '{Name}' with {Count} preserved resource(s)",
                    skill.Name, carriedResources.Count);
            }
            else
            {
                await _skillStore!.SaveAsync(skill);
                _logger.LogDebug("DreamService: optimization saved improved skill '{Name}'", skill.Name);
            }
            saved++;
        }

        // #910: links to a renamed or dropped skill follow it, or go away.
        foreach (var name in allToDelete)
        {
            var newName = rewrittenAs.GetValueOrDefault(name);
            if (newName is not null && newName.Equals(name, StringComparison.OrdinalIgnoreCase))
                continue;
            await RewriteSkillReferencesAsync(name, newName);
        }

        _logger.LogInformation(
            "DreamService: skill optimization complete — {Deleted} deleted, {Saved} saved",
            deleted, saved);
    }

    /// <summary>
    /// Scans the conversation log for recurring request patterns that would benefit
    /// from a reusable skill and saves any discovered skills directly to the skill store.
    /// Runs before skill consolidation so that the consolidation pass can deduplicate
    /// any new skills alongside existing ones.
    /// </summary>
    internal async Task RunSkillGapDetectionPassAsync(CancellationToken ct)
    {
        if (_conversationLog is null || _skillStore is null || !_options.SkillGapEnabled)
            return;

        var entries = await _conversationLog.ReadAllAsync();
        if (entries.Count == 0)
        {
            _logger.LogDebug("DreamService: skill gap detection — no log entries; skipping");
            return;
        }

        var existingSkills = await _skillStore.ListAsync();

        _logger.LogInformation(
            "DreamService: skill gap detection pass — {EntryCount} log entries, {SkillCount} existing skills",
            entries.Count, existingSkills.Count);

        // Build user message: turns grouped by session + existing skill catalog
        var userMessage = new StringBuilder();
        userMessage.AppendLine("Review the following conversation log for recurring request patterns:");
        userMessage.AppendLine();

        var bySession = entries
            .GroupBy(e => e.SessionId)
            .ToDictionary(g => g.Key, g => g.ToList());

        foreach (var (sessionId, sessionEntries) in bySession)
        {
            userMessage.AppendLine($"## Session: {sessionId}");
            foreach (var e in sessionEntries)
                userMessage.AppendLine($"[{e.Role}] {e.Content}");
            userMessage.AppendLine();
        }

        if (existingSkills.Count > 0)
        {
            userMessage.AppendLine("## Existing skills (do not duplicate these):");
            foreach (var s in existingSkills)
                userMessage.AppendLine($"- {s.Name}: {s.Summary}");
            userMessage.AppendLine();
        }

        // Append feedback signals correlated with skill usage to surface gap evidence.
        // Sessions with negative feedback where no skill was matched are strong gap indicators;
        // sessions with positive feedback on ad-hoc (no-skill) responses are codification candidates.
        if (_feedbackStore is not null)
        {
            var recentFeedback = await _feedbackStore.QueryRecentAsync(
                since: DateTimeOffset.UtcNow.AddDays(-14),
                maxResults: 200);

            if (recentFeedback.Count > 0)
            {
                // Determine which sessions had a skill invoked
                var sessionsWithSkills = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (_skillUsageStore is not null)
                {
                    var usageEvents = await _skillUsageStore.QueryRecentAsync(
                        DateTimeOffset.UtcNow.AddDays(-14), maxResults: 10000);
                    foreach (var evt in usageEvents)
                        sessionsWithSkills.Add(evt.SessionId);
                }

                var negativeNoSkill = recentFeedback
                    .Where(fb => fb.SignalType is FeedbackSignalType.UserThumbsDown or FeedbackSignalType.Correction
                                 && !sessionsWithSkills.Contains(fb.SessionId))
                    .ToList();

                var positiveNoSkill = recentFeedback
                    .Where(fb => fb.SignalType == FeedbackSignalType.UserThumbsUp
                                 && !sessionsWithSkills.Contains(fb.SessionId))
                    .ToList();

                if (negativeNoSkill.Count > 0)
                {
                    userMessage.AppendLine("## Negative feedback on sessions with NO skill match (strong gap signals):");
                    userMessage.AppendLine("These sessions had quality problems and no existing skill was invoked — a new skill may have helped.");
                    foreach (var fb in negativeNoSkill)
                    {
                        var detail = string.IsNullOrWhiteSpace(fb.Detail) ? string.Empty : $" — \"{fb.Detail}\"";
                        userMessage.AppendLine($"- [{fb.SignalType}] session {fb.SessionId}: {fb.Summary}{detail}");
                    }
                    userMessage.AppendLine();
                    _logger.LogDebug(
                        "DreamService: skill gap — injected {Count} negative-no-skill feedback signal(s)",
                        negativeNoSkill.Count);
                }

                if (positiveNoSkill.Count > 0)
                {
                    userMessage.AppendLine("## Positive feedback on sessions with NO skill match (codification candidates):");
                    userMessage.AppendLine("The agent handled these well without a skill — consider codifying the approach into a reusable skill.");
                    foreach (var fb in positiveNoSkill)
                    {
                        var detail = string.IsNullOrWhiteSpace(fb.Detail) ? string.Empty : $" — \"{fb.Detail}\"";
                        userMessage.AppendLine($"- [{fb.SignalType}] session {fb.SessionId}: {fb.Summary}{detail}");
                    }
                    userMessage.AppendLine();
                    _logger.LogDebug(
                        "DreamService: skill gap — injected {Count} positive-no-skill feedback signal(s)",
                        positiveNoSkill.Count);
                }
            }
        }

        // Compute recurring term frequency across sessions as a stronger proactive signal.
        // Extract the first user message per session as the intent proxy, tokenize, and count
        // terms that appear in 2 or more sessions.
        var sessionFirstMessages = bySession
            .Select(kvp => kvp.Value.FirstOrDefault(e => e.Role == "user")?.Content ?? string.Empty)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .ToList();

        if (sessionFirstMessages.Count >= 2)
        {
            var termFreq = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var msg in sessionFirstMessages)
            {
                var tokens = msg.ToLowerInvariant()
                    .Split([' ', '\n', '\t', ',', '.', '!', '?', ';', ':', '(', ')', '[', ']'],
                        StringSplitOptions.RemoveEmptyEntries)
                    .Where(t => t.Length >= 4)
                    .Distinct(StringComparer.OrdinalIgnoreCase);
                foreach (var token in tokens)
                {
                    termFreq.TryGetValue(token, out var cnt);
                    termFreq[token] = cnt + 1;
                }
            }

            var recurringTerms = termFreq
                .Where(kvp => kvp.Value >= 2)
                .OrderByDescending(kvp => kvp.Value)
                .Take(15)
                .ToList();

            if (recurringTerms.Count > 0)
            {
                userMessage.AppendLine("## Recurring topics across sessions (term frequency ≥ 2 sessions):");
                userMessage.AppendLine("Use these as stronger signals — high-frequency terms indicate recurring user needs.");
                foreach (var (term, count) in recurringTerms)
                    userMessage.AppendLine($"- \"{term}\": {count} session(s)");
                userMessage.AppendLine();
                _logger.LogDebug(
                    "DreamService: skill gap — {Count} recurring term(s) injected as pattern-frequency signal",
                    recurringTerms.Count);
            }
        }

        var result = await InvokeDreamPassAsync<SkillGapResultDto>(
            "skill gap",
            _skillGapDirective ?? BuiltInSkillGapDirective,
            userMessage.ToString(),
            ct);
        if (result is null) return;
        var saved = 0;
        var protectedNames = ProtectedSkillNames(existingSkills);

        foreach (var dto in result?.ToSave ?? [])
        {
            if (string.IsNullOrWhiteSpace(dto.Name) || string.IsNullOrWhiteSpace(dto.Content))
                continue;

            if (protectedNames.Contains(dto.Name.Trim()))
            {
                LogCodeOwnedRefusal("skill gap", dto.Name.Trim());
                continue;
            }

            // A name collision overwrites the skill; keep its baseline rather than dropping a stale
            // mcp/{server} skill back to unknown (#615).
            var collided = await _skillStore.GetAsync(dto.Name.Trim());

            var skill = new Skill(
                Name: dto.Name.Trim(),
                Summary: dto.Summary?.Trim() ?? string.Empty,
                Content: dto.Content.Trim(),
                CreatedAt: DateTimeOffset.UtcNow,
                UpdatedAt: DateTimeOffset.UtcNow,
                LastUsedAt: null,
                SurfaceBaseline: collided?.SurfaceBaseline,
                // #910: an overwrite keeps the links set on the skill it replaces.
                SeeAlso: collided?.SeeAlso,
                Requires: collided?.Requires);

            await _skillStore.SaveAsync(skill);
            saved++;
            _logger.LogDebug("DreamService: skill gap created new skill '{Name}'", skill.Name);
        }

        _logger.LogInformation("DreamService: skill gap detection complete — {Saved} new skill(s) created", saved);
    }

    /// <summary>
    /// Formats subject-time metadata keys as a compact suffix for the consolidation prompt
    /// (e.g. " subject=2019-06" or " subject=1995..2003"). Returns empty string when no
    /// subject-time metadata is present.
    /// </summary>
    internal static string FormatSubjectTimeForPrompt(IReadOnlyDictionary<string, string>? meta)
    {
        if (meta is null) return string.Empty;
        if (meta.TryGetValue("subjectTime", out var t) && !string.IsNullOrWhiteSpace(t))
            return $" subject={t}";
        meta.TryGetValue("subjectTimeStart", out var s);
        meta.TryGetValue("subjectTimeEnd", out var e);
        if (!string.IsNullOrWhiteSpace(s) || !string.IsNullOrWhiteSpace(e))
            return $" subject={s ?? "?"}..{e ?? "?"}";
        return string.Empty;
    }

    /// <summary>
    /// Merges the well-known subject-time metadata keys across a set of source entries:
    /// "subjectTime" (point), "subjectTimeStart"/"subjectTimeEnd" (range). Returns null when
    /// no source carries any subject-time metadata. For overlapping values, prefers the most
    /// specific (longest string) on "subjectTime", widens the range on start/end.
    /// Non-subject-time metadata keys are not merged — they're entry-scoped and would
    /// conflict ambiguously across merges.
    /// </summary>
    internal static IReadOnlyDictionary<string, string>? MergeSubjectTimeMetadata(IReadOnlyList<MemoryEntry> sources)
    {
        if (sources.Count == 0) return null;

        string? point = null;
        string? start = null;
        string? end = null;

        foreach (var s in sources)
        {
            if (s.Metadata is null) continue;
            if (s.Metadata.TryGetValue("subjectTime", out var p) && !string.IsNullOrWhiteSpace(p))
            {
                if (point is null || p.Length > point.Length) point = p;
            }
            if (s.Metadata.TryGetValue("subjectTimeStart", out var ss) && !string.IsNullOrWhiteSpace(ss))
            {
                if (start is null || string.CompareOrdinal(ss, start) < 0) start = ss;
            }
            if (s.Metadata.TryGetValue("subjectTimeEnd", out var se) && !string.IsNullOrWhiteSpace(se))
            {
                if (end is null || string.CompareOrdinal(se, end) > 0) end = se;
            }
        }

        if (point is null && start is null && end is null) return null;

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (point is not null) result["subjectTime"] = point;
        if (start is not null) result["subjectTimeStart"] = start;
        if (end is not null) result["subjectTimeEnd"] = end;
        return result;
    }

    /// <summary>
    /// Applies exponential (half-life) importance decay to memory entries that haven't been
    /// reinforced recently. Decay is calendar-time based — running the dream more or less
    /// frequently produces the same decay curve in calendar days. Keyed on
    /// <see cref="MemoryEntry.LastSeenAt"/> — the last real save-event merged into the entry
    /// — not on <see cref="MemoryEntry.UpdatedAt"/>, so dream housekeeping (rephrasing,
    /// recategorization, score adjustments) does not reset the decay clock.
    /// <para>
    /// For each entry past the grace period, we compute how many decay-eligible days have
    /// elapsed since the last time this entry was touched and multiply the importance by
    /// <c>0.5^(elapsedDays / HalfLifeDays)</c>. Because multiplicative decay composes
    /// (<c>0.5^(a/T) · 0.5^(b/T) == 0.5^((a+b)/T)</c>), splitting the decay across many
    /// small cycles or applying it in one large catch-up pass produces the same total
    /// calendar-time curve.
    /// </para>
    /// </summary>
    internal async Task RunImportanceDecayPassAsync(IReadOnlyList<MemoryEntry> entries)
    {
        var graceDays = _options.ImportanceDecayGraceDays;
        var halfLifeDays = _options.ImportanceDecayHalfLifeDays;
        var floor = _options.ImportanceDecayFloor;

        if (halfLifeDays <= 0)
            return; // decay disabled

        var now = DateTimeOffset.UtcNow;
        var decayed = 0;

        foreach (var entry in entries)
        {
            var daysSinceSeen = (now - entry.LastSeenAt).TotalDays;
            if (daysSinceSeen < graceDays) continue;
            if (entry.ImportanceScore <= floor) continue;

            // Proxy for "time since last decay was applied": UpdatedAt is bumped every time
            // the entry is saved (including by the prior decay pass), so for regularly-running
            // decay on an otherwise-untouched entry this tracks cycle-to-cycle elapsed time.
            // Bound by (daysSinceSeen - graceDays) so decay doesn't jump retroactively into
            // the grace window when grace first expires.
            var lastTouch = entry.UpdatedAt ?? entry.CreatedAt;
            var daysSinceLastTouch = Math.Max(0, (now - lastTouch).TotalDays);
            var eligibleElapsed = Math.Min(daysSinceSeen - graceDays, daysSinceLastTouch);
            if (eligibleElapsed <= 0) continue;

            var factor = (float)Math.Pow(0.5, eligibleElapsed / halfLifeDays);
            var newImportance = Math.Max(floor, entry.ImportanceScore * factor);
            if (newImportance >= entry.ImportanceScore) continue;

            // Bump UpdatedAt — this is the anchor the next decay pass uses to compute
            // elapsed time. Without this, successive passes would re-measure elapsed from
            // the original UpdatedAt and double-count time across cycles.
            var updated = entry with
            {
                ImportanceScore = newImportance,
                UpdatedAt = now
            };
            await _memory.SaveAsync(updated);
            decayed++;

            _logger.LogDebug(
                "DreamService: decayed importance for {Id} from {Old:F3} to {New:F3} (last seen {SeenDays:F1}d ago, elapsed {Elapsed:F2}d)",
                entry.Id, entry.ImportanceScore, newImportance, daysSinceSeen, eligibleElapsed);
        }

        if (decayed > 0)
            _logger.LogInformation("DreamService: importance decay pass — {Count} entries decayed", decayed);
    }

    /// <summary>
    /// Extracts episodic memories from the conversation log — discrete experiences, events,
    /// and interactions worth remembering as "what happened" rather than just distilled facts.
    /// Also reinforces existing episodes: if a concept reappears across sessions, its
    /// importance score increases and its summary is enriched with new context.
    /// Runs before memory mining so episodes exist before facts are distilled.
    /// Does NOT clear the log — that is deferred to <see cref="RunPreferenceInferencePassAsync"/>.
    /// </summary>
    private async Task RunEpisodeExtractionPassAsync(CancellationToken ct)
    {
        if (_conversationLog is null || !_options.EpisodeExtractionEnabled)
            return;

        var entries = await _conversationLog.ReadAllAsync();
        if (entries.Count == 0)
        {
            _logger.LogDebug("DreamService: episode extraction — no log entries; skipping");
            return;
        }

        _logger.LogInformation("DreamService: episode extraction pass — {Count} log entries to analyze", entries.Count);

        await RunPassAsync("episode extraction", async () =>
        {
            // Fetch existing episodic memories so the LLM can reinforce them
            var existingEpisodes = await _memory.SearchAsync(
                new MemorySearchCriteria(Category: "episodic", MaxResults: 100));

            var userMessage = new StringBuilder();
            userMessage.AppendLine("Review the following conversation log and extract episodic memories.");
            userMessage.AppendLine();

            if (existingEpisodes.Count > 0)
            {
                userMessage.AppendLine("## Existing episodic memories (reinforce if referenced in new conversations)");
                foreach (var ep in existingEpisodes)
                {
                    var importance = ep.Metadata?.GetValueOrDefault("importance") ?? "0.5";
                    var sessions = ep.Metadata?.GetValueOrDefault("source_sessions") ?? "";
                    userMessage.AppendLine($"- [{ep.Id}] (importance={importance}, sessions={sessions}, category={ep.Category}): {ep.Content}");
                }
                userMessage.AppendLine();
            }

            userMessage.AppendLine("## Conversation log");
            var bySession = entries
                .GroupBy(e => e.SessionId)
                .ToDictionary(g => g.Key, g => g.ToList());

            foreach (var (sessionId, sessionEntries) in bySession)
            {
                userMessage.AppendLine($"### Session: {sessionId}");
                foreach (var e in sessionEntries)
                    userMessage.AppendLine($"[{e.Role}] {e.Content}");
                userMessage.AppendLine();
            }

            var result = await InvokeDreamPassAsync<EpisodeExtractionResultDto>(
                "episode extraction",
                _episodeDirective ?? BuiltInEpisodeDirective,
                userMessage.ToString(),
                ct);
            if (result is null) return;
            var created = 0;
            var reinforced = 0;

            // Process reinforcements of existing episodes
            foreach (var dto in result?.ToUpdate ?? [])
            {
                if (string.IsNullOrWhiteSpace(dto.Id) || string.IsNullOrWhiteSpace(dto.Content))
                    continue;

                var existing = await _memory.GetAsync(dto.Id);
                if (existing is null)
                {
                    _logger.LogDebug("DreamService: episode reinforcement target {Id} not found; skipping", dto.Id);
                    continue;
                }

                var metadata = new Dictionary<string, string>(existing.Metadata ?? new Dictionary<string, string>());
                if (dto.Importance is not null)
                    metadata["importance"] = dto.Importance.Value.ToString("F2");
                if (dto.SourceSessions is not null)
                {
                    var existingSessions = metadata.GetValueOrDefault("source_sessions", "");
                    var allSessions = string.Join(",",
                        (existingSessions.Split(',', StringSplitOptions.RemoveEmptyEntries))
                        .Concat(dto.SourceSessions)
                        .Distinct());
                    metadata["source_sessions"] = allSessions;
                }

                var updated = existing with
                {
                    Content = dto.Content.Trim(),
                    UpdatedAt = DateTimeOffset.UtcNow,
                    LastSeenAt = DateTimeOffset.UtcNow,
                    ReinforcementCount = existing.ReinforcementCount + 1,
                    Metadata = metadata,
                    ImportanceScore = Math.Clamp(dto.Importance ?? existing.ImportanceScore, 0f, 1f)
                };

                await _memory.SaveAsync(updated);
                reinforced++;
                _logger.LogDebug("DreamService: reinforced episode {Id} (importance={Importance}, reinforced={Count}×): {Content}",
                    dto.Id, metadata.GetValueOrDefault("importance", "?"), updated.ReinforcementCount, dto.Content);
            }

            // Process new episodes
            foreach (var dto in result?.ToSave ?? [])
            {
                if (string.IsNullOrWhiteSpace(dto.Content))
                    continue;

                var tags = new List<string>(dto.Tags ?? []);
                if (!tags.Contains("episodic", StringComparer.OrdinalIgnoreCase))
                    tags.Insert(0, "episodic");

                var metadata = new Dictionary<string, string>
                {
                    ["importance"] = (dto.Importance ?? 0.5f).ToString("F2"),
                    ["actor"] = dto.Actor?.Trim() ?? "system",
                    ["event_type"] = dto.EventType?.Trim() ?? "conversation"
                };
                if (dto.SourceSessions is { Count: > 0 })
                    metadata["source_sessions"] = string.Join(",", dto.SourceSessions);

                var category = string.IsNullOrWhiteSpace(dto.Category)
                    ? $"episodic/{metadata["event_type"]}"
                    : dto.Category.Trim();

                var entry = new MemoryEntry(
                    Id: Guid.NewGuid().ToString("N")[..12],
                    Content: dto.Content.Trim(),
                    Category: category,
                    Tags: tags,
                    CreatedAt: DateTimeOffset.UtcNow,
                    UpdatedAt: DateTimeOffset.UtcNow,
                    Metadata: metadata,
                    ImportanceScore: Math.Clamp(dto.Importance ?? 0.5f, 0f, 1f));

                // The episode list shown to the model is capped, so it can restate an episode it
                // wasn't shown rather than reinforcing it by id.
                if ((await SaveOrReinforceExactAsync(entry, ct)).Action == MemorySaveAction.Reinforced)
                {
                    reinforced++;
                    continue;
                }

                created++;
                _logger.LogDebug("DreamService: created episode {Id} ({Category}, importance={Importance}): {Content}",
                    entry.Id, entry.Category, metadata["importance"], entry.Content);
            }

            _logger.LogInformation(
                "DreamService: episode extraction pass complete — {Created} created, {Reinforced} reinforced",
                created, reinforced);
        });
    }

    /// <summary>
    /// Extracts entities and relationships from episodic memories and conversation logs,
    /// populating the knowledge graph triple store for relational reasoning.
    /// </summary>
    private async Task RunEntityExtractionPassAsync(CancellationToken ct)
    {
        if (_knowledgeGraph is null || !_options.EntityExtractionEnabled)
            return;

        if (_conversationLog is null)
        {
            _logger.LogDebug("DreamService: entity extraction — no conversation log; skipping");
            return;
        }

        var entries = await _conversationLog.ReadAllAsync();
        if (entries.Count == 0)
        {
            _logger.LogDebug("DreamService: entity extraction — no log entries; skipping");
            return;
        }

        _logger.LogInformation("DreamService: entity extraction pass — {Count} log entries to analyze", entries.Count);

        await RunPassAsync("entity extraction", async () =>
        {
            // Provide existing entities so the LLM can reference/update them
            var existingEntities = await _knowledgeGraph.ListEntitiesAsync();

            var userMessage = new StringBuilder();
            userMessage.AppendLine("Review the following conversation log and extract entities and relationships.");
            userMessage.AppendLine();

            if (existingEntities.Count > 0)
            {
                userMessage.AppendLine("## Existing entities (reference these IDs when creating relationships)");
                foreach (var ent in existingEntities)
                {
                    var aliases = ent.Aliases.Count > 0 ? $" (aliases: {string.Join(", ", ent.Aliases)})" : "";
                    userMessage.AppendLine($"- [{ent.Id}] {ent.EntityType}: {ent.Name}{aliases}");
                }
                userMessage.AppendLine();
            }

            userMessage.AppendLine("## Conversation log");
            var bySession = entries
                .GroupBy(e => e.SessionId)
                .ToDictionary(g => g.Key, g => g.ToList());

            foreach (var (sessionId, sessionEntries) in bySession)
            {
                userMessage.AppendLine($"### Session: {sessionId}");
                foreach (var e in sessionEntries)
                    userMessage.AppendLine($"[{e.Role}] {e.Content}");
                userMessage.AppendLine();
            }

            var result = await InvokeDreamPassAsync<EntityExtractionResultDto>(
                "entity extraction",
                _entityExtractionDirective ?? BuiltInEntityExtractionDirective,
                userMessage.ToString(),
                ct);
            if (result is null) return;
            var entitiesCreated = 0;
            var triplesCreated = 0;

            foreach (var dto in result?.Entities ?? [])
            {
                if (string.IsNullOrWhiteSpace(dto.Name))
                    continue;

                var entityType = Enum.TryParse<KnowledgeEntityType>(dto.EntityType, ignoreCase: true, out var parsed)
                    ? parsed
                    : KnowledgeEntityType.Topic;

                var entity = new KnowledgeEntity(
                    Id: dto.Id ?? Guid.NewGuid().ToString("N")[..12],
                    Name: dto.Name.Trim(),
                    EntityType: entityType,
                    Aliases: dto.Aliases ?? [],
                    Metadata: dto.Metadata,
                    CreatedAt: DateTimeOffset.UtcNow);

                await _knowledgeGraph.SaveEntityAsync(entity);
                entitiesCreated++;
                _logger.LogDebug("DreamService: created entity {Id} ({Type}: {Name})",
                    entity.Id, entity.EntityType, entity.Name);
            }

            foreach (var dto in result?.Triples ?? [])
            {
                if (string.IsNullOrWhiteSpace(dto.Subject) ||
                    string.IsNullOrWhiteSpace(dto.Predicate) ||
                    string.IsNullOrWhiteSpace(dto.Object))
                    continue;

                var triple = new KnowledgeTriple(
                    Id: Guid.NewGuid().ToString("N")[..12],
                    Subject: dto.Subject.Trim(),
                    Predicate: dto.Predicate.Trim(),
                    Object: dto.Object.Trim(),
                    Confidence: Math.Clamp(dto.Confidence ?? 0.5f, 0f, 1f),
                    SourceEpisodeId: dto.SourceEpisodeId,
                    CreatedAt: DateTimeOffset.UtcNow);

                await _knowledgeGraph.SaveTripleAsync(triple);
                triplesCreated++;
                _logger.LogDebug("DreamService: created triple {Id}: {Subject} --{Predicate}--> {Object}",
                    triple.Id, triple.Subject, triple.Predicate, triple.Object);
            }

            _logger.LogInformation(
                "DreamService: entity extraction pass complete — {Entities} entities, {Triples} triples created",
                entitiesCreated, triplesCreated);
        });
    }

    /// <summary>
    /// Reviews the knowledge graph for stale, redundant, or low-quality entries and asks the
    /// LLM to decide what to delete or merge. Runs after entity extraction so newly created
    /// entities are included in the review.
    /// </summary>
    private async Task RunGraphConsolidationPassAsync(CancellationToken ct)
    {
        if (_knowledgeGraph is null || !_options.GraphConsolidationEnabled)
            return;

        var entities = await _knowledgeGraph.ListEntitiesAsync();
        var triples = await _knowledgeGraph.ListTriplesAsync();

        if (entities.Count == 0 && triples.Count == 0)
        {
            _logger.LogDebug("DreamService: graph consolidation — empty graph; skipping");
            return;
        }

        _logger.LogInformation(
            "DreamService: graph consolidation pass — {Entities} entities, {Triples} triples to review",
            entities.Count, triples.Count);

        await RunPassAsync("graph consolidation", async () =>
        {
            var now = _clock.Now;
            var userMessage = new StringBuilder();
            userMessage.AppendLine("Review the following knowledge graph and identify entries to delete or merge.");
            userMessage.AppendLine($"Current date/time: {now:yyyy-MM-dd HH:mm:ss zzz}");
            userMessage.AppendLine();

            userMessage.AppendLine("## Entities");
            foreach (var e in entities)
            {
                var aliases = e.Aliases.Count > 0 ? $" (aliases: {string.Join(", ", e.Aliases)})" : "";
                var lastRef = e.LastReferencedAt.HasValue
                    ? $", lastReferenced={e.LastReferencedAt.Value:yyyy-MM-dd}"
                    : ", lastReferenced=never";
                var meta = e.Metadata is { Count: > 0 }
                    ? $", metadata={{{string.Join(", ", e.Metadata.Select(kv => $"{kv.Key}={kv.Value}"))}}}"
                    : "";
                userMessage.AppendLine(
                    $"- [{e.Id}] {e.EntityType}: {e.Name}{aliases} (created={e.CreatedAt:yyyy-MM-dd}{lastRef}{meta})");
            }
            userMessage.AppendLine();

            userMessage.AppendLine("## Triples");
            foreach (var t in triples)
            {
                var source = t.SourceEpisodeId is not null ? $", source={t.SourceEpisodeId}" : "";
                userMessage.AppendLine(
                    $"- [{t.Id}] {t.Subject} --{t.Predicate}--> {t.Object} (confidence={t.Confidence:F2}, created={t.CreatedAt:yyyy-MM-dd}{source})");
            }

            var result = await InvokeDreamPassAsync<GraphConsolidationResultDto>(
                "graph consolidation",
                _graphConsolidationDirective ?? BuiltInGraphConsolidationDirective,
                userMessage.ToString(),
                ct,
                GraphFingerprint(entities, triples));
            if (result is null) return;
            var entitiesDeleted = 0;
            var triplesDeleted = 0;

            foreach (var id in result?.DeleteEntities ?? [])
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                await _knowledgeGraph.DeleteEntityAsync(id);
                entitiesDeleted++;
                _logger.LogDebug("DreamService: graph consolidation deleted entity {Id}", id);
            }

            foreach (var id in result?.DeleteTriples ?? [])
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                await _knowledgeGraph.DeleteTripleAsync(id);
                triplesDeleted++;
                _logger.LogDebug("DreamService: graph consolidation deleted triple {Id}", id);
            }

            _logger.LogInformation(
                "DreamService: graph consolidation pass complete — {EntitiesDeleted} entities deleted, {TriplesDeleted} triples deleted",
                entitiesDeleted, triplesDeleted);
        });
    }

    /// <summary>
    /// Scans the conversation log for factual observations, project context, and domain
    /// knowledge worth preserving in long-term memory. Complements preference inference
    /// (which targets behavioral patterns) and skill gap detection (which targets procedures).
    /// Does NOT clear the log — that is deferred to <see cref="RunPreferenceInferencePassAsync"/>.
    /// </summary>
    /// <summary>
    /// Fills in missing character voices in the cast corpus.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The odd one out among the memory passes: it reads <em>existing memory</em> rather than the
    /// conversation log. That is the whole point of it. A character's establishing dialogue scrolls
    /// out of the context window within a session or two, and what the record keeps of them is a
    /// face and a list of things they did — so a returning character is rebuilt from a physical
    /// description and every one of them converges on the same neutral speaker. Mining cannot fix
    /// that, because by the time the gap is visible the transcript that would close it is gone.
    /// </para>
    /// <para>
    /// It is also the one pass allowed to <em>derive</em> rather than only record: where no line of
    /// a character's survives, a voice is inferred from the background already on file. The licence
    /// is bounded in the directive — speech habits derived from recorded facts, never new biography.
    /// </para>
    /// <para>
    /// Updates land in place, on the character's existing entry. <see cref="MergeVoiceCard"/> is
    /// append-only for exactly that reason: an in-place pass over a curated corpus must not be
    /// capable of losing a recorded fact, whatever the model returns.
    /// </para>
    /// <para>
    /// Convergence comes from the marker: a character carrying <see cref="DreamOptions.CastVoiceMarker"/>
    /// on any of their entries is skipped, so a cast that has been fully enriched costs one LLM call
    /// per cycle and writes nothing.
    /// </para>
    /// </remarks>
    private async Task RunCastVoiceEnrichmentPassAsync(CancellationToken ct)
    {
        if (!_options.CastVoiceEnrichmentEnabled)
            return;

        var category = _options.CastVoiceCategory;
        var marker = _options.CastVoiceMarker;

        if (string.IsNullOrWhiteSpace(category) || string.IsNullOrWhiteSpace(marker))
        {
            _logger.LogWarning("DreamService: cast voice enrichment enabled but category or marker is empty; skipping");
            return;
        }

        var cast = await _memory.SearchAsync(
            new MemorySearchCriteria(Category: category, MaxResults: 1000), ct);

        if (cast.Count == 0)
        {
            _logger.LogDebug("DreamService: cast voice enrichment — category {Category} is empty; skipping", category);
            return;
        }

        var upgradeMarkers = _options.CastVoiceUpgradeMarkers;
        var needsWork = cast.Where(e => NeedsVoiceWork(e.Content, marker, upgradeMarkers)).ToList();
        var uncarded = needsWork.Count(e => !HasVoiceMarker(e.Content, marker));
        var stale = needsWork.Count - uncarded;

        if (needsWork.Count == 0)
        {
            _logger.LogInformation(
                "DreamService: cast voice enrichment — all {Count} entries in {Category} carry a current voice card; nothing to do",
                cast.Count, category);
            return;
        }

        // A voice is worth writing for the cast that just walked on stage. "Some character still
        // lacks a card" stays true for months, so on its own it is not a reason to spend a
        // full-corpus call — it is what made this the one pass that kept billing an idle agent.
        // Cast voice runs before preference inference clears the log, so an empty log here means
        // nothing happened since the last cycle.
        IReadOnlyList<ConversationLogEntry> recentTurns = [];
        if (_options.CastVoiceRequiresRecentActivity && _conversationLog is not null)
        {
            recentTurns = await _conversationLog.ReadAllAsync(ct);
            if (recentTurns.Count == 0)
            {
                _logger.LogInformation(
                    "DreamService: cast voice enrichment — no conversation activity since the last cycle; " +
                    "skipping ({Uncarded} without a voice card, {Stale} with an older card)",
                    uncarded, stale);
                return;
            }
        }

        _logger.LogInformation(
            "DreamService: cast voice enrichment pass — {Total} entries in {Category}, {Uncarded} without a voice card, " +
            "{Stale} with an older card, {Turns} conversation turn(s) since the last cycle",
            cast.Count, category, uncarded, stale, recentTurns.Count);

        await RunPassAsync("cast voice enrichment", async () =>
        {
            // Only uncarded entries are offered as candidates. Previously the whole corpus was
            // listed and the model was told not to touch the finished ones — which it ignored,
            // because the very next instruction told it to prefer the entries with the most
            // content, and a finished entry is longer precisely because it has a card appended.
            // The proposals then died silently against the HasVoiceMarker check: one cycle on a
            // 160-entry corpus spent 24 proposals to land 1 update. Withholding them is a gate
            // the model cannot talk its way past.
            var candidates = needsWork;
            var newCharacters = candidates.Where(e => !HasVoiceMarker(e.Content, marker)).ToList();
            var olderCards = candidates.Where(e => HasVoiceMarker(e.Content, marker)).ToList();

            // Every card in the corpus counts as a voice in use, stale ones included — an older
            // card is still how that character sounds, so a new character must not duplicate it.
            var takenVoices = cast
                .Where(e => HasVoiceMarker(e.Content, marker))
                .Select(e => ExtractVoiceCardLine(e.Content, marker))
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .ToList();

            var userMessage = new StringBuilder();
            userMessage.AppendLine(
                $"Characters in `{category}` that still need work. These are the only entries you may " +
                "propose an update for — every id you return must come from the lists below.");
            userMessage.AppendLine();

            if (newCharacters.Count > 0)
            {
                userMessage.AppendLine("## Characters with no voice yet — write a full card for these");
                userMessage.AppendLine();
                foreach (var e in newCharacters)
                    userMessage.AppendLine($"[{e.Id}] {e.Content}");
                userMessage.AppendLine();
            }

            if (olderCards.Count > 0)
            {
                // Shown with their existing card, unlike the taken-voices list: an upgrade is
                // written against what the card already says, so the model has to see it.
                userMessage.AppendLine(
                    "## Characters whose card predates the current format — return only what the " +
                    "current format adds, not the parts they already have");
                userMessage.AppendLine();
                foreach (var e in olderCards)
                    userMessage.AppendLine($"[{e.Id}] {e.Content}");
                userMessage.AppendLine();
            }

            if (takenVoices.Count > 0)
            {
                // Voices only, not the entries themselves: the model needs to know what is already
                // spoken for so it does not duplicate a voice, and nothing more. Shipping the full
                // finished entries is what invited proposals against them.
                userMessage.AppendLine();
                userMessage.AppendLine(
                    $"Voices already in use by other characters ({takenVoices.Count}). Do not reuse or " +
                    "closely imitate any of these — every voice on the page must be tellable apart:");
                foreach (var voice in takenVoices)
                    userMessage.AppendLine($"- {voice}");
            }

            if (recentTurns.Count > 0)
            {
                userMessage.AppendLine();
                userMessage.AppendLine(
                    "The most recent play. Prefer characters who appear here — they are the ones " +
                    "actually on stage, and the scene shows you how they already sound:");
                foreach (var turn in recentTurns.TakeLast(40))
                    userMessage.AppendLine($"[{turn.Role}] {Truncate(turn.Content, 600)}");
            }

            userMessage.AppendLine();
            userMessage.AppendLine(
                $"Enrich at most {_options.CastVoiceMaxPerCycle} characters this cycle, drawn from the " +
                "candidate list above.");

            var result = await InvokeDreamPassAsync<CastVoiceResultDto>(
                "cast voice enrichment",
                _castVoiceDirective ?? BuiltInCastVoiceDirective,
                userMessage.ToString(),
                ct);

            if (result is null) return;

            var updated = 0;
            var skipped = 0;

            foreach (var dto in result.Updates ?? [])
            {
                if (updated >= _options.CastVoiceMaxPerCycle)
                {
                    _logger.LogInformation(
                        "DreamService: cast voice enrichment — per-cycle cap of {Cap} reached; remaining proposals deferred to the next cycle",
                        _options.CastVoiceMaxPerCycle);
                    break;
                }

                if (string.IsNullOrWhiteSpace(dto.Id) || string.IsNullOrWhiteSpace(dto.VoiceCard))
                {
                    // Logged, like every other skip below. A pass whose failures are silent
                    // reports "1 given a voice, 23 skipped" and gives no way to find out why.
                    _logger.LogWarning(
                        "DreamService: cast voice enrichment returned a proposal with no {Missing}; skipping",
                        string.IsNullOrWhiteSpace(dto.Id) ? "id" : "voice card");
                    skipped++;
                    continue;
                }

                var existing = await _memory.GetAsync(dto.Id.Trim(), ct);
                if (existing is null)
                {
                    // A hallucinated id is the expected failure here, so it is a skip and not a throw.
                    _logger.LogWarning(
                        "DreamService: cast voice enrichment proposed an update to unknown entry {Id}; skipping", dto.Id);
                    skipped++;
                    continue;
                }

                if (!string.Equals(existing.Category, category, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning(
                        "DreamService: cast voice enrichment proposed an update to {Id} in category {Actual}, outside {Category}; skipping",
                        existing.Id, existing.Category, category);
                    skipped++;
                    continue;
                }

                if (!NeedsVoiceWork(existing.Content, marker, upgradeMarkers))
                {
                    // Still the backstop that guarantees convergence, but it should now be
                    // unreachable: only entries needing work are offered as candidates. If this
                    // fires, the model is inventing ids outside the lists it was given.
                    //
                    // This deliberately tests "needs work" rather than "has a marker". The marker
                    // test rejected every upgrade to an older card, which is what made a directive
                    // asking for those upgrades produce nothing, cycle after cycle, with no log
                    // line to say why.
                    _logger.LogWarning(
                        "DreamService: cast voice enrichment proposed an update to {Id}, which already " +
                        "carries a current voice card and was not offered as a candidate; skipping", existing.Id);
                    skipped++;
                    continue;
                }

                var tags = new List<string>(existing.Tags ?? []);
                if (!tags.Contains("voice", StringComparer.OrdinalIgnoreCase))
                    tags.Add("voice");

                await _memory.SaveAsync(
                    existing with
                    {
                        Content = MergeVoiceCard(existing.Content, marker, dto.CharacterKey, dto.VoiceCard),
                        Tags = tags,
                        UpdatedAt = DateTimeOffset.UtcNow
                    },
                    ct);

                updated++;
                _logger.LogDebug("DreamService: cast voice enrichment updated {Id} ({Key})", existing.Id, dto.CharacterKey);
            }

            _logger.LogInformation(
                "DreamService: cast voice enrichment pass complete — {Updated} character(s) given a voice, {Skipped} proposal(s) skipped",
                updated, skipped);
        });
    }

    /// <summary>
    /// Returns just the voice-card line from an entry that carries one, so the enrichment prompt
    /// can list the voices already spoken for without shipping the finished entries themselves.
    /// Returns an empty string when the entry has no card.
    /// </summary>
    internal static string ExtractVoiceCardLine(string? content, string marker)
    {
        if (string.IsNullOrEmpty(content) || string.IsNullOrEmpty(marker))
            return string.Empty;

        var start = content.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return string.Empty;

        // MergeVoiceCard appends the card as the final block, but an entry hand-edited on the PVC
        // may have text after it. Stop at the first blank line so only the card itself is taken.
        var rest = content[start..];
        var end = rest.IndexOf("\n\n", StringComparison.Ordinal);
        if (end >= 0) rest = rest[..end];

        return rest.Replace('\n', ' ').Trim();
    }

    /// <summary>
    /// True when this entry is something the enrichment pass should still work on: it has no voice
    /// card at all, or it has one written before <paramref name="upgradeMarkers"/> described the
    /// current format.
    /// </summary>
    /// <remarks>
    /// The presence of a marker used to be the whole test, which meant a deployment could never
    /// bring already-written cards up to a newer shape — the pass skipped them, so a directive
    /// asking for exactly that produced proposals the apply loop discarded without a word. Any one
    /// of the upgrade markers is enough: card sections are individually optional, so demanding all
    /// of them would classify a legitimately short card as stale and rewrite it on every cycle.
    /// </remarks>
    internal static bool NeedsVoiceWork(string? content, string marker, IEnumerable<string>? upgradeMarkers)
    {
        if (!HasVoiceMarker(content, marker))
            return true;

        var markers = upgradeMarkers?.Where(m => !string.IsNullOrWhiteSpace(m)).ToList();
        if (markers is null || markers.Count == 0)
            return false;

        return !markers.Any(m => content!.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True when <paramref name="content"/> already carries a voice card marker.</summary>
    internal static bool HasVoiceMarker(string? content, string marker) =>
        !string.IsNullOrEmpty(content)
        && !string.IsNullOrEmpty(marker)
        && content.Contains(marker, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Appends a voice card to an existing cast entry, preserving the original text verbatim.
    /// </summary>
    /// <remarks>
    /// Deliberately append-only rather than a rewrite. The enrichment pass updates curated entries
    /// in place, and the original content is the record of what actually happened in the story —
    /// a model that returns a "merged" version of it can drop a detail without anyone noticing for
    /// weeks. Keeping the original untouched means the worst case is a redundant card, not a lost
    /// fact.
    /// </remarks>
    internal static string MergeVoiceCard(string? existingContent, string marker, string? characterKey, string voiceCard)
    {
        var original = (existingContent ?? string.Empty).TrimEnd();
        var key = string.IsNullOrWhiteSpace(characterKey) ? string.Empty : $" - {characterKey.Trim()}";
        var card = $"{marker}{key}. {voiceCard.Trim()}";

        return original.Length == 0 ? card : $"{original}\n\n{card}";
    }

    private async Task RunMemoryMiningPassAsync(CancellationToken ct)
    {
        if (_conversationLog is null || !_options.MemoryMiningEnabled)
            return;

        var entries = await _conversationLog.ReadAllAsync();
        if (entries.Count == 0)
        {
            _logger.LogDebug("DreamService: memory mining — no log entries; skipping");
            return;
        }

        _logger.LogInformation("DreamService: memory mining pass — {Count} log entries to analyze", entries.Count);

        await RunPassAsync("memory mining", async () =>
        {
            var userMessage = new StringBuilder();
            userMessage.AppendLine("Review the following conversation log for facts worth storing in long-term memory:");
            userMessage.AppendLine();

            var bySession = entries
                .GroupBy(e => e.SessionId)
                .ToDictionary(g => g.Key, g => g.ToList());

            foreach (var (sessionId, sessionEntries) in bySession)
            {
                userMessage.AppendLine($"## Session: {sessionId}");
                foreach (var e in sessionEntries)
                    userMessage.AppendLine($"[{e.Role}] {e.Content}");
                userMessage.AppendLine();
            }

            await AppendSubagentWhiteboardEntriesAsync(userMessage);

            var result = await InvokeDreamPassAsync<MemoryMiningResultDto>(
                "memory mining",
                _memoryMiningDirective ?? BuiltInMemoryMiningDirective,
                userMessage.ToString(),
                ct);
            if (result is null) return;
            var tally = new MemorySaveTally();

            foreach (var dto in result?.ToSave ?? [])
            {
                if (string.IsNullOrWhiteSpace(dto.Content))
                    continue;

                var tags = new List<string>(dto.Tags ?? []);
                if (!tags.Contains("mined", StringComparer.OrdinalIgnoreCase))
                    tags.Insert(0, "mined");

                var entry = new MemoryEntry(
                    Id: Guid.NewGuid().ToString("N")[..12],
                    Content: dto.Content.Trim(),
                    Category: string.IsNullOrWhiteSpace(dto.Category) ? "general" : dto.Category.Trim(),
                    Tags: tags,
                    CreatedAt: DateTimeOffset.UtcNow,
                    UpdatedAt: DateTimeOffset.UtcNow);

                // Mining re-reads a rolling window of the conversation log, so a fact mentioned
                // across several sessions is mined again on every cycle it stays in the window.
                var outcome = await SaveOrReinforceAsync(entry, ct);
                tally.Record(outcome);
                _logger.LogDebug("DreamService: memory mining {Action} {Id} ({Category}): {Content}",
                    outcome.Action.ToString().ToLowerInvariant(), outcome.Id, entry.Category, entry.Content);
            }

            _logger.LogInformation(
                "DreamService: memory mining pass complete — {Saved} saved, {Reinforced} reinforced, {Extended} extended",
                tally.Saved, tally.Reinforced, tally.Extended);
        });
    }

    /// <summary>
    /// One retry-until-success occurrence: within a single session, a tool was called multiple
    /// times with different argument values, with at least one failure followed by a success.
    /// </summary>
    internal sealed record ToolRetryPattern(
        string SessionId,
        string ToolName,
        IReadOnlyList<string> FailedArgs,
        string SuccessArgs,
        DateTimeOffset LastSeenAt);

    /// <summary>
    /// Default lookback window for retry-until-success detection. A successful tool call only
    /// counts as a retry resolution when at least one failed call with different args occurred
    /// within this time window before it. Tight enough to exclude unrelated activity in long-
    /// running sessions, loose enough to span multi-minute exploratory sequences.
    /// </summary>
    internal static readonly TimeSpan DefaultRetryLookbackWindow = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Pure detection logic — extracts retry-until-success patterns from a set of tool-call
    /// events. For each (session, toolName) bucket, walks events in time order and, for each
    /// successful event, looks back <paramref name="lookbackWindow"/> for failed events with
    /// different argument values. The window is essential for long-running session IDs where
    /// the bucket can span weeks: a March success and an April failure don't form a retry pair.
    /// Patterns within a bucket are deduplicated by successArgs so the same lesson hit multiple
    /// times within one bucket emits one pattern with merged failed-arg context.
    /// </summary>
    internal static IReadOnlyList<ToolRetryPattern> DetectToolRetryPatternsFromEvents(
        IEnumerable<ToolCallEvent> events,
        HashSet<string>? sessionsFilter = null,
        TimeSpan? lookbackWindow = null)
    {
        var window = lookbackWindow ?? DefaultRetryLookbackWindow;

        var filtered = sessionsFilter is null
            ? events
            : events.Where(e => sessionsFilter.Contains(e.SessionId));

        var patterns = new List<ToolRetryPattern>();

        foreach (var group in filtered.GroupBy(e => $"{e.SessionId}\0{e.ToolName}"))
        {
            var ordered = group.OrderBy(e => e.Timestamp).ToList();
            if (ordered.Count < 2) continue;

            // bucketByArgs collapses repeated successes-with-the-same-args within a bucket
            // into one pattern, merging the in-window failed-arg context across occurrences.
            var bucketByArgs = new Dictionary<string, (List<string> FailedArgs, DateTimeOffset LastSeen)>(
                StringComparer.Ordinal);

            for (int i = 0; i < ordered.Count; i++)
            {
                var success = ordered[i];
                if (!success.Succeeded) continue;

                var successArgs = success.ArgumentsSummary ?? "(none)";
                var windowStart = success.Timestamp - window;

                // Walk backwards from this success; collect distinct different-args failures
                // until we exit the window or hit the cap.
                var windowFailures = new List<string>();
                for (int j = i - 1; j >= 0; j--)
                {
                    var prior = ordered[j];
                    if (prior.Timestamp < windowStart) break;
                    if (prior.Succeeded) continue;

                    var priorArgs = prior.ArgumentsSummary ?? "(none)";
                    if (string.Equals(priorArgs, successArgs, StringComparison.Ordinal)) continue;
                    if (!windowFailures.Contains(priorArgs, StringComparer.Ordinal))
                        windowFailures.Add(priorArgs);
                    if (windowFailures.Count >= 3) break;
                }

                if (windowFailures.Count == 0) continue;

                var truncatedFailures = windowFailures.Select(a => Truncate(a, 200)).ToList();

                if (bucketByArgs.TryGetValue(successArgs, out var existing))
                {
                    foreach (var f in truncatedFailures)
                        if (!existing.FailedArgs.Contains(f, StringComparer.Ordinal)
                            && existing.FailedArgs.Count < 3)
                            existing.FailedArgs.Add(f);
                    bucketByArgs[successArgs] = (existing.FailedArgs, success.Timestamp);
                }
                else
                {
                    bucketByArgs[successArgs] = (truncatedFailures, success.Timestamp);
                }
            }

            if (bucketByArgs.Count == 0) continue;

            var sessionId = ordered[0].SessionId;
            var toolName = ordered[0].ToolName;

            foreach (var kvp in bucketByArgs)
            {
                patterns.Add(new ToolRetryPattern(
                    sessionId,
                    toolName,
                    kvp.Value.FailedArgs,
                    Truncate(kvp.Key, 200),
                    kvp.Value.LastSeen));
            }
        }

        return patterns;
    }

    /// <summary>
    /// Scans the tool-call log for retry-until-success patterns. The differing argument value is
    /// the ambiguity that the guiding skill (or the agent's reasoning) failed to resolve up front,
    /// and is exactly what skill-optimize and tool-success-learning need to act on.
    /// </summary>
    /// <param name="sessionsFilter">If non-null, only events from these sessions are considered.</param>
    private async Task<IReadOnlyList<ToolRetryPattern>> DetectToolRetryPatternsAsync(
        DateTimeOffset since, HashSet<string>? sessionsFilter = null)
    {
        if (_toolCallLog is null)
            return [];

        try
        {
            var events = await _toolCallLog.QueryRecentAsync(since, maxResults: 20000);
            return events.Count == 0
                ? []
                : DetectToolRetryPatternsFromEvents(events, sessionsFilter);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "DreamService: failed to scan tool-call log for retry patterns");
            return [];
        }
    }

    /// <summary>
    /// True when a <see cref="FeedbackSignalType.SessionSummary"/> entry graded the session fair or
    /// poor. Reads <c>overallQuality</c> from the evaluator's JSON in <see cref="FeedbackEntry.Detail"/>
    /// (<see cref="SessionSummaryService"/>); an entry without it falls back to the whole words "fair"
    /// or "poor" in the summary. The old substring check over Summary + Detail also matched
    /// "unfair", "fairly", "poorly-named" and tool names inside the JSON.
    /// </summary>
    internal static bool IsLowQualitySessionSummary(FeedbackEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.Detail))
        {
            try
            {
                using var doc = JsonDocument.Parse(entry.Detail);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in doc.RootElement.EnumerateObject())
                    {
                        if (property.Name.Equals("overallQuality", StringComparison.OrdinalIgnoreCase))
                        {
                            var quality = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
                            return string.Equals(quality, "fair", StringComparison.OrdinalIgnoreCase)
                                   || string.Equals(quality, "poor", StringComparison.OrdinalIgnoreCase);
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Not the evaluator's JSON; fall through to the summary text.
            }
        }

        return Regex.IsMatch(entry.Summary ?? "", @"\b(?:fair|poor)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private async Task<Dictionary<string, List<string>>> DetectToolRetrySessionsAsync(
        HashSet<string> sessionsWithSkills, DateTimeOffset since)
    {
        var patterns = await DetectToolRetryPatternsAsync(since, sessionsWithSkills);
        return GroupRetryPatternsBySession(patterns);
    }

    /// <summary>
    /// Converts a flat list of retry patterns into per-session human-readable notes —
    /// the shape skill-optimize uses to inject ambiguity context per skill.
    /// </summary>
    internal static Dictionary<string, List<string>> GroupRetryPatternsBySession(
        IEnumerable<ToolRetryPattern> patterns)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in patterns)
        {
            if (!result.TryGetValue(p.SessionId, out var list))
            {
                list = [];
                result[p.SessionId] = list;
            }
            list.Add(FormatToolRetryNote(p));
        }
        return result;
    }

    /// <summary>
    /// Single-line description of one retry pattern, suitable for injection into a skill-
    /// optimization prompt as ambiguity context.
    /// </summary>
    internal static string FormatToolRetryNote(ToolRetryPattern p) =>
        $"Tool '{p.ToolName}' failed with args [{string.Join(" | ", p.FailedArgs)}] " +
        $"then succeeded with args [{p.SuccessArgs}]";

    /// <summary>
    /// Deduplicates retry patterns on (toolName, successArgs) keeping the most recent
    /// occurrence of each lesson, then caps at <paramref name="maxCount"/> so the prompt
    /// stays bounded even when a long tail of distinct lessons exists.
    /// </summary>
    internal static IReadOnlyList<ToolRetryPattern> DedupeRetryPatterns(
        IEnumerable<ToolRetryPattern> patterns, int maxCount)
    {
        return patterns
            .GroupBy(p => $"{p.ToolName}\0{p.SuccessArgs}")
            .Select(g => g.OrderByDescending(p => p.LastSeenAt).First())
            .Take(maxCount)
            .ToList();
    }

    /// <summary>
    /// Builds the user-message for the tool-success-learning pass from already-deduplicated
    /// patterns. The leading paragraph instructs the LLM what to extract; each pattern is
    /// formatted as a numbered section with failed args, successful args, and last-seen
    /// timestamp.
    /// </summary>
    internal static string BuildToolSuccessLearningUserMessage(
        IReadOnlyList<ToolRetryPattern> distinctPatterns)
    {
        var sb = new StringBuilder();
        sb.AppendLine(
            "The following tool calls each followed a retry-until-success pattern within a single session. " +
            "Each entry shows the failed argument values followed by the value that succeeded. " +
            "For each one, extract the durable, verified fact the success proves about the external system " +
            "(e.g. which server holds a resource, which account ID maps to which calendar, which folder " +
            "path is correct). Skip patterns where the lesson is uninteresting or transient.");
        sb.AppendLine();

        var i = 1;
        foreach (var p in distinctPatterns)
        {
            sb.AppendLine($"### Pattern {i++}: tool '{p.ToolName}'");
            sb.AppendLine($"- Failed args: {string.Join(" | ", p.FailedArgs)}");
            sb.AppendLine($"- Successful args: {p.SuccessArgs}");
            sb.AppendLine($"- Last seen: {p.LastSeenAt:yyyy-MM-dd HH:mm} UTC");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>
    /// Normalizes the LLM's tool-success-learning JSON into <see cref="MemoryEntry"/> values
    /// ready to persist: drops empty content, adds the canonical "verified" and
    /// "tool-success-learned" tags if missing, defaults the category to "tool-knowledge"
    /// when blank.
    /// </summary>
    internal static IReadOnlyList<MemoryEntry> NormalizeToolSuccessLearningEntries(
        MemoryMiningResultDto? result,
        Func<string> idFactory,
        Func<DateTimeOffset> nowFactory)
    {
        var entries = new List<MemoryEntry>();
        foreach (var dto in result?.ToSave ?? [])
        {
            if (string.IsNullOrWhiteSpace(dto.Content))
                continue;

            var tags = new List<string>(dto.Tags ?? []);
            if (!tags.Contains("verified", StringComparer.OrdinalIgnoreCase))
                tags.Add("verified");
            if (!tags.Contains("tool-success-learned", StringComparer.OrdinalIgnoreCase))
                tags.Add("tool-success-learned");

            var now = nowFactory();
            entries.Add(new MemoryEntry(
                Id: idFactory(),
                Content: dto.Content.Trim(),
                Category: string.IsNullOrWhiteSpace(dto.Category) ? "tool-knowledge" : dto.Category.Trim(),
                Tags: tags,
                CreatedAt: now,
                UpdatedAt: now));
        }
        return entries;
    }

    /// <summary>
    /// Builds the "Subagent verified data" section appended to the memory-mining input, or
    /// returns null when there are no entries to include. Caps each entry value at
    /// <paramref name="perEntryCap"/> chars and emits at most <paramref name="maxEntries"/>
    /// entries (newest first by <see cref="WorkingMemoryEntry.StoredAt"/>).
    /// </summary>
    /// <remarks>
    /// What a resource watch delivered is left out: it is a server's data or the user's watch
    /// instructions, which must not become memories or skills (#853, #854).
    /// </remarks>
    internal static string? BuildSubagentWhiteboardSection(
        IReadOnlyList<WorkingMemoryEntry> entries, int perEntryCap, int maxEntries)
    {
        var mined = entries.Where(e => !WorkingMemoryCategories.IsWatchDelivery(e.Category)).ToList();
        if (mined.Count == 0)
            return null;

        var ordered = mined
            .OrderByDescending(e => e.StoredAt)
            .Take(maxEntries)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine("## Subagent verified data (working memory whiteboards)");
        sb.AppendLine("These entries were written by subagents based on tool-call results, so the");
        sb.AppendLine("facts in them are verified — not speculation. Mine them for durable facts");
        sb.AppendLine("about external systems (server names, account IDs, file paths, parameter shapes).");
        sb.AppendLine();

        foreach (var e in ordered)
        {
            var value = e.Value.Length > perEntryCap
                ? e.Value[..perEntryCap] + "…[truncated]"
                : e.Value;
            var category = string.IsNullOrEmpty(e.Category) ? "(uncategorized)" : e.Category;
            sb.AppendLine($"[{e.Key}] category={category}");
            sb.AppendLine(value);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";

    /// <summary>
    /// Mines the tool-call log for retry-until-success patterns and asks the LLM to extract
    /// the verified fact each pattern proves (e.g. "Teams bridge JSON lives on
    /// onedrive-personal at /Apps/RockBot/xebia-teams"). Saves results as durable long-term
    /// memory entries tagged "verified" and "tool-success-learned" so future sessions surface
    /// them via BM25 or vector recall before the agent has to re-discover the same answer.
    /// </summary>
    private async Task RunToolSuccessLearningPassAsync(CancellationToken ct)
    {
        if (!_options.ToolSuccessLearningEnabled || _toolCallLog is null)
            return;

        var since = DateTimeOffset.UtcNow.AddDays(-7);
        var patterns = await DetectToolRetryPatternsAsync(since);
        if (patterns.Count == 0)
        {
            _logger.LogDebug("DreamService: tool-success-learning — no retry patterns found; skipping");
            return;
        }

        // Watermark the underlying log rather than the derived patterns: the patterns are computed
        // over a rolling 7-day window, so their set drifts as old calls age out even when the agent
        // has made no new tool call at all.
        var toolCallWatermark = EventWatermarkFingerprint(
            (await _toolCallLog.QueryRecentAsync(since, maxResults: 20000)).Select(e => e.Timestamp));

        var distinctPatterns = DedupeRetryPatterns(patterns, maxCount: 50);

        _logger.LogInformation(
            "DreamService: tool-success-learning pass — {Distinct} distinct pattern(s) from {Total} occurrence(s)",
            distinctPatterns.Count, patterns.Count);

        var userMessage = BuildToolSuccessLearningUserMessage(distinctPatterns);

        await RunPassAsync("tool-success-learning", async () =>
        {
            var result = await InvokeDreamPassAsync<MemoryMiningResultDto>(
                "tool-success-learning",
                _toolSuccessLearningDirective ?? BuiltInToolSuccessLearningDirective,
                userMessage,
                ct,
                toolCallWatermark);
            var entries = NormalizeToolSuccessLearningEntries(
                result,
                idFactory: () => Guid.NewGuid().ToString("N")[..12],
                nowFactory: () => DateTimeOffset.UtcNow);

            var tally = new MemorySaveTally();

            foreach (var entry in entries)
            {
                // The same retry-until-success pattern is re-detected for as long as its tool
                // calls stay inside the 7-day window, so this pass re-proposes facts it already
                // stored on the previous cycle.
                var outcome = await SaveOrReinforceAsync(entry, ct);
                tally.Record(outcome);
                _logger.LogDebug("DreamService: tool-success-learning {Action} {Id} ({Category}): {Content}",
                    outcome.Action.ToString().ToLowerInvariant(), outcome.Id, entry.Category, entry.Content);
            }

            _logger.LogInformation(
                "DreamService: tool-success-learning pass complete — {Saved} saved, {Reinforced} reinforced, {Extended} extended",
                tally.Saved, tally.Reinforced, tally.Extended);
        });
    }

    /// <summary>
    /// Appends recent subagent whiteboard entries (live working-memory entries with key prefix
    /// "subagent/") to the memory-mining input so the miner can see facts that subagents
    /// verified via tool calls but never restated in the conversation log. Entries are size-capped
    /// to keep the prompt bounded.
    /// </summary>
    private async Task AppendSubagentWhiteboardEntriesAsync(StringBuilder userMessage)
    {
        if (_workingMemory is null)
            return;

        try
        {
            var entries = await _workingMemory.ListAsync("subagent/");
            var section = BuildSubagentWhiteboardSection(entries, perEntryCap: 2000, maxEntries: 50);
            if (section is null)
                return;

            userMessage.Append(section);

            _logger.LogDebug(
                "DreamService: memory mining included {Count} subagent whiteboard entry(ies) in input",
                Math.Min(entries.Count, 50));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "DreamService: failed to load subagent whiteboard entries for memory mining");
        }
    }

    /// <summary>
    /// Runs the observation framework pipeline (theory-of-self, theory-of-user,
    /// plus any other registered targets) against the conversation log.
    /// Promoted theories are published to long-term memory so they appear
    /// in <c>SearchMemory</c>; markdown copies are written to the agent
    /// profile's <c>observation/</c> subdirectory for human inspection.
    /// </summary>
    /// <remarks>
    /// Skipped silently when <see cref="DreamOptions.ObservationEnabled"/>
    /// is false or when the framework's services are not registered (no
    /// targets in DI, no coordinator available). Per-target failures are
    /// logged inside the coordinator and do not block other targets.
    /// MUST run before <see cref="RunPreferenceInferencePassAsync"/> because
    /// pref inference clears the conversation log in its finally block.
    /// </remarks>
    private async Task RunObservationPassAsync(CancellationToken ct)
    {
        if (!_options.ObservationEnabled)
        {
            _logger.LogInformation("DreamService: observation pass disabled by configuration");
            return;
        }
        if (_observationCoordinator is null || _observationTranscriptAdapter is null)
        {
            _logger.LogInformation(
                "DreamService: observation pass skipped — coordinator={Coordinator}, adapter={Adapter}",
                _observationCoordinator is not null, _observationTranscriptAdapter is not null);
            return;
        }

        await RunPassAsync("observation", async () =>
        {
            var transcripts = await _observationTranscriptAdapter
                .GetTranscriptAsync(ct).ConfigureAwait(false);

            _logger.LogInformation(
                "DreamService: observation pass starting — {TurnCount} transcript turns loaded",
                transcripts.Count);

            // Run the coordinator even when transcripts.Count == 0: the
            // evaluation phase still needs to age out stale candidates/theories
            // and regenerate the markdown so the operator sees current state.
            var results = await _observationCoordinator
                .RunAllAsync(transcripts, ct).ConfigureAwait(false);

            foreach (var r in results)
            {
                if (r.Failure is not null)
                {
                    _logger.LogWarning(
                        "DreamService: observation target {Target} failed: {Message}",
                        r.TargetName, r.Failure.Message);
                    continue;
                }

                _logger.LogInformation(
                    "DreamService: observation target {Target} — " +
                    "phase1: {Proposed} proposed/{Grounded} grounded → " +
                    "{NewCands} new candidate(s), {Matched} matched; " +
                    "phase2: {Eligible} evaluated, {Promoted} promoted, " +
                    "{Refined} refined, {Rejected} rejected, " +
                    "{CandsAged} candidates aged out, {ThriesAged} theories aged out",
                    r.TargetName,
                    r.ExtractionResult?.ProposalsReceived ?? 0,
                    r.ExtractionResult?.ProposalsGrounded ?? 0,
                    r.ExtractionResult?.NewCandidatesCreated ?? 0,
                    r.ExtractionResult?.MatchedExistingCandidates ?? 0,
                    r.EvaluationResult?.CandidatesEvaluated ?? 0,
                    r.EvaluationResult?.CandidatesPromoted ?? 0,
                    r.EvaluationResult?.CandidatesRefined ?? 0,
                    r.EvaluationResult?.CandidatesRejected ?? 0,
                    r.EvaluationResult?.CandidatesAged ?? 0,
                    r.EvaluationResult?.TheoriesAged ?? 0);
            }
        });
    }

    /// <summary>
    /// Analyzes the accumulated conversation log for durable user preference patterns
    /// and saves inferred preferences as tagged memory entries.
    /// Always clears the log after the pass to prevent unbounded growth.
    /// </summary>
    private async Task RunPreferenceInferencePassAsync(CancellationToken ct)
    {
        if (_conversationLog is null || !_options.PreferenceInferenceEnabled)
            return;

        var entries = await _conversationLog.ReadAllAsync();
        if (entries.Count == 0)
            return;

        _logger.LogInformation("DreamService: preference inference pass — {Count} log entries to analyze", entries.Count);

        try
        {
            await RunPassAsync("preference inference", async () =>
            {
            // Build user message: turns grouped by session
            var userMessage = new StringBuilder();
            userMessage.AppendLine("Review the following conversation log for durable user preference patterns:");
            userMessage.AppendLine();

            var bySession = entries
                .GroupBy(e => e.SessionId)
                .ToDictionary(g => g.Key, g => g.ToList());

            foreach (var (sessionId, sessionEntries) in bySession)
            {
                userMessage.AppendLine($"## Session: {sessionId}");
                foreach (var e in sessionEntries)
                    userMessage.AppendLine($"[{e.Role}] {e.Content}");
                userMessage.AppendLine();
            }

            // Append recent feedback signals as additional quality context
            if (_feedbackStore is not null)
            {
                var recentFeedback = await _feedbackStore.QueryRecentAsync(
                    since: DateTimeOffset.UtcNow.AddDays(-7),
                    maxResults: 50);

                if (recentFeedback.Count > 0)
                {
                    userMessage.AppendLine("Recent feedback signals (last 7 days):");
                    foreach (var fb in recentFeedback)
                    {
                        var detail = string.IsNullOrWhiteSpace(fb.Detail) ? string.Empty : $" (\"{fb.Detail}\")";
                        userMessage.AppendLine($"- [{fb.SignalType}] session {fb.SessionId}: {fb.Summary}{detail}");
                    }
                    userMessage.AppendLine();
                    _logger.LogDebug("DreamService: injected {Count} feedback signal(s) into pref inference prompt", recentFeedback.Count);
                }
            }

            var result = await InvokeDreamPassAsync<PrefDreamResultDto>(
                "preference inference",
                _prefDreamDirective ?? BuiltInPrefDirective,
                userMessage.ToString(),
                ct);
            if (result is not null)
            {
                var saved = 0;
                var reinforced = 0;

                foreach (var dto in result.ToSave ?? [])
                {
                    if (string.IsNullOrWhiteSpace(dto.Content))
                        continue;

                    // Ensure "inferred" tag is present
                    var tags = new List<string>(dto.Tags ?? []);
                    if (!tags.Contains("inferred", StringComparer.OrdinalIgnoreCase))
                        tags.Insert(0, "inferred");

                    // Merge metadata, ensuring source=inferred
                    var metadata = new Dictionary<string, string>(
                        dto.Metadata ?? new Dictionary<string, string>(),
                        StringComparer.OrdinalIgnoreCase)
                    {
                        ["source"] = "inferred"
                    };

                    var entry = new MemoryEntry(
                        Id: Guid.NewGuid().ToString("N")[..12],
                        Content: dto.Content.Trim(),
                        Category: string.IsNullOrWhiteSpace(dto.Category) ? "user-preferences/inferred" : dto.Category.Trim(),
                        Tags: tags,
                        CreatedAt: DateTimeOffset.UtcNow,
                        UpdatedAt: DateTimeOffset.UtcNow,
                        Metadata: metadata);

                    if ((await SaveOrReinforceExactAsync(entry, ct)).Action == MemorySaveAction.Reinforced)
                    {
                        reinforced++;
                        continue;
                    }

                    saved++;
                    _logger.LogDebug("DreamService: saved inferred preference {Id}: {Content}", entry.Id, entry.Content);
                }

                _logger.LogInformation(
                    "DreamService: preference inference pass complete — {Saved} preference(s) inferred, {Reinforced} reinforced",
                    saved, reinforced);
            }
            });
        }
        finally
        {
            // Always clear the log regardless of LLM success/failure to prevent unbounded growth
            await _conversationLog.ClearAsync();
            _logger.LogDebug("DreamService: conversation log cleared after preference inference pass");
        }
    }

    /// <summary>
    /// Reviews recent tier-routing decisions and writes an updated <c>tier-selector.json</c>
    /// when the LLM detects systematic mis-routing. Skipped when fewer than 10 entries exist.
    /// </summary>
    private async Task RunTierRoutingReviewPassAsync(CancellationToken ct)
    {
        if (_tierRoutingLogger is null || !_options.TierRoutingReviewEnabled)
            return;

        // Pinned at 200 even though the cap is now configurable (default 1500). The analyzer's
        // prompt cost is independent of entry count, so we could read more — but more entries
        // also mean more file-IO and more cluster permutations, and 200 has been shown to
        // surface every detection rule reliably. Bump if needed; do not silently widen.
        // The window matters as much as the cap. The log is append-only and this reads its tail,
        // so an agent that has stopped routing anything still presented the same trailing
        // entries every cycle — the pass had no way to run out of input. With a window the
        // input drains and the ≥10 threshold below eventually stops the pass on its own.
        var since = _options.TierRoutingReviewWindow > TimeSpan.Zero
            ? _clock.Now - _options.TierRoutingReviewWindow
            : (DateTimeOffset?)null;

        var entries = await _tierRoutingLogger.ReadRecentAsync(200, since);
        if (entries.Count < 10)
        {
            _logger.LogDebug(
                "DreamService: tier routing review — only {Count} entries in the last {Days:F0}d; skipping (need ≥ 10)",
                entries.Count, _options.TierRoutingReviewWindow.TotalDays);
            return;
        }

        _logger.LogInformation(
            "DreamService: tier routing review pass — {Count} routing entries",
            entries.Count);

        var configPath = ResolvePath("tier-selector.json", _profileOptions.BasePath);
        TierSelectorConfig? currentConfig = null;
        if (File.Exists(configPath))
        {
            try
            {
                var configJson = await File.ReadAllTextAsync(configPath);
                currentConfig = JsonSerializer.Deserialize<TierSelectorConfig>(configJson, JsonOptions);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "DreamService: failed to parse tier-selector.json at {Path}", configPath);
            }
        }

        // Tier→model map lets the analyzer compute per-tier USD cost deltas on threshold scans
        // and flagged clusters. Without it those deltas are null and the LLM has no cost signal
        // to weigh against quality — which is how balancedCeiling drifted to its floor. The
        // High cost floor (see DreamOptions) ensures a Balanced→High shift never projects as
        // zero-cost when High currently shares Balanced's model.
        IReadOnlyDictionary<ModelTier, string?>? tierModelMap = _tieredRegistry is null
            ? null
            : new Dictionary<ModelTier, string?>
            {
                [ModelTier.Low]      = _tieredRegistry.GetModelId(ModelTier.Low),
                [ModelTier.Balanced] = _tieredRegistry.GetModelId(ModelTier.Balanced),
                [ModelTier.High]     = _tieredRegistry.GetModelId(ModelTier.High),
            };

        // Pre-aggregate the raw entries into a structured analysis so the LLM
        // works against deterministic statistics instead of recomputing them.
        // This decouples prompt size from entry count — N entries collapse to ~M clusters.
        var analysis = TierRoutingAnalyzer.Analyze(
            entries, currentConfig, _pricingRows, tierModelMap,
            _options.TierRoutingHighCostFloorMultiplier);

        var analysisJson = JsonSerializer.Serialize(analysis, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        });

        var userMessage = new StringBuilder();
        userMessage.AppendLine("Pre-aggregated tier-routing analysis for review:");
        userMessage.AppendLine();
        userMessage.AppendLine(analysisJson);

        if (currentConfig is not null)
        {
            userMessage.AppendLine();
            userMessage.AppendLine("Current tier-selector.json:");
            userMessage.AppendLine(JsonSerializer.Serialize(currentConfig, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = true
            }));
        }

        // A null threshold means "compiled default", not "unset". Without the resolved values the
        // LLM guessed a baseline (0.46) and wrote a "raise" that lowered the live ceiling (#844).
        userMessage.AppendLine();
        userMessage.AppendLine(EffectiveThresholdsBlock(currentConfig));

        var result = await InvokeDreamPassAsync<TierRoutingReviewResultDto>(
            "tier routing review",
            _tierRoutingDirective ?? BuiltInTierRoutingDirective,
            userMessage.ToString(),
            ct,
            TierRoutingFingerprint(entries, currentConfig is null
                ? null
                : JsonSerializer.Serialize(currentConfig, JsonOptions)));
        if (result is null) return;

        // Save anti-pattern entries regardless of whether the config changed
        if (result.AntiPatterns is { Count: > 0 })
        {
            var savedAntiPatterns = 0;
            var reinforcedAntiPatterns = 0;
            foreach (var ap in result.AntiPatterns)
            {
                if (string.IsNullOrWhiteSpace(ap.Content)) continue;

                var content = string.IsNullOrWhiteSpace(ap.Detail)
                    ? ap.Content.Trim()
                    : $"{ap.Content.Trim()}\n\nDetail: {ap.Detail.Trim()}";

                var entry = new MemoryEntry(
                    Id: Guid.NewGuid().ToString("N")[..12],
                    Content: content,
                    Category: "anti-patterns/routing",
                    Tags: ["routing", "anti-pattern", "dream"],
                    CreatedAt: DateTimeOffset.UtcNow,
                    UpdatedAt: DateTimeOffset.UtcNow);

                if ((await SaveOrReinforceExactAsync(entry, ct)).Action == MemorySaveAction.Reinforced)
                {
                    reinforcedAntiPatterns++;
                    continue;
                }

                savedAntiPatterns++;
                _logger.LogInformation(
                    "DreamService: tier routing review saved anti-pattern entry: {Content}",
                    ap.Content);
            }
            _logger.LogInformation(
                "DreamService: tier routing review — {Count} anti-pattern entry(ies) saved, {Reinforced} reinforced",
                savedAntiPatterns, reinforcedAntiPatterns);
        }

        if (result.NoChangeNeeded == true)
        {
            _logger.LogInformation("DreamService: tier routing review — no config change needed");
            return;
        }

        if (result.Config is null)
        {
            _logger.LogWarning("DreamService: tier routing review — LLM said change needed but returned no config; skipping");
            return;
        }

        // Deterministic ratchet-stop (nothing trusts the LLM): never apply a balancedCeiling
        // DECREASE while the observed High-tier routing share already exceeds the target.
        var highPct = analysis.GlobalStats.ByTier
            .FirstOrDefault(t => t.Tier == ModelTier.High)?.Pct ?? 0.0;
        // The guard compares effective ceilings (null = compiled default) on both sides, since
        // result.Config replaces the whole file: a null proposal can lower a tuned ceiling (#844).
        result.Config.BalancedCeiling = GuardBalancedCeilingDecrease(
            result.Config.BalancedCeiling, currentConfig?.BalancedCeiling,
            highPct, _options.TierRoutingHighTargetPct, _logger);

        var writeOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        };
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(result.Config, writeOptions));

        _logger.LogInformation(
            "DreamService: tier routing review updated tier-selector.json — notes: {Notes}",
            result.Config.Notes ?? "(none)");
    }

    /// <summary>
    /// The tier-routing review's statement of the thresholds in force: each one resolved the way
    /// the selector resolves it (null → compiled default, else clamped), with its source (#844).
    /// </summary>
    internal static string EffectiveThresholdsBlock(TierSelectorConfig? currentConfig)
    {
        static string Source(double? raw) => raw is null ? "compiled default" : "from tier-selector.json";
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"""
            Effective thresholds in force (the selector's values after resolving nulls to compiled
            defaults and clamping to guardrails — compare any proposal against THESE, not against
            the raw file, where null means "compiled default"):
            - lowCeiling = {TierSelectorDefaults.EffectiveLowCeiling(currentConfig):0.00} ({Source(currentConfig?.LowCeiling)}; allowed [{TierSelectorDefaults.MinLowCeiling:0.00}, {TierSelectorDefaults.MaxLowCeiling:0.00}])
            - balancedCeiling = {TierSelectorDefaults.EffectiveBalancedCeiling(currentConfig):0.00} ({Source(currentConfig?.BalancedCeiling)}; allowed [{TierSelectorDefaults.MinBalancedCeiling:0.00}, {TierSelectorDefaults.MaxBalancedCeiling:0.00}])
            A value you return replaces the effective one: returning a balancedCeiling below
            {TierSelectorDefaults.EffectiveBalancedCeiling(currentConfig):0.00} LOWERS it and routes more traffic to High.
            To leave a threshold unchanged, return it exactly as the current tier-selector.json has
            it (null stays null).
            """);
    }

    /// <summary>
    /// Deterministic ratchet-stop for the tier-routing review pass. Returns the balancedCeiling
    /// that should actually be written: the LLM's <paramref name="proposed"/> value, EXCEPT a
    /// DECREASE is rejected (the file's <paramref name="current"/> value is kept, null included)
    /// while the observed High-tier routing share exceeds <paramref name="targetPct"/>. A lower
    /// balancedCeiling pushes more traffic into High, so honoring such a proposal while already
    /// over budget is the exact drift this guard prevents. Both sides are compared as EFFECTIVE
    /// ceilings — a null is the compiled default — because the proposal replaces the whole file:
    /// a null proposal over a tuned 0.65 lowers it to the default (#844). The cost floor makes
    /// the LLM unlikely to propose a decrease; this enforces it in code regardless. Exposed as
    /// <c>internal static</c> for unit testing.
    /// </summary>
    internal static double? GuardBalancedCeilingDecrease(
        double? proposed, double? current, double highPct, double targetPct, ILogger logger)
    {
        static double Effective(double? value) => TierSelectorDefaults.Resolve(value,
            TierSelectorDefaults.BalancedCeiling, TierSelectorDefaults.MinBalancedCeiling, TierSelectorDefaults.MaxBalancedCeiling);

        var from = Effective(current);
        var to = Effective(proposed);
        if (to >= from)
            return proposed;

        if (highPct > targetPct)
        {
            logger.LogWarning(
                "DreamService: tier routing review — rejecting balancedCeiling decrease {From}→{To}; " +
                "High routing share {HighPct:F1}% exceeds target {Target:F1}% (held at current)",
                from, to, highPct, targetPct);
            return current;
        }

        // Allowed, but say so plainly: the LLM's notes have called a decrease a raise (#844).
        logger.LogInformation(
            "DreamService: tier routing review — lowering balancedCeiling {From}→{To} (routes more traffic to High)",
            from, to);
        return proposed;
    }

    // ── Built-in sequence skill directive ────────────────────────────────────
    private const string BuiltInSequenceSkillDirective = """
        You are a procedural skill synthesis assistant. Analyze the tool-call sequences
        provided and identify repeated multi-step workflows (2+ tools, 3+ sessions).
        Return a JSON object with a "toSave" array of skill objects, each with
        "name", "summary", and "content" fields. If no patterns found: { "toSave": [] }
        """;

    /// <summary>
    /// Analyzes tool-call sequences across recent sessions to detect repeated action patterns
    /// and synthesize them into reusable skills. Requires <see cref="IToolCallLog"/> and
    /// <see cref="ISkillStore"/> to be available.
    /// </summary>
    internal async Task RunSequenceSkillDetectionPassAsync(CancellationToken ct)
    {
        if (_toolCallLog is null || _skillStore is null || !_options.SequenceSkillDetectionEnabled)
            return;

        await RunPassAsync("sequence skill detection", async () =>
        {
            var events = await _toolCallLog.QueryRecentAsync(
                DateTimeOffset.UtcNow.AddDays(-14), maxResults: 10_000);

            if (events.Count < 10)
            {
                _logger.LogDebug(
                    "DreamService: sequence skill detection — only {Count} tool-call events; skipping",
                    events.Count);
                return;
            }

            _logger.LogInformation(
                "DreamService: sequence skill detection pass — {Count} tool-call events",
                events.Count);

            // Group by session and build per-session tool sequences
            var sessions = events
                .GroupBy(e => e.SessionId)
                .Where(g => g.Count() >= 2) // Only sessions with 2+ tool calls
                .ToDictionary(g => g.Key, g => g.OrderBy(e => e.Timestamp).ToList());

            if (sessions.Count < 3)
            {
                _logger.LogDebug("DreamService: sequence skill detection — fewer than 3 multi-tool sessions; skipping");
                return;
            }

            // Get existing skill names to avoid duplicates
            var existingSkills = await _skillStore.ListAsync();
            var existingNames = existingSkills.Select(s => s.Name).ToList();

            // Build prompt with session sequences
            var userMessage = new StringBuilder();
            userMessage.AppendLine($"Tool-call sequences from {sessions.Count} recent sessions:");
            userMessage.AppendLine();

            foreach (var (sessionId, calls) in sessions.Take(50)) // Cap at 50 sessions
            {
                userMessage.AppendLine($"Session {sessionId} ({calls.Count} calls):");
                foreach (var call in calls)
                {
                    var status = call.Succeeded ? "ok" : "failed";
                    var args = string.IsNullOrEmpty(call.ArgumentsSummary) ? "" : $" args=[{call.ArgumentsSummary}]";
                    userMessage.AppendLine($"  {call.ToolName}{args} → {status} ({call.DurationMs}ms)");
                }
                userMessage.AppendLine();
            }

            if (existingNames.Count > 0)
            {
                userMessage.AppendLine("Existing skills (do not duplicate):");
                foreach (var name in existingNames)
                    userMessage.AppendLine($"  - {name}");
            }

            var result = await InvokeDreamPassAsync<SequenceSkillResultDto>(
                "sequence skill detection",
                _sequenceSkillDirective ?? BuiltInSequenceSkillDirective,
                userMessage.ToString(),
                ct,
                EventWatermarkFingerprint(events.Select(e => e.Timestamp)));
            if (result is null) return;
            var created = 0;
            var protectedNames = ProtectedSkillNames(existingSkills);

            foreach (var dto in result?.ToSave ?? [])
            {
                if (string.IsNullOrWhiteSpace(dto.Name) || string.IsNullOrWhiteSpace(dto.Content))
                    continue;

                var name = dto.Name.Trim();
                if (protectedNames.Contains(name))
                {
                    LogCodeOwnedRefusal("sequence skill detection", name);
                    continue;
                }

                // Skip if skill already exists — under the trimmed name, which is what gets saved
                var existing = await _skillStore.GetAsync(name);
                if (existing is not null)
                {
                    _logger.LogDebug("DreamService: sequence skill '{Name}' already exists; skipping", name);
                    continue;
                }

                var skill = new Skill(
                    Name: name,
                    Summary: dto.Summary?.Trim() ?? name,
                    Content: dto.Content.Trim(),
                    CreatedAt: DateTimeOffset.UtcNow,
                    UpdatedAt: DateTimeOffset.UtcNow);

                await _skillStore.SaveAsync(skill);
                created++;
                _logger.LogInformation(
                    "DreamService: sequence skill detection created skill '{Name}': {Summary}",
                    skill.Name, skill.Summary);
            }

            _logger.LogInformation(
                "DreamService: sequence skill detection pass complete — {Created} skills created from {SessionCount} sessions",
                created, sessions.Count);
        });
    }

    // ── Wisp failure analysis ─────────────────────────────────────────────

    private const string BuiltInWispFailureDirective = """
        You are analyzing wisp pipeline execution records to identify recurring failure patterns.
        Wisps are lightweight multi-step pipelines with tool invocations. Each record shows whether
        the wisp succeeded or failed, which step failed, and the failure classification.

        Analyze the provided records and respond with a JSON object containing:
        {
          "patterns": [
            {
              "description": "Human-readable description of the recurring pattern",
              "failureCategory": "Structural|External|Data|Judgment",
              "frequency": 3,
              "affectedSteps": ["step_id_1"],
              "recommendation": "What to change in the generating skill or tool usage"
            }
          ],
          "skillUpdates": [
            {
              "name": "skill-name-to-update",
              "annotation": "Negative example or correction to append to the skill content"
            }
          ]
        }

        Only include patterns with frequency >= 3. Only include skill updates when you are confident
        the correction is valid. Return empty arrays if no patterns are found.
        Successful patterns worth saving as reusable assets are handled by the separate
        wisp-success-dream pass — do not surface them here.
        """;

    /// <summary>
    /// Analyzes wisp execution records to detect recurring failure patterns and propose
    /// skill corrections. Requires <see cref="IWispExecutionLog"/> and <see cref="ISkillStore"/>.
    /// </summary>
    internal async Task RunWispFailureAnalysisPassAsync(CancellationToken ct)
    {
        if (_wispExecutionLog is null || _skillStore is null || !_options.WispFailureAnalysisEnabled)
            return;

        await RunPassAsync("wisp failure analysis", async () =>
        {
            // Uncapped: QueryRecentAsync keeps the oldest records when capped, which would
            // drop the newest failures. The prompt is bounded per group below (#791).
            var records = await _wispExecutionLog.QueryRecentAsync(
                DateTimeOffset.UtcNow.AddDays(-14), maxResults: int.MaxValue);

            if (records.Count < 5)
            {
                _logger.LogDebug(
                    "DreamService: wisp failure analysis — only {Count} records; skipping",
                    records.Count);
                return;
            }

            _logger.LogInformation(
                "DreamService: wisp failure analysis pass — {Count} records ({Failures} failures)",
                records.Count, records.Count(r => !r.Succeeded));

            // Build prompt with execution records summary
            var userMessage = new StringBuilder();
            userMessage.AppendLine($"Wisp execution records from the last 14 days ({records.Count} total):");
            userMessage.AppendLine();

            // Group by description for pattern detection
            var byDescription = records
                .GroupBy(r => r.Description)
                .OrderByDescending(g => g.Count(r => !r.Succeeded))
                .Take(30);

            foreach (var group in byDescription)
            {
                var total = group.Count();
                var failures = group.Count(r => !r.Succeeded);
                var corrections = group.Count(r => r.RetryOf is not null);
                userMessage.AppendLine($"### \"{group.Key}\" ({total} runs, {failures} failures, {corrections} corrections)");

                foreach (var record in group.OrderByDescending(r => r.Timestamp).Take(5))
                {
                    var status = record.Succeeded ? "ok" : $"FAILED ({record.FailureCategory})";
                    var step = record.FailedStepId is not null ? $" at step '{record.FailedStepId}'" : "";
                    var error = record.ErrorMessage is not null ? $" — {record.ErrorMessage}" : "";
                    var retry = record.RetryOf is not null ? " [retry]" : "";
                    userMessage.AppendLine($"  - {status}{step}{error}{retry} ({record.DurationMs}ms)");
                }
                userMessage.AppendLine();
            }

            // Include existing skill names for cross-reference
            var existingSkills = await _skillStore.ListAsync();
            if (existingSkills.Count > 0)
            {
                userMessage.AppendLine("Existing skills:");
                foreach (var skill in existingSkills.Take(30))
                    userMessage.AppendLine($"  - {skill.Name}: {skill.Summary}");
            }

            var result = await InvokeDreamPassAsync<WispFailureAnalysisResultDto>(
                "wisp failure analysis",
                _wispFailureDirective ?? BuiltInWispFailureDirective,
                userMessage.ToString(),
                ct,
                EventWatermarkFingerprint(records.Select(r => r.Timestamp)));
            if (result is null) return;
            var updated = 0;
            var protectedNames = ProtectedSkillNames(existingSkills);

            // Apply skill updates
            foreach (var update in result?.SkillUpdates ?? [])
            {
                if (string.IsNullOrWhiteSpace(update.Name) || string.IsNullOrWhiteSpace(update.Annotation))
                    continue;

                var targetName = update.Name.Trim();
                Skill? existing;
                if (protectedNames.TryGetValue(targetName, out var guideName))
                {
                    // A lesson about a code-owned tool guide goes to its companion skill (#699).
                    existing = CodeOwnedSkills.Companion(
                        await _skillStore.GetAsync(CodeOwnedSkills.CompanionName(guideName)),
                        guideName, DateTimeOffset.UtcNow);
                    targetName = existing.Name;
                }
                else
                {
                    existing = await _skillStore.GetAsync(targetName);
                }

                if (existing is null)
                {
                    _logger.LogDebug("DreamService: wisp failure analysis — skill '{Name}' not found; skipping update", update.Name);
                    continue;
                }

                var annotatedContent = existing.Content + $"\n\n## Wisp Failure Pattern\n\n{update.Annotation}";
                var updatedSkill = existing with
                {
                    Content = annotatedContent,
                    UpdatedAt = DateTimeOffset.UtcNow
                };

                await _skillStore.SaveAsync(updatedSkill);
                updated++;
                _logger.LogInformation(
                    "DreamService: wisp failure analysis annotated skill '{Name}' with failure pattern",
                    targetName);
            }

            // Log patterns and promotion candidates
            foreach (var pattern in result?.Patterns ?? [])
            {
                _logger.LogInformation(
                    "DreamService: wisp failure pattern — {Description} (category={Category}, freq={Frequency}): {Recommendation}",
                    pattern.Description, pattern.FailureCategory, pattern.Frequency, pattern.Recommendation);
            }

            _logger.LogInformation(
                "DreamService: wisp failure analysis pass complete — {Patterns} patterns, {Updates} skill updates",
                result?.Patterns?.Count ?? 0, updated);
        });
    }

    // ── MCP skill refresh (#615) ──────────────────────────────────────────

    // Kept in sync with src/RockBot.Agent/agent/mcp-skill-refresh-dream.md.
    internal const string BuiltInMcpSkillRefreshDirective = """
        You are refreshing an agent skill that documents one MCP server's tools. The server's tool
        surface changed since the skill was written, so parts of the skill may describe tool names,
        parameters or behaviour that no longer exist.

        You are given the skill's current markdown and the server's current tools, each with its
        description and input schema. The current schemas are authoritative.

        Rewrite the skill so every tool name, parameter name, type, required flag and enum value it
        mentions matches the current schemas:
        - Fix statements the schemas contradict, and correct the arguments in examples.
        - Remove references to tools that no longer exist.
        - Keep everything the schemas don't contradict: procedures, pitfalls, account or ID
          mappings, examples, and sections other passes appended (such as "Wisp Failure Pattern").
        - Keep the existing structure and headings. Don't document tools the skill didn't cover,
          and don't pad.

        Respond with a JSON object:
        {
          "changed": true,
          "content": "the full rewritten skill markdown (empty when changed is false)",
          "notes": "one sentence on what changed, or why nothing needed to"
        }

        Set "changed" to false when the skill already agrees with the current schemas.
        """;

    /// <summary>
    /// Rewrites stale <c>mcp/{server}</c> skills against the server's live schemas and records a
    /// new surface baseline (#615). A skill is stale when its server's surface or version moved
    /// since its content was written (<see cref="IMcpSkillSurface.Evaluate"/>). Staleness is the
    /// pass's own change gate — a refreshed skill stops being stale — so no ledger fingerprint
    /// is used. Skills recorded for a server that now runs under another name are logged, not
    /// renamed.
    /// </summary>
    internal async Task RunMcpSkillRefreshPassAsync(CancellationToken ct)
    {
        if (_mcpSkillSurface is null || _skillStore is null || !_options.McpSkillRefreshEnabled)
            return;

        await RunPassAsync("mcp skill refresh", async () =>
        {
            var evaluated = (await _skillStore.ListAsync())
                .Where(s => McpSkillNames.TryGetServerName(s.Name, out _))
                .Select(s => (Skill: s, Freshness: _mcpSkillSurface.Evaluate(s)))
                .ToList();

            foreach (var (skill, freshness) in evaluated.Where(x => x.Freshness.Status == SkillFreshnessStatus.Renamed))
            {
                _logger.LogWarning(
                    "DreamService: mcp skill refresh — skill '{Skill}' is orphaned: {Reason}",
                    skill.Name, freshness.Reason);
            }

            var stale = evaluated
                .Where(x => x.Freshness.Status == SkillFreshnessStatus.Stale)
                .OrderBy(x => x.Skill.UpdatedAt ?? x.Skill.CreatedAt)
                .ToList();
            if (stale.Count == 0)
            {
                _logger.LogDebug("DreamService: mcp skill refresh — no stale mcp/ skills");
                return;
            }

            var batch = stale.Take(Math.Max(0, _options.McpSkillRefreshMaxPerCycle)).ToList();
            _logger.LogInformation(
                "DreamService: mcp skill refresh pass — {Stale} stale skill(s), refreshing {Batch}",
                stale.Count, batch.Count);

            var refreshed = 0;
            foreach (var (skill, freshness) in batch)
            {
                ct.ThrowIfCancellationRequested();
                McpSkillNames.TryGetServerName(skill.Name, out var server);

                // Baseline first: if the surface moves while we work, the next cycle sees it.
                var capture = _mcpSkillSurface.CaptureBaseline(skill.Name);
                if (capture.Baseline is null)
                {
                    _logger.LogDebug(
                        "DreamService: mcp skill refresh — skipping '{Skill}': {Reason}", skill.Name, capture.Reason);
                    continue;
                }

                var surfaceText = await _mcpSkillSurface.GetLiveSurfaceTextAsync(server, ct);
                if (string.IsNullOrWhiteSpace(surfaceText))
                {
                    _logger.LogDebug(
                        "DreamService: mcp skill refresh — skipping '{Skill}': schemas for '{Server}' unavailable",
                        skill.Name, server);
                    continue;
                }

                var userMessage = new StringBuilder()
                    .Append("Skill: ").AppendLine(skill.Name)
                    .Append("Why it is stale: ").AppendLine(freshness.Reason)
                    .AppendLine()
                    .Append("## Current tools on MCP server '").Append(server).AppendLine("'")
                    .AppendLine()
                    .AppendLine(surfaceText)
                    .AppendLine()
                    .AppendLine("## Current skill markdown")
                    .AppendLine()
                    .AppendLine(skill.Content)
                    .ToString();

                var result = await InvokeDreamPassAsync<McpSkillRefreshResultDto>(
                    "mcp skill refresh",
                    _mcpSkillRefreshDirective ?? BuiltInMcpSkillRefreshDirective,
                    userMessage,
                    ct);
                if (result is null)
                    continue;

                if (await ApplyMcpSkillRefreshAsync(_skillStore, skill, result, capture.Baseline, _logger))
                    refreshed++;
            }

            _logger.LogInformation(
                "DreamService: mcp skill refresh pass complete — {Refreshed} of {Batch} refreshed, {Remaining} stale skill(s) left for later cycles",
                refreshed, batch.Count, stale.Count - refreshed);
        });
    }

    /// <summary>
    /// Saves one refresh result: the rewritten content when the model changed it, otherwise the
    /// existing content (now verified against the live schema); either way with the new
    /// baseline. Skips the save when another writer touched the skill since it was read.
    /// </summary>
    internal static async Task<bool> ApplyMcpSkillRefreshAsync(
        ISkillStore store,
        Skill original,
        McpSkillRefreshResultDto result,
        SkillSurfaceBaseline baseline,
        ILogger logger)
    {
        var current = await store.GetAsync(original.Name);
        if (current is null || current.UpdatedAt != original.UpdatedAt)
        {
            logger.LogDebug(
                "DreamService: mcp skill refresh — '{Skill}' changed or vanished while refreshing; leaving it for the next cycle",
                original.Name);
            return false;
        }

        var rewritten = result.Changed && !string.IsNullOrWhiteSpace(result.Content);
        await store.SaveAsync(current with
        {
            Content = rewritten ? result.Content!.Trim() : current.Content,
            UpdatedAt = DateTimeOffset.UtcNow,
            SurfaceBaseline = baseline
        });

        logger.LogInformation(
            "DreamService: mcp skill refresh {Action} '{Skill}': {Notes}",
            rewritten ? "rewrote" : "re-verified", original.Name, result.Notes ?? "(no notes)");
        return true;
    }

    internal sealed record McpSkillRefreshResultDto
    {
        public bool Changed { get; init; }
        public string? Content { get; init; }
        public string? Notes { get; init; }
    }

    private sealed record WispFailureAnalysisResultDto
    {
        public List<WispPatternDto>? Patterns { get; init; }
        public List<WispSkillUpdateDto>? SkillUpdates { get; init; }
    }

    private sealed record WispPatternDto
    {
        public string? Description { get; init; }
        public string? FailureCategory { get; init; }
        public int Frequency { get; init; }
        public List<string>? AffectedSteps { get; init; }
        public string? Recommendation { get; init; }
    }

    private sealed record WispSkillUpdateDto
    {
        public string? Name { get; init; }
        public string? Annotation { get; init; }
    }

    /// <summary>
    /// Symmetric complement to <see cref="RunWispFailureAnalysisPassAsync"/>. Detects wisp
    /// definitions that have repeated successfully across distinct sessions and promotes them
    /// to validated skill resources via <see cref="ISkillStore.AttachResourceAsync"/>.
    /// Promotions land non-provisional because the dream pass operates on observed repetition;
    /// the in-session promotion path (<c>promote_skill_asset</c>) is the one that lands provisional.
    /// </summary>
    private async Task RunWispSuccessAnalysisPassAsync(CancellationToken ct)
    {
        if (!_options.WispSuccessAnalysisEnabled || _wispExecutionLog is null || _skillStore is null)
            return;

        await RunPassAsync("wisp success analysis", async () =>
        {
            var threshold = Math.Max(1, _options.WispSuccessFrequencyThreshold);
            // Uncapped: QueryRecentAsync keeps the oldest records when capped, which could
            // drop a group's recent failure and promote it anyway (#791).
            // Scheduled-task runs are read over a longer window, so a weekly task's runs can add
            // up to the threshold (#848); everything else keeps the 7-day window.
            var now = DateTimeOffset.UtcNow;
            var scheduledLookback = _options.ScheduledWispSuccessLookback;
            var widest = scheduledLookback > WispSuccessLookback ? scheduledLookback : WispSuccessLookback;
            var records = (await _wispExecutionLog.QueryRecentAsync(now - widest, maxResults: int.MaxValue))
                .Where(r => InWispSuccessWindow(r, now, scheduledLookback))
                .ToList();

            if (records.Count < threshold)
            {
                _logger.LogDebug(
                    "DreamService: wisp success analysis — only {Count} records; skipping",
                    records.Count);
                return;
            }

            // Group by ShapeHash when present (collapses runs that differ only by
            // description text or per-run literal values such as dates and account
            // ids), falling back to DefinitionHash for legacy records written before
            // the shape hash existed. Keep groups where every recorded run
            // succeeded and the cumulative count meets the threshold. Tighter than
            // the failure pass intentionally — we want zero false positives.
            var groups = GroupWispSuccessRecords(records, threshold);

            if (groups.Count == 0)
            {
                _logger.LogDebug("DreamService: wisp success analysis — no candidate groups; skipping");
                return;
            }

            // Resolve invokingSkill for each group: the most recently invoked skill in
            // any contributing session whose timestamp precedes that session's wisp run.
            var existingSkills = await _skillStore.ListAsync();
            var existingSkillNames = existingSkills.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var candidates = new List<WispSuccessCandidate>();
            foreach (var group in groups)
            {
                var hash = group.Key!;
                var representative = group.First();
                string? invokingSkill = null;

                if (_skillUsageStore is not null)
                {
                    foreach (var record in group.Where(r => !string.IsNullOrEmpty(r.SessionId)).OrderByDescending(r => r.Timestamp))
                    {
                        var events = await _skillUsageStore.GetBySessionAsync(record.SessionId!, ct);
                        var beforeWisp = events
                            .Where(e => e.Timestamp <= record.Timestamp && existingSkillNames.Contains(e.SkillName))
                            .OrderByDescending(e => e.Timestamp)
                            .FirstOrDefault();
                        if (beforeWisp is not null)
                        {
                            invokingSkill = beforeWisp.SkillName;
                            break;
                        }
                    }
                }

                if (invokingSkill is null)
                    continue;  // no target skill — cannot promote

                // Recover canonical body from any record in the group that retained
                // one — prefer the oldest successful body so the saved asset matches
                // the earliest verified shape. Falls back to the log lookup (keyed
                // on DefinitionHash) when the in-memory records don't carry a body.
                var body = group
                    .Where(r => r.Succeeded && !string.IsNullOrEmpty(r.DefinitionBody))
                    .OrderBy(r => r.Timestamp)
                    .Select(r => r.DefinitionBody)
                    .FirstOrDefault();
                if (string.IsNullOrEmpty(body))
                    body = await _wispExecutionLog.GetCanonicalBodyAsync(representative.DefinitionHash, ct);
                if (string.IsNullOrEmpty(body))
                    continue;  // body unavailable (oversize / pre-Phase-1 record)

                candidates.Add(new WispSuccessCandidate(
                    DefinitionHash: hash,
                    Frequency: group.Count(),
                    DistinctSessions: group.Select(SuccessRunKey).OfType<string>().Distinct().Count(),
                    Description: representative.Description,
                    InvokingSkill: invokingSkill,
                    Body: body));
            }

            // The record window is uncapped, so bound the prompt here instead (#791).
            var resolvedCount = candidates.Count;
            candidates = SelectWispSuccessCandidatesForPrompt(
                candidates, existingSkills, MaxWispSuccessCandidatesPerPass);

            if (candidates.Count == 0)
            {
                _logger.LogDebug("DreamService: wisp success analysis — no resolvable candidates; skipping");
                return;
            }

            _logger.LogInformation(
                "DreamService: wisp success analysis pass — {Count} candidates ({Resolved} resolved before dropping already-attached shapes and capping)",
                candidates.Count, resolvedCount);

            // Build the prompt
            var userMessage = new StringBuilder();
            userMessage.AppendLine($"Successful wisp pattern candidates ({candidates.Count}):");
            userMessage.AppendLine();
            foreach (var c in candidates)
            {
                userMessage.AppendLine($"### definitionHash: {c.DefinitionHash}");
                userMessage.AppendLine($"- frequency: {c.Frequency}");
                userMessage.AppendLine($"- distinctSessions: {c.DistinctSessions}");
                userMessage.AppendLine($"- description: {c.Description}");
                userMessage.AppendLine($"- invokingSkill: {c.InvokingSkill}");
                var preview = c.Body.Length > 1024 ? c.Body[..1024] + "...(truncated)" : c.Body;
                userMessage.AppendLine($"- bodyPreview:");
                userMessage.AppendLine("```json");
                userMessage.AppendLine(preview);
                userMessage.AppendLine("```");
                userMessage.AppendLine();
            }
            userMessage.AppendLine("Existing skills (eligible promotion targets):");
            foreach (var s in existingSkills.Take(40))
                userMessage.AppendLine($"  - {s.Name}: {s.Summary}");

            var result = await InvokeDreamPassAsync<WispSuccessAnalysisResultDto>(
                "wisp success analysis",
                _wispSuccessDirective ?? BuiltInWispSuccessDirective,
                userMessage.ToString(),
                ct,
                EventWatermarkFingerprint(records.Select(r => r.Timestamp)));
            if (result is null) return;

            var attached = await ApplyWispSuccessPromotionsAsync(
                _skillStore, candidates, existingSkillNames, result.Promotions, _logger, ct, _mcpToolDirectory);

            _logger.LogInformation(
                "DreamService: wisp success analysis pass complete — {Attached}/{Total} promotions attached",
                attached, result.Promotions?.Count ?? 0);
        });
    }

    /// <summary>
    /// Apply loop extracted as a static helper so unit tests can drive the attach
    /// logic without standing up the full DreamService + LLM stack.
    /// </summary>
    /// <summary>
    /// Most candidates rendered into one wisp success-analysis prompt. Each candidate
    /// carries a body preview of up to 1 KB, so this bounds the request size now that the
    /// pass reads its whole record window.
    /// </summary>
    internal const int MaxWispSuccessCandidatesPerPass = 30;

    /// <summary>
    /// The groups of runs the success pass considers: same shape, every run succeeded, at least
    /// <paramref name="threshold"/> runs. A run of a saved wisp by reference (#899) is left out:
    /// it is a use of a resource a skill already has, not a pattern to promote.
    /// </summary>
    internal static List<IGrouping<string, WispExecutionRecord>> GroupWispSuccessRecords(
        IEnumerable<WispExecutionRecord> records, int threshold) =>
        records
            .Where(r => string.IsNullOrEmpty(r.SavedFrom))
            .Where(r => !string.IsNullOrEmpty(r.ShapeHash) || !string.IsNullOrEmpty(r.DefinitionHash))
            .GroupBy(r => !string.IsNullOrEmpty(r.ShapeHash) ? r.ShapeHash! : r.DefinitionHash)
            .Where(g => g.Count() >= threshold && g.All(r => r.Succeeded))
            .ToList();

    /// <summary>
    /// Chooses which success candidates go into the prompt. Drops candidates whose shape
    /// is already attached to their invoking skill (re-presenting them every cycle would
    /// crowd out new patterns once the cap applies), then keeps the
    /// <paramref name="max"/> most frequent, breaking ties by distinct sessions.
    /// </summary>
    internal static List<WispSuccessCandidate> SelectWispSuccessCandidatesForPrompt(
        IReadOnlyList<WispSuccessCandidate> candidates,
        IReadOnlyList<Skill> existingSkills,
        int max)
    {
        var attachedBySkill = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var skill in existingSkills)
        {
            if (skill.Manifest is null)
                continue;
            var hashes = skill.Manifest
                .Select(r => r.DefinitionHash)
                .Where(h => !string.IsNullOrEmpty(h))
                .Select(h => h!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (hashes.Count > 0)
                attachedBySkill.TryAdd(skill.Name, hashes);
        }

        return candidates
            .Where(c => !(attachedBySkill.TryGetValue(c.InvokingSkill, out var attached)
                          && attached.Contains(c.DefinitionHash)))
            .OrderByDescending(c => c.Frequency)
            .ThenByDescending(c => c.DistinctSessions)
            .Take(Math.Max(0, max))
            .ToList();
    }

    internal static async Task<int> ApplyWispSuccessPromotionsAsync(
        ISkillStore skillStore,
        IReadOnlyList<WispSuccessCandidate> candidates,
        HashSet<string> existingSkillNames,
        IReadOnlyList<WispSuccessPromotionDto>? promotions,
        Microsoft.Extensions.Logging.ILogger logger,
        CancellationToken ct,
        IMcpToolDirectory? mcpToolDirectory = null)
    {
        if (promotions is null || promotions.Count == 0)
            return 0;

        var attached = 0;
        foreach (var promotion in promotions)
        {
            if (string.IsNullOrWhiteSpace(promotion.TargetSkill)
                || string.IsNullOrWhiteSpace(promotion.Filename)
                || string.IsNullOrWhiteSpace(promotion.DefinitionHash))
                continue;

            if (!existingSkillNames.Contains(promotion.TargetSkill))
            {
                logger.LogDebug(
                    "DreamService: wisp success — target skill '{Skill}' not found; skipping promotion of {Hash}",
                    promotion.TargetSkill, promotion.DefinitionHash);
                continue;
            }

            var candidate = candidates.FirstOrDefault(c => c.DefinitionHash == promotion.DefinitionHash);
            if (candidate is null)
            {
                logger.LogDebug(
                    "DreamService: wisp success — promotion references unknown hash {Hash}; skipping",
                    promotion.DefinitionHash);
                continue;
            }

            var resourceType = promotion.ResourceType ?? SkillResourceType.Wisp;
            var description = string.IsNullOrWhiteSpace(promotion.Description)
                ? candidate.Description
                : promotion.Description!;

            // Pre-build the manifest entry so Provisional=false (dream-pass promotions
            // are observed-repetition validated, not hypotheses) and DefinitionHash
            // matches the source wisp record's hash.
            // A wisp records the MCP tools it was proven against, so a later change to one
            // sends it back to provisional (#647).
            var fingerprints = resourceType == SkillResourceType.Wisp
                ? WispToolFingerprints.Capture(candidate.Body, mcpToolDirectory)
                : null;
            var entry = new SkillResource(
                promotion.Filename!, resourceType, description,
                Provisional: false,
                CreatedAt: DateTimeOffset.UtcNow,
                VerifyHint: null,
                DefinitionHash: candidate.DefinitionHash,
                ToolFingerprints: fingerprints);
            var input = new SkillResourceInput(
                promotion.Filename!, resourceType, description, candidate.Body,
                Provisional: false, ToolFingerprints: fingerprints);

            var ok = await skillStore.AttachResourceAsync(promotion.TargetSkill!, input, entry);
            if (ok)
            {
                attached++;
                logger.LogInformation(
                    "DreamService: wisp success — attached '{Filename}' to '{Skill}' (hash={Hash}, freq={Freq})",
                    promotion.Filename, promotion.TargetSkill, promotion.DefinitionHash, candidate.Frequency);
            }
        }

        return attached;
    }

    internal sealed record WispSuccessCandidate(
        string DefinitionHash,
        int Frequency,
        int DistinctSessions,
        string Description,
        string InvokingSkill,
        string Body);

    internal sealed record WispSuccessAnalysisResultDto
    {
        public List<WispSuccessPromotionDto>? Promotions { get; init; }
    }

    internal sealed record WispSuccessPromotionDto
    {
        public string? TargetSkill { get; init; }
        public string? Filename { get; init; }
        public SkillResourceType? ResourceType { get; init; }
        public string? Description { get; init; }
        public string? DefinitionHash { get; init; }
    }

    private const string BuiltInWispSuccessDirective = """
        You are analyzing wisp pipeline executions to identify successful patterns
        worth promoting to skill resources. Each candidate group shares the same
        definitionHash and has succeeded repeatedly with no failures.

        Respond with JSON:
        {
          "promotions": [
            {
              "targetSkill": "<existing skill name>",
              "filename": "<short-descriptive-filename.json>",
              "resourceType": "Wisp",
              "description": "<one line>",
              "definitionHash": "<hash from candidate>"
            }
          ]
        }

        Filter zero false positives over recall. Skip candidates whose invokingSkill
        is null or whose target skill is not in the existing-skills list. Empty
        promotions array is a fine answer.
        """;

    // ── Phase 5: Provisional resource validation/demotion ───────────────────────

    /// <summary>
    /// Sweeps every provisional skill resource and decides what to do with it
    /// based on how it has fared since it was attached. Wisp resources have a
    /// strong signal — wisp execution records sharing the resource's
    /// <see cref="SkillResource.DefinitionHash"/> count as direct success/failure.
    /// Non-wisp resources fall back to checkout events from
    /// <see cref="ISkillResourceUsageStore"/> as a soft positive signal.
    ///
    /// The decision is delegated to the static <see cref="DecideProvisionalAction"/>
    /// helper so unit tests can drive it without standing up the full DreamService stack.
    /// </summary>
    // ── Wisp tool drift (#647) ────────────────────────────────────────────

    /// <summary>Description prefix on a wisp resource sent back to provisional because a tool it calls changed.</summary>
    internal const string ToolChangedTagPrefix = "[tool changed: ";

    private static readonly System.Text.RegularExpressions.Regex ToolChangedTag =
        new(@"^\[tool changed: [^\]]*\] ", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Sends validated wisp resources back to provisional when an MCP tool they call changed since
    /// they were captured (#647): the tool's fingerprint moved, or its server is indexed and the
    /// tool is gone. A tool whose server isn't indexed, or whose fingerprint isn't known, is
    /// skipped — unknown isn't changed. The flagged entry's <c>CreatedAt</c> restarts the
    /// provisional validation window, so it is re-promoted only by successes on the new surface
    /// (and then re-stamped, see <see cref="RunProvisionalValidationPassAsync"/>). No LLM call.
    /// </summary>
    internal async Task RunWispToolDriftPassAsync(CancellationToken ct)
    {
        if (!_options.WispToolDriftEnabled || _skillStore is null || _mcpToolDirectory is null)
            return;

        await RunPassAsync("wisp tool drift", async () =>
        {
            var candidates = (await _skillStore.ListAsync())
                .Where(s => s.Manifest is not null)
                .SelectMany(s => s.Manifest!
                    .Where(r => r.Type == SkillResourceType.Wisp && !r.Provisional && r.ToolFingerprints is { Count: > 0 })
                    .Select(r => (Skill: s.Name, Resource: r)))
                .ToList();
            if (candidates.Count == 0)
                return;

            var flagged = 0;
            foreach (var (skillName, resource) in candidates)
            {
                ct.ThrowIfCancellationRequested();
                var changed = ChangedTools(resource, _mcpToolDirectory);
                if (changed.Count == 0)
                    continue;

                var tag = $"{ToolChangedTagPrefix}{string.Join(", ", changed)}] ";
                var entry = resource with
                {
                    Provisional = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                    Description = tag + ToolChangedTag.Replace(resource.Description, string.Empty)
                };
                if (await _skillStore.UpdateResourceMetadataAsync(skillName, entry))
                {
                    flagged++;
                    _logger.LogInformation(
                        "DreamService: wisp tool drift — '{File}' on '{Skill}' back to provisional; changed: {Tools}",
                        resource.Filename, skillName, string.Join(", ", changed));
                }
            }

            _logger.LogInformation(
                "DreamService: wisp tool drift pass complete — {Flagged} of {Total} validated wisp(s) flagged",
                flagged, candidates.Count);
        });
    }

    /// <summary>
    /// The <c>server/tool</c> keys of <paramref name="resource"/>'s recorded fingerprints whose
    /// tool changed: a different live fingerprint, or gone from a server that is indexed.
    /// </summary>
    internal static IReadOnlyList<string> ChangedTools(SkillResource resource, IMcpToolDirectory directory)
    {
        var changed = new List<string>();
        foreach (var (key, recorded) in resource.ToolFingerprints ?? new Dictionary<string, string>())
        {
            if (!WispToolFingerprints.TryParseKey(key, out var server, out var tool))
                continue;

            var live = directory.Resolve(server, tool);
            if (live is null)
            {
                if (directory.IsServerIndexed(server))
                    changed.Add(key);
                continue;
            }

            if (live.Fingerprint is { Length: > 0 } current
                && !string.Equals(current, recorded, StringComparison.Ordinal))
                changed.Add(key);
        }
        return changed;
    }

    /// <summary>
    /// A wisp entry being promoted: re-stamped with the fingerprints of the tools it now calls,
    /// since it was just validated against them, and stripped of a <c>[tool changed: …]</c> tag.
    /// </summary>
    internal async Task<SkillResource> RestampPromotedWispAsync(string skillName, SkillResource resource)
    {
        if (resource.Type != SkillResourceType.Wisp)
            return resource;

        var fingerprints = resource.ToolFingerprints;
        if (_mcpToolDirectory is not null)
        {
            var body = await _skillStore!.GetResourceAsync(skillName, resource.Filename);
            fingerprints = WispToolFingerprints.Capture(body, _mcpToolDirectory) ?? fingerprints;
        }

        return resource with
        {
            ToolFingerprints = fingerprints,
            Description = ToolChangedTag.Replace(resource.Description, string.Empty)
        };
    }

    private async Task RunProvisionalValidationPassAsync(CancellationToken ct)
    {
        if (!_options.ProvisionalValidationEnabled || _skillStore is null || _wispExecutionLog is null)
            return;

        await RunPassAsync("provisional resource validation", async () =>
        {
            var skills = await _skillStore.ListAsync();
            var provisional = skills
                .Where(s => s.Manifest is not null)
                .SelectMany(s => s.Manifest!.Where(r => r.Provisional).Select(r => (s.Name, Resource: r)))
                .ToList();

            if (provisional.Count == 0)
            {
                _logger.LogDebug("DreamService: provisional validation — no provisional resources; skipping");
                return;
            }

            _logger.LogInformation(
                "DreamService: provisional validation pass — {Count} provisional resource(s)",
                provisional.Count);

            var promoted = 0;
            var removed = 0;
            var staled = 0;
            var now = DateTimeOffset.UtcNow;

            foreach (var (skillName, resource) in provisional)
            {
                var since = resource.CreatedAt ?? DateTimeOffset.UtcNow.AddDays(-30);

                IReadOnlyList<WispExecutionRecord> wispRecords = [];
                if (!string.IsNullOrEmpty(resource.DefinitionHash))
                {
                    // Match new shape-hashed resources against either ShapeHash (preferred)
                    // or DefinitionHash (legacy resources written with a body hash). Uncapped:
                    // a capped QueryRecentAsync keeps the oldest records and would hide the
                    // recent runs the removal check looks at (#791).
                    wispRecords = await _wispExecutionLog.QueryByHashAsync(resource.DefinitionHash, since, ct);
                }

                IReadOnlyList<SkillResourceCheckoutEvent> checkouts = [];
                if (resource.Type != SkillResourceType.Wisp && _skillResourceUsageStore is not null)
                {
                    checkouts = await _skillResourceUsageStore.QueryCheckoutsAsync(
                        skillName, resource.Filename, since, ct);
                }

                var decision = DecideProvisionalAction(
                    resource, wispRecords, checkouts, now,
                    successThreshold: _options.ProvisionalSuccessThreshold,
                    failureThreshold: _options.ProvisionalFailureThreshold,
                    staleAfter: _options.ProvisionalStaleAfter);

                switch (decision.Action)
                {
                    case ProvisionalAction.Promote:
                        var promotedEntry = (await RestampPromotedWispAsync(skillName, resource)) with { Provisional = false };
                        if (await _skillStore.UpdateResourceMetadataAsync(skillName, promotedEntry))
                        {
                            promoted++;
                            _logger.LogInformation(
                                "DreamService: provisional validation — promoted '{File}' on '{Skill}' (successes={Successes})",
                                resource.Filename, skillName, decision.SuccessCount);
                        }
                        break;
                    case ProvisionalAction.Remove:
                        if (await _skillStore.RemoveResourceAsync(skillName, resource.Filename))
                        {
                            removed++;
                            _logger.LogInformation(
                                "DreamService: provisional validation — removed '{File}' on '{Skill}' (consecutiveFailures={Failures})",
                                resource.Filename, skillName, decision.ConsecutiveFailureCount);

                            if (_failureClusterStore is not null)
                            {
                                try
                                {
                                    var clusterKey = new ClusterKey(
                                        Server: "skill-resource",
                                        Tool: skillName,
                                        ErrorClass: resource.Filename);
                                    var sampleError = $"provisional resource removed after {decision.ConsecutiveFailureCount} consecutive failures";
                                    await _failureClusterStore.RecordAsync(
                                        clusterKey, sessionId: null, sampleError, now, ct);
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogWarning(ex,
                                        "DreamService: provisional validation — failed to record removal cluster for '{Skill}/{File}'",
                                        skillName, resource.Filename);
                                }
                            }
                        }
                        break;
                    case ProvisionalAction.MarkStale:
                        var stalePrefix = "[stale] ";
                        if (!resource.Description.StartsWith(stalePrefix, StringComparison.Ordinal))
                        {
                            var staleEntry = resource with { Description = stalePrefix + resource.Description };
                            if (await _skillStore.UpdateResourceMetadataAsync(skillName, staleEntry))
                            {
                                staled++;
                                _logger.LogInformation(
                                    "DreamService: provisional validation — marked '{File}' on '{Skill}' stale",
                                    resource.Filename, skillName);
                            }
                        }
                        break;
                    case ProvisionalAction.Keep:
                    default:
                        break;
                }
            }

            _logger.LogInformation(
                "DreamService: provisional validation pass complete — {Promoted} promoted, {Removed} removed, {Stale} marked stale ({Total} considered)",
                promoted, removed, staled, provisional.Count);
        });
    }

    /// <summary>
    /// Pure decision logic for the validation pass. Public-internal so unit tests
    /// can verify the threshold logic without driving the full pass.
    /// </summary>
    /// <remarks>
    /// Promotion rule: distinct-session successes (or distinct-session checkouts for
    /// non-wisp) reach <paramref name="successThreshold"/> → flip non-provisional.
    /// Removal rule: most-recent <paramref name="failureThreshold"/> wisp records
    /// for this hash all failed → remove + record cluster.
    /// Stale rule: resource older than <paramref name="staleAfter"/> with no usage
    /// activity since creation → mark stale.
    /// Otherwise: keep as-is.
    /// </remarks>
    internal static ProvisionalDecision DecideProvisionalAction(
        SkillResource resource,
        IReadOnlyList<WispExecutionRecord> wispRecords,
        IReadOnlyList<SkillResourceCheckoutEvent> checkouts,
        DateTimeOffset now,
        int successThreshold,
        int failureThreshold,
        TimeSpan staleAfter)
    {
        var orderedRecent = wispRecords.OrderByDescending(r => r.Timestamp).ToList();

        // Removal: the most-recent N wisp executions for this hash are all failures.
        if (failureThreshold > 0
            && orderedRecent.Count >= failureThreshold
            && orderedRecent.Take(failureThreshold).All(r => !r.Succeeded))
        {
            return new ProvisionalDecision(
                ProvisionalAction.Remove,
                SuccessCount: 0,
                ConsecutiveFailureCount: failureThreshold);
        }

        // Promotion: count distinct runs. That is distinct sessions, except a scheduled task, whose
        // every run shares one session id: each day it ran counts once (#848).
        var distinctSuccessSessions = wispRecords
            .Where(r => r.Succeeded)
            .Select(SuccessRunKey)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        // For non-wisp resources, fall back to distinct-session checkouts as a soft signal.
        if (resource.Type != SkillResourceType.Wisp)
        {
            distinctSuccessSessions = checkouts
                .Select(c => c.SessionId)
                .Where(s => !string.IsNullOrEmpty(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
        }

        if (successThreshold > 0 && distinctSuccessSessions >= successThreshold)
        {
            return new ProvisionalDecision(
                ProvisionalAction.Promote,
                SuccessCount: distinctSuccessSessions,
                ConsecutiveFailureCount: 0);
        }

        // Staleness: created long ago with zero activity.
        var createdAt = resource.CreatedAt ?? now;
        var hasAnyActivity = wispRecords.Count > 0 || checkouts.Count > 0;
        if (!hasAnyActivity && (now - createdAt) > staleAfter)
        {
            return new ProvisionalDecision(
                ProvisionalAction.MarkStale,
                SuccessCount: 0,
                ConsecutiveFailureCount: 0);
        }

        return new ProvisionalDecision(ProvisionalAction.Keep, distinctSuccessSessions, 0);
    }

    /// <summary>
    /// What counts as one independent run of a wisp, for promotion (#848): its session, except a
    /// scheduled task's, which every run of the task shares, so that one is split by UTC day. Null
    /// for a record with no session.
    /// </summary>
    internal static string? SuccessRunKey(WispExecutionRecord record)
    {
        if (string.IsNullOrEmpty(record.SessionId))
            return null;
        return WellKnownSessions.ScheduledTaskName(record.SessionId) is null
            ? record.SessionId
            : $"{record.SessionId}@{record.Timestamp.UtcDateTime:yyyy-MM-dd}";
    }

    /// <summary>
    /// Whether a wisp run falls in the success pass's window (#848): the last 7 days, or for a
    /// scheduled task's run the longer <paramref name="scheduledLookback"/>, so a weekly task can
    /// reach the frequency threshold.
    /// </summary>
    internal static bool InWispSuccessWindow(WispExecutionRecord record, DateTimeOffset now, TimeSpan scheduledLookback)
    {
        var lookback = WellKnownSessions.ScheduledTaskName(record.SessionId) is null
            ? WispSuccessLookback
            : (scheduledLookback > WispSuccessLookback ? scheduledLookback : WispSuccessLookback);
        return record.Timestamp >= now - lookback;
    }

    /// <summary>The success pass's window for runs not made by a scheduled task.</summary>
    internal static readonly TimeSpan WispSuccessLookback = TimeSpan.FromDays(7);

    internal enum ProvisionalAction { Keep, Promote, Remove, MarkStale }

    internal sealed record ProvisionalDecision(
        ProvisionalAction Action,
        int SuccessCount,
        int ConsecutiveFailureCount);

    /// <summary>
    /// Inspects non-empty dead-letter queues, asks the LLM to classify failure patterns,
    /// saves patterns as memory entries, and purges queues the LLM deems safe to clear.
    /// Skipped when the DLQ sampler is unavailable or <see cref="DreamOptions.DlqReviewEnabled"/> is false.
    /// </summary>
    private async Task RunDlqReviewPassAsync(CancellationToken ct)
    {
        if (_dlqSampler is null || !_options.DlqReviewEnabled) return;

        await RunPassAsync("DLQ review", async () =>
        {
            var queues = await _dlqSampler.GetDlqQueuesAsync();
            var nonEmpty = queues.Where(q => q.MessageCount > 0).ToList();

            if (nonEmpty.Count == 0)
            {
                _logger.LogDebug("DreamService: DLQ review — all DLQs empty; skipping");
                return;
            }

            _logger.LogInformation(
                "DreamService: DLQ review pass — {Count} non-empty DLQ(s): {Names}",
                nonEmpty.Count,
                string.Join(", ", nonEmpty.Select(q => $"{q.Name}({q.MessageCount})")));

            // Sample messages from each non-empty DLQ
            var samples = new List<(DlqQueueInfo Queue, IReadOnlyList<DlqMessage> Messages)>();
            foreach (var queue in nonEmpty)
            {
                var messages = await _dlqSampler.SampleMessagesAsync(queue.Name, maxCount: 10);
                if (messages.Count > 0)
                    samples.Add((queue, messages));
            }

            if (samples.Count == 0)
            {
                _logger.LogDebug("DreamService: DLQ review — no messages sampled; skipping");
                return;
            }

            // Build user message
            var userMessage = new StringBuilder();
            userMessage.AppendLine($"Dead-letter queue snapshot ({DateTimeOffset.UtcNow:O}):");
            userMessage.AppendLine();

            foreach (var (queue, messages) in samples)
            {
                userMessage.AppendLine($"## Queue: {queue.Name} ({queue.MessageCount} total messages, {messages.Count} sampled)");
                userMessage.AppendLine();

                for (var i = 0; i < messages.Count; i++)
                {
                    var m = messages[i];
                    userMessage.AppendLine($"### Message {i + 1}");
                    if (m.MessageId is not null)
                        userMessage.AppendLine($"  MessageId:   {m.MessageId}");
                    userMessage.AppendLine($"  MessageType: {m.MessageType ?? "unknown"}");
                    userMessage.AppendLine($"  Source:      {m.Source ?? "unknown"}");
                    userMessage.AppendLine($"  Destination: {m.Destination ?? "unknown"}");
                    userMessage.AppendLine($"  RoutingKey:  {m.RoutingKey ?? "unknown"}");
                    userMessage.AppendLine($"  DeathReason: {m.DeathReason ?? "unknown"}");
                    userMessage.AppendLine($"  DeathCount:  {m.DeathCount}");
                    if (m.DeadLetteredAt.HasValue)
                        userMessage.AppendLine($"  DeadLetteredAt: {m.DeadLetteredAt:O}");
                    if (!string.IsNullOrWhiteSpace(m.BodyPreview))
                        userMessage.AppendLine($"  Body: {m.BodyPreview}");
                    userMessage.AppendLine();
                }
            }

            var result = await InvokeDreamPassAsync<DlqReviewResultDto>(
                "DLQ review",
                _dlqDirective ?? BuiltInDlqDirective,
                userMessage.ToString(),
                ct,
                DlqFingerprint(samples));
            if (result is null) return;

            if (result.NoDlqIssues == true)
            {
                _logger.LogInformation("DreamService: DLQ review — no actionable patterns found");
                return;
            }

            var savedPatterns = 0;
            var reinforcedPatterns = 0;
            foreach (var pattern in result.Patterns ?? [])
            {
                if (string.IsNullOrWhiteSpace(pattern.Content)) continue;

                var content = string.IsNullOrWhiteSpace(pattern.Detail)
                    ? pattern.Content.Trim()
                    : $"{pattern.Content.Trim()}\n\nDetail: {pattern.Detail.Trim()}";

                var entry = new MemoryEntry(
                    Id: Guid.NewGuid().ToString("N")[..12],
                    Content: content,
                    Category: "anti-patterns/messaging",
                    Tags: ["dlq", "anti-pattern", "dream"],
                    CreatedAt: DateTimeOffset.UtcNow,
                    UpdatedAt: DateTimeOffset.UtcNow);

                if ((await SaveOrReinforceExactAsync(entry, ct)).Action == MemorySaveAction.Reinforced)
                {
                    reinforcedPatterns++;
                    continue;
                }

                savedPatterns++;
                _logger.LogInformation(
                    "DreamService: DLQ review saved pattern: {Content}", pattern.Content);
            }

            var purged = 0;
            foreach (var queueName in result.Purge ?? [])
            {
                if (string.IsNullOrWhiteSpace(queueName)) continue;

                // Safety check: only purge names that are actually in our sample set
                if (samples.All(s => !string.Equals(s.Queue.Name, queueName, StringComparison.Ordinal)))
                {
                    _logger.LogWarning(
                        "DreamService: DLQ review — LLM recommended purging {Queue} which was not in our sample; skipping",
                        queueName);
                    continue;
                }

                await _dlqSampler.PurgeQueueAsync(queueName);
                purged++;
            }

            _logger.LogInformation(
                "DreamService: DLQ review complete — {Patterns} pattern(s) saved, {Reinforced} reinforced, {Purged} queue(s) purged",
                savedPatterns, reinforcedPatterns, purged);
        });
    }

    /// <summary>
    /// Reflects on accumulated experience and updates the agent's narrative identity entries
    /// under the <c>agent-identity/</c> memory category. These entries complement the immutable
    /// soul.md — the pass cannot override core values or boundaries.
    /// </summary>
    private async Task RunIdentityReflectionPassAsync(CancellationToken ct)
    {
        if (!_options.IdentityReflectionEnabled)
            return;

        _logger.LogInformation("DreamService: identity reflection pass — starting");

        await RunPassAsync("identity reflection", async () =>
        {
            // Fetch current identity entries
            var identityEntries = await _memory.SearchAsync(
                new MemorySearchCriteria(Category: AgentIdentityCategories.Prefix, MaxResults: 50));

            // Fetch recent episodic memories for experiential context
            var recentEpisodes = await _memory.SearchAsync(
                new MemorySearchCriteria(Category: "episodic", MaxResults: 20,
                    CreatedAfter: DateTimeOffset.UtcNow.AddDays(-14)));

            // Fetch recent feedback signals for quality context
            IReadOnlyList<FeedbackEntry> recentFeedback = [];
            if (_feedbackStore is not null)
            {
                recentFeedback = await _feedbackStore.QueryRecentAsync(
                    since: DateTimeOffset.UtcNow.AddDays(-14),
                    maxResults: 50);
            }

            // Fetch recent user preferences for behavioral context
            var recentPrefs = await _memory.SearchAsync(
                new MemorySearchCriteria(Category: "user-preferences", MaxResults: 20));

            // Build user message
            var userMessage = new StringBuilder();
            userMessage.AppendLine("Review the agent's accumulated experience and update its narrative identity.");
            userMessage.AppendLine();

            if (identityEntries.Count > 0)
            {
                userMessage.AppendLine("## Current Identity Entries");
                for (var i = 0; i < identityEntries.Count; i++)
                {
                    var e = identityEntries[i];
                    userMessage.AppendLine($"{i + 1}. [ID:{e.Id}] category={e.Category ?? "uncategorized"} importance={e.ImportanceScore:F2}");
                    userMessage.AppendLine($"   {e.Content}");
                }
                userMessage.AppendLine();
            }
            else
            {
                userMessage.AppendLine("## Current Identity Entries");
                userMessage.AppendLine("(none — this is the first identity reflection)");
                userMessage.AppendLine();
            }

            if (recentEpisodes.Count > 0)
            {
                userMessage.AppendLine("## Recent Experiences (last 14 days)");
                foreach (var e in recentEpisodes)
                    userMessage.AppendLine($"- {e.Content}");
                userMessage.AppendLine();
            }

            if (recentFeedback.Count > 0)
            {
                userMessage.AppendLine("## Recent Feedback Signals (last 14 days)");
                foreach (var fb in recentFeedback)
                {
                    var detail = string.IsNullOrWhiteSpace(fb.Detail) ? string.Empty : $" (\"{fb.Detail}\")";
                    userMessage.AppendLine($"- [{fb.SignalType}] session {fb.SessionId}: {fb.Summary}{detail}");
                }
                userMessage.AppendLine();
            }

            if (recentPrefs.Count > 0)
            {
                userMessage.AppendLine("## Known User Preferences");
                foreach (var p in recentPrefs)
                    userMessage.AppendLine($"- {p.Content}");
                userMessage.AppendLine();
            }

            // Inputs only. The identity entries are this pass's *output* — it rewrites them on
            // essentially every run ("3 deleted, 3 saved" is a typical cycle) — so including them
            // meant the fingerprint was guaranteed to differ from the one the pass had just
            // stamped, and the gate could never fire. Hashing what the pass reads rather than what
            // it writes is the difference between a gate and a no-op. The 14-day episode and
            // feedback windows are the real subject matter; on an idle agent they drain and stop
            // changing, and the pass goes quiet with them.
            var fingerprint = CorpusFingerprint([
                "episodes:" + MemoryCorpusFingerprint(recentEpisodes),
                "prefs:" + MemoryCorpusFingerprint(recentPrefs),
                "feedback:" + CorpusFingerprint(recentFeedback
                    .OrderBy(f => f.SessionId, StringComparer.Ordinal)
                    .ThenBy(f => f.Summary, StringComparer.Ordinal)
                    .Select(f => $"{f.SignalType}|{f.SessionId}|{ContentFingerprint(f.Summary + f.Detail)}"))
            ]);

            var result = await InvokeDreamPassAsync<IdentityReflectionResultDto>(
                "identity reflection",
                _identityDirective ?? BuiltInIdentityDirective,
                userMessage.ToString(),
                ct,
                fingerprint);
            if (result is null) return;

            if (result.NoChange == true)
            {
                _logger.LogInformation("DreamService: identity reflection — no meaningful shifts detected");
                return;
            }

            var (archived, saved) = await ApplyIdentityReflectionResultAsync(_memory, result, _logger, ct);

            _logger.LogInformation(
                "DreamService: identity reflection pass complete — {Archived} archived, {Saved} saved",
                archived, saved);
        });
    }

    /// <summary>
    /// Applies an identity reflection result: archives the entries the model replaced and saves
    /// the ones it rewrote. Internal so the archive-not-delete behaviour can be tested without a
    /// real LLM call.
    /// </summary>
    /// <remarks>
    /// This pass rewrites essentially all of its own entries on essentially every run, so a hard
    /// delete here means the agent's previous self-description is gone the moment the model
    /// produces a new one — with no way to see what changed or to put it back if the new one is
    /// worse. Archiving costs nothing and makes the rewrite reviewable.
    /// </remarks>
    internal static async Task<(int Archived, int Saved)> ApplyIdentityReflectionResultAsync(
        ILongTermMemory memory,
        IdentityReflectionResultDto result,
        ILogger logger,
        CancellationToken ct)
    {
        var archived = 0;
        foreach (var id in result.ToDelete ?? [])
        {
            await memory.ArchiveAsync(id, "replaced by identity reflection", ct);
            archived++;
            logger.LogDebug("DreamService: identity reflection archived entry {Id}", id);
        }

        var saved = 0;
        foreach (var dto in result.ToSave ?? [])
        {
            if (string.IsNullOrWhiteSpace(dto.Content))
                continue;

            // Ensure category is under agent-identity/
            var category = string.IsNullOrWhiteSpace(dto.Category)
                ? AgentIdentityCategories.SelfModel
                : dto.Category.Trim();

            if (!category.StartsWith(AgentIdentityCategories.Prefix, StringComparison.OrdinalIgnoreCase))
                category = $"{AgentIdentityCategories.Prefix}/{category}";

            var tags = new List<string>(dto.Tags ?? []);
            if (!tags.Contains("identity", StringComparer.OrdinalIgnoreCase))
                tags.Insert(0, "identity");

            var entry = new MemoryEntry(
                Id: Guid.NewGuid().ToString("N")[..12],
                Content: dto.Content.Trim(),
                Category: category,
                Tags: tags,
                CreatedAt: DateTimeOffset.UtcNow,
                UpdatedAt: DateTimeOffset.UtcNow,
                ImportanceScore: Math.Clamp(dto.Importance ?? 0.7f, 0f, 1f));

            await memory.SaveAsync(entry, ct);
            saved++;
            logger.LogDebug("DreamService: identity reflection saved {Id} ({Category}): {Content}",
                entry.Id, entry.Category, entry.Content);
        }

        return (archived, saved);
    }

    /// <summary>
    /// Phase 3 self-repair contradiction sweep — LLM-mediated backstop for cases the
    /// hot-path keyword detector missed. Narrowly scoped to <c>claim/capability/*</c>
    /// and <c>feedback/*</c>; entries elsewhere are not loaded. Includes already-superseded
    /// entries in the corpus so the LLM can reason about chains, but only marks live
    /// entries as superseded.
    /// </summary>
    private async Task RunContradictionSweepPassAsync(CancellationToken ct)
    {
        if (!_options.ContradictionSweepEnabled) return;

        await RunPassAsync("contradiction sweep", async () =>
        {
            var claims = await _memory.SearchAsync(
                new MemorySearchCriteria(
                    Category: CapabilityClaimCategories.Prefix,
                    MaxResults: 500),
                ct);
            var feedback = await _memory.SearchAsync(
                new MemorySearchCriteria(
                    Category: FeedbackMemoryCategories.Prefix,
                    MaxResults: 500),
                ct);

            var corpus = claims.Concat(feedback)
                .GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();

            if (corpus.Count < 2)
            {
                _logger.LogInformation(
                    "DreamService: contradiction sweep — only {Count} claim/feedback entry/entries; skipping",
                    corpus.Count);
                return;
            }

            var directive = _contradictionSweepDirective ?? BuiltInContradictionSweepDirective;

            var userMessage = new StringBuilder();
            userMessage.AppendLine($"Review {corpus.Count} claim/feedback memory entries for contradictions:");
            userMessage.AppendLine();

            for (var i = 0; i < corpus.Count; i++)
            {
                var e = corpus[i];
                var tags = e.Tags.Count > 0 ? string.Join(", ", e.Tags) : "(none)";
                var marker = FeedbackMemoryCategories.IsUserCorrection(e) ? " (user-correction)" : string.Empty;
                userMessage.AppendLine(
                    $"{i + 1}. [ID:{e.Id}] category={e.Category ?? "uncategorized"}{marker} " +
                    $"created={e.CreatedAt:yyyy-MM-dd} tags=[{tags}]");
                userMessage.AppendLine($"   {e.Content}");
            }

            var result = await InvokeDreamPassAsync<ContradictionSweepResultDto>(
                "contradiction sweep",
                directive,
                userMessage.ToString(),
                ct,
                MemoryCorpusFingerprint(corpus));
            if (result is null) return;

            var supersededCount = await ApplyContradictionSweepResultAsync(
                _memory, corpus, result.Pairs, _logger, ct);

            _logger.LogInformation(
                "DreamService: contradiction sweep complete — {Count} entry/entries marked superseded out of {Corpus} reviewed",
                supersededCount, corpus.Count);
        });
    }

    /// <summary>
    /// Applies LLM-proposed contradiction pairs to the long-term memory store, enforcing
    /// the user-correction protection invariant: a user correction may never be superseded
    /// by a non-correction. Internal to enable direct unit testing without a real LLM call.
    /// </summary>
    internal static async Task<int> ApplyContradictionSweepResultAsync(
        ILongTermMemory memory,
        IReadOnlyList<MemoryEntry> corpus,
        IReadOnlyList<ContradictionPairDto>? pairs,
        ILogger logger,
        CancellationToken ct)
    {
        var byId = corpus.ToDictionary(e => e.Id, StringComparer.OrdinalIgnoreCase);
        var supersededCount = 0;

        foreach (var pair in pairs ?? [])
        {
            if (string.IsNullOrWhiteSpace(pair.WinnerId) || string.IsNullOrWhiteSpace(pair.LoserId))
                continue;
            if (string.Equals(pair.WinnerId, pair.LoserId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!byId.TryGetValue(pair.WinnerId, out var winner)) continue;
            if (!byId.TryGetValue(pair.LoserId, out var loser)) continue;
            if (loser.SupersededBy is not null) continue;

            if (FeedbackMemoryCategories.IsUserCorrection(loser)
                && !FeedbackMemoryCategories.IsUserCorrection(winner))
            {
                logger.LogInformation(
                    "DreamService: contradiction sweep ignored — sweep tried to supersede user-correction {LoserId} with non-correction {WinnerId}",
                    pair.LoserId, pair.WinnerId);
                continue;
            }

            await memory.SaveAsync(
                loser with { SupersededBy = winner.Id, UpdatedAt = DateTimeOffset.UtcNow },
                ct);
            supersededCount++;
            logger.LogInformation(
                "DreamService: contradiction sweep marked {LoserId} superseded by {WinnerId} (reason: {Reason})",
                pair.LoserId, pair.WinnerId, pair.Reason ?? "(none)");
        }

        return supersededCount;
    }

    internal sealed record ContradictionSweepResultDto(IReadOnlyList<ContradictionPairDto>? Pairs);
    internal sealed record ContradictionPairDto(string? WinnerId, string? LoserId, string? Reason);

    private const string BuiltInContradictionSweepDirective = """
        You are a memory contradiction reviewer. Inspect the listed claim/feedback memory entries
        and identify pairs that contradict each other on the same subject (same tool, same rule).

        Rules for choosing the winner of a contradicting pair:
        - If exactly one entry is marked (user-correction), it ALWAYS wins.
        - Otherwise the more recent entry (later created date) wins.
        - If you cannot decide unambiguously, omit the pair.

        Return ONLY valid JSON in this shape and nothing else:
        { "pairs": [ { "winnerId": "...", "loserId": "...", "reason": "..." } ] }

        If you find no contradictions, return: { "pairs": [] }
        """;

    /// <summary>
    /// Wraps a single dream-pass body so unhandled exceptions become a per-pass
    /// error log without aborting the whole cycle. <see cref="OperationCanceledException"/>
    /// is rethrown so DreamAsync's outer handler can log a single
    /// "preempted by user request" line — see issue #333.
    /// </summary>
    /// <summary>
    /// Prunes every registered append-only JSONL log so they don't grow forever.
    /// Each log knows its own on-disk shape and applies the policy via the shared
    /// <see cref="JsonlLogRetention"/> helper; a failure in one log is logged and
    /// does not abort the sweep. Gated by <see cref="DreamOptions.LogRetentionEnabled"/>.
    /// </summary>
    private async Task RunLogRetentionPassAsync(CancellationToken ct)
    {
        if (!_options.LogRetentionEnabled || _prunableLogs.Count == 0)
            return;

        await RunPassAsync("log retention", async () =>
        {
            var policy = new LogRetentionPolicy(
                MaxFileAge: _options.LogRetentionMaxFileAge,
                MaxFilesPerDirectory: _options.LogRetentionMaxFilesPerDirectory,
                MaxLinesPerFile: _options.LogRetentionMaxLinesPerFile);

            var total = 0;
            foreach (var log in _prunableLogs)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    total += await log.PruneAsync(policy, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "DreamService: log retention failed for {Log}", log.GetType().Name);
                }
            }

            if (total > 0)
                _logger.LogInformation("DreamService: log retention removed {Total} stale log file(s)/line(s)", total);
        });
    }

    /// <summary>
    /// #846: caps a recurring task at Balanced when its run history shows High runs costing far
    /// more than the Balanced runs that did the same job (<see cref="ScheduledTaskTierAdvisor"/>).
    /// Deterministic — no LLM call.
    /// </summary>
    internal async Task RunScheduledTaskTierPassAsync(CancellationToken ct)
    {
        if (!_scheduledTaskCostOptions.AutoTierCeiling || _scheduledTaskStore is null || _scheduledTaskRunCosts is null)
            return;

        await RunPassAsync("scheduled-task tier", async () =>
        {
            foreach (var task in await _scheduledTaskStore.ListAsync())
            {
                ct.ThrowIfCancellationRequested();
                var runs = await _scheduledTaskRunCosts.GetRunsAsync(task.Name, ct);
                if (ScheduledTaskTierAdvisor.Advise(task, runs, _scheduledTaskCostOptions, _clock.Now) is not { } advice)
                    continue;

                if (await _scheduledTaskStore.UpdateMaxTierAsync(task.Name, advice.MaxTier, advice.Reason))
                    _logger.LogInformation(
                        "DreamService: capped scheduled task '{Task}' at {MaxTier} — {Reason}",
                        task.Name, advice.MaxTier, advice.Reason);
            }
        });
    }

    private async Task RunPassAsync(string passName, Func<Task> body)
    {
        try
        {
            await body();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "DreamService: {Pass} pass failed", passName);
        }
    }

    /// <summary>
    /// Runs a single dream pass: builds a System+User chat message pair, calls the
    /// Balanced-tier LLM in JSON-response mode with the supplied cancellation token,
    /// extracts the outermost JSON object from the response, and deserializes it.
    /// Returns <c>null</c> if the LLM produced no parseable JSON or the JSON failed
    /// to deserialize into <typeparamref name="TResult"/>; in both cases the helper
    /// has already logged a warning. The cancellation token MUST be the slot token
    /// (<see cref="IScheduledTaskSlot.Token"/>) so that user preemption interrupts
    /// the in-flight LLM call promptly — see issue #333.
    /// </summary>
    /// <param name="inputFingerprint">
    /// When supplied, enables the change gate for this pass: the LLM call is skipped entirely
    /// (returning <c>null</c>, which every caller already treats as "do nothing this cycle")
    /// while the fingerprint matches what the pass last ran on and the
    /// <see cref="DreamOptions.DreamPassMaxSkipInterval"/> floor has not elapsed. The
    /// fingerprint is recorded only after the model returns something usable, so a failed or
    /// unparseable call is retried next cycle rather than being mistaken for a completed one.
    /// Pass <c>null</c> for delta-driven passes, which already gate on having new input.
    /// </param>
    private async Task<TResult?> InvokeDreamPassAsync<TResult>(
        string passName,
        string systemDirective,
        string userMessage,
        CancellationToken ct,
        string? inputFingerprint = null)
        where TResult : class
    {
        var gated = inputFingerprint is not null
            && _passLedger is not null
            && _options.DreamPassChangeGateEnabled;

        if (gated && _passLedger!.ShouldSkip(
                passName, inputFingerprint!, _clock.Now, _options.DreamPassMaxSkipInterval))
        {
            _logger.LogInformation(
                "DreamService: {Pass} skipped — inputs unchanged since {LastRun:u}; no LLM call",
                passName, _passLedger.Get(passName)!.LastRunAt);
            return null;
        }

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, systemDirective),
            new(ChatRole.User, userMessage)
        };

        var response = await _llmClient.GetResponseAsync(
            messages,
            _options.ModelTier,
            new ChatOptions { ResponseFormat = ChatResponseFormat.Json },
            ct);

        var raw = response.Text?.Trim() ?? string.Empty;
        var json = ExtractJsonObject(raw);
        if (string.IsNullOrEmpty(json))
        {
            _logger.LogWarning("DreamService: {Pass} LLM returned no parseable JSON; skipping", passName);
            return null;
        }

        _logger.LogDebug("DreamService: {Pass} JSON ({Length} chars): {Json}", passName, json.Length, json);
        var result = TryDeserializeJson<TResult>(json, passName);

        if (gated && result is not null)
            _passLedger!.Record(passName, inputFingerprint!, _clock.Now);

        return result;
    }

    // ── Change-gate fingerprints ──────────────────────────────────────────────
    //
    // Each corpus-wide pass hashes the corpus it is about to describe rather than the rendered
    // prompt. The prompt carries wall-clock text ("Current date/time: …") and rolling-window
    // statistics (usage counts over the last 30 days, co-occurrence tallies) that move on their
    // own while the agent sits idle, so hashing it would defeat the gate it is meant to drive.

    /// <summary>
    /// Stable hash over an ordered sequence of per-item field strings. Callers are responsible
    /// for ordering deterministically — store enumeration order is not guaranteed stable across
    /// cycles, and an order-dependent hash would report phantom changes.
    /// </summary>
    internal static string CorpusFingerprint(IEnumerable<string> parts)
    {
        var sb = new StringBuilder();
        foreach (var part in parts)
            sb.Append(part).Append('\u001f');  // unit separator: cannot occur in the field text

        var bytes = System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(bytes.AsSpan(0, 16));
    }

    /// <summary>
    /// High-water mark over an append-only event log: the newest event's timestamp. Used as the
    /// change-gate fingerprint for passes that mine a rolling window of a telemetry log.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Hashing the window's contents does not work for these passes. The window is relative to
    /// now, so its membership changes on its own as old events age out of the far end, and the
    /// pass re-runs on an agent that has generated no new events at all. Sequence skill detection
    /// showed what that costs: mining the same unchanging 14-day tool-call window on every cycle,
    /// it manufactured a fresh pair of near-duplicate skills each time, which skill consolidation
    /// then merged away — a churn loop running twice a day on an idle agent, and one that also
    /// kept skill consolidation's own fingerprint moving so that pass could never settle either.
    /// </para>
    /// <para>
    /// The newest timestamp is immune to that: it only advances when the agent actually does
    /// something. Retention pruning the newest entries would move it backwards, which costs one
    /// extra run and then settles.
    /// </para>
    /// </remarks>
    internal static string EventWatermarkFingerprint(IEnumerable<DateTimeOffset> timestamps)
    {
        DateTimeOffset? newest = null;
        foreach (var t in timestamps)
            if (newest is null || t > newest) newest = t;

        return newest is null
            ? "watermark:none"
            : "watermark:" + newest.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Fingerprint of the skill catalog as consolidation sees it: names, prose, cross-references
    /// and attached resources. Usage counts and co-occurrence tallies are excluded — they are
    /// 30-day rolling annotations that decay without anyone touching a skill, and re-running a
    /// whole-catalog merge because a count went 5→4 is exactly the waste the gate exists to stop.
    /// </summary>
    internal static string SkillCorpusFingerprint(
        IReadOnlyList<Skill> skills,
        IReadOnlyCollection<string> singletonPrefixes,
        IReadOnlyCollection<string>? protectedNames = null) =>
        CorpusFingerprint(
            skills
                .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .Select(s => string.Join('|',
                    s.Name,
                    ContentFingerprint(s.Summary),
                    ContentFingerprint(s.Content),
                    string.Join(',', (s.SeeAlso ?? [])
                        .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)),
                    string.Join(',', (s.Manifest ?? [])
                        .OrderBy(r => r.Filename, StringComparer.OrdinalIgnoreCase)
                        .Select(r => $"{r.Filename}:{r.Type}:{(r.Provisional ? "prov" : "conf")}"))))
                .Concat(singletonPrefixes
                    .OrderBy(p => p, StringComparer.Ordinal)
                    .Select(p => "singleton:" + p))
                // The protected set shapes what the pass may touch, so a change to the
                // registered tool guides reopens the gate.
                .Concat((protectedNames ?? [])
                    .Select(n => n.ToLowerInvariant())
                    .OrderBy(n => n, StringComparer.Ordinal)
                    .Select(n => "protected:" + n)));

    /// <summary>
    /// Fingerprint of the knowledge graph. <c>LastReferencedAt</c> is included at day granularity
    /// — matching the precision the prompt renders it at — because a reference is real activity
    /// and the directive prunes on staleness.
    /// </summary>
    internal static string GraphFingerprint(
        IReadOnlyList<KnowledgeEntity> entities,
        IReadOnlyList<KnowledgeTriple> triples) =>
        CorpusFingerprint(
            entities
                .OrderBy(e => e.Id, StringComparer.Ordinal)
                .Select(e => string.Join('|',
                    "entity", e.Id, e.EntityType.ToString(), e.Name,
                    string.Join(',', e.Aliases.OrderBy(a => a, StringComparer.OrdinalIgnoreCase)),
                    string.Join(',', (e.Metadata ?? new Dictionary<string, string>())
                        .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                        .Select(kv => $"{kv.Key}={kv.Value}")),
                    e.LastReferencedAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "never"))
                .Concat(triples
                    .OrderBy(t => t.Id, StringComparer.Ordinal)
                    .Select(t => string.Join('|',
                        "triple", t.Id, t.Subject, t.Predicate, t.Object,
                        t.Confidence.ToString("F2", CultureInfo.InvariantCulture)))));

    /// <summary>
    /// Fingerprint of a set of memory entries by identity and content. Importance and
    /// reinforcement counts are excluded: the decay pass rewrites importance every cycle by
    /// design, so including it would mean nothing was ever unchanged.
    /// </summary>
    internal static string MemoryCorpusFingerprint(IEnumerable<MemoryEntry> entries) =>
        CorpusFingerprint(
            entries
                .OrderBy(e => e.Id, StringComparer.Ordinal)
                .Select(e => string.Join('|',
                    e.Id,
                    e.Category ?? string.Empty,
                    ContentFingerprint(e.Content),
                    string.Join(',', e.Tags.OrderBy(t => t, StringComparer.OrdinalIgnoreCase)))));

    /// <summary>
    /// Fingerprint of the routing decisions under review plus the config the pass would tune.
    /// A config edited by hand between cycles re-opens the pass even on an unchanged log.
    /// </summary>
    internal static string TierRoutingFingerprint(
        IReadOnlyList<TierRoutingEntry> entries,
        string? configJson) =>
        CorpusFingerprint(
            entries
                .Select(e => string.Join('|',
                    e.Timestamp.ToString("O", CultureInfo.InvariantCulture),
                    e.Tier.ToString(),
                    e.Context,
                    e.ComplexityScore.ToString("F4", CultureInfo.InvariantCulture),
                    e.PostInjectionTokenEstimate?.ToString(CultureInfo.InvariantCulture) ?? string.Empty))
                .Append("config:" + ContentFingerprint(configJson)));

    /// <summary>
    /// Fingerprint of the sampled dead-letter messages. Queue depth is included so a growing
    /// backlog re-opens the pass even when the sampled head of the queue is unchanged; a queue
    /// that is merely stuck at the same depth with the same messages is not re-analyzed.
    /// </summary>
    internal static string DlqFingerprint(
        IEnumerable<(DlqQueueInfo Queue, IReadOnlyList<DlqMessage> Messages)> samples) =>
        CorpusFingerprint(
            samples
                .OrderBy(s => s.Queue.Name, StringComparer.Ordinal)
                .SelectMany(s => new[] { $"queue|{s.Queue.Name}|{s.Queue.MessageCount}" }
                    .Concat(s.Messages
                        .OrderBy(m => m.MessageId ?? string.Empty, StringComparer.Ordinal)
                        .Select(m => string.Join('|',
                            s.Queue.Name,
                            m.MessageId ?? string.Empty,
                            m.MessageType ?? string.Empty,
                            m.DeathReason ?? string.Empty,
                            m.DeathCount.ToString(CultureInfo.InvariantCulture),
                            ContentFingerprint(m.BodyPreview))))));

    /// <summary>
    /// Extracts the outermost JSON object from <paramref name="text"/>, tolerating
    /// DeepSeek-style thinking blocks and prose preamble.
    /// </summary>
    /// <summary>
    /// Deserializes <paramref name="json"/> into <typeparamref name="T"/>, returning
    /// <c>null</c> and logging a warning if the LLM returned malformed JSON rather
    /// than letting the exception bubble up and abort the entire dream cycle.
    /// </summary>
    private T? TryDeserializeJson<T>(string json, string context)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (System.Text.Json.JsonException ex)
        {
            var preview = json.Length > 300 ? json[..300] + "…" : json;
            _logger.LogWarning(
                "DreamService: {Context} — LLM returned malformed JSON (skipping). " +
                "Detail: {Message} | Preview: {Preview}",
                context, ex.Message, preview);
            return default;
        }
    }

    /// <summary>
    /// Collects every prefix declared by an <see cref="IToolSkillProvider"/> with
    /// <see cref="ConsolidationPolicy.NamespacedSingleton"/>. Prefix strings are returned
    /// verbatim (e.g. <c>"mcp/"</c> including the trailing slash).
    /// </summary>
    internal static IReadOnlyList<string> GetSingletonPrefixes(
        IEnumerable<IToolSkillProvider>? providers)
    {
        if (providers is null) return Array.Empty<string>();

        var prefixes = new List<string>();
        foreach (var p in providers)
        {
            var policy = p.ConsolidationPolicy;
            if (policy is { Policy: ConsolidationPolicy.NamespacedSingleton } && !string.IsNullOrWhiteSpace(policy.Value.Prefix))
                prefixes.Add(policy.Value.Prefix);
        }
        return prefixes;
    }

    /// <summary>
    /// Builds the user-message text submitted to the LLM during the skill consolidation pass.
    /// Extracted from <see cref="ConsolidateSkillsAsync"/> for unit-testing without invoking the LLM.
    /// </summary>
    /// <remarks>
    /// Singleton-prefixed skill names (those whose name starts with a prefix declared as
    /// <see cref="ConsolidationPolicy.NamespacedSingleton"/>) are excluded from the prefix-cluster
    /// section and a constraints paragraph is appended naming each such prefix so the LLM does not
    /// propose merging across them.
    /// </remarks>
    internal static string BuildSkillConsolidationUserMessage(
        IReadOnlyList<Skill> all,
        IReadOnlyDictionary<string, int> usageCount,
        IReadOnlyDictionary<string, List<string>> coUsed,
        IReadOnlyDictionary<string, int> coOccurrences,
        IReadOnlyCollection<string> singletonPrefixes,
        DateTimeOffset now)
    {
        var userMessage = new StringBuilder();
        userMessage.AppendLine($"The agent currently has {all.Count} skills. Consolidate them:");
        userMessage.AppendLine();

        var sparseThreshold = now.AddDays(-7);
        for (var i = 0; i < all.Count; i++)
        {
            var s = all[i];
            var count = usageCount.TryGetValue(s.Name, out var c) ? c : 0;
            var usageAnnotation = $" [usage: {count}x in last 30d]";
            var coUsedAnnotation = coUsed.TryGetValue(s.Name, out var coSkills) && coSkills.Count > 0
                ? $" [co-used with: {string.Join(", ", coSkills.Take(3))}]"
                : string.Empty;
            var isSparse = s.Content.Length < 200 && s.CreatedAt < sparseThreshold;
            var sparseAnnotation = isSparse ? " [sparse-content: may need examples or steps]" : string.Empty;
            var attachedAnnotation = FormatAttachedAnnotation(s.Manifest);
            var requiresAnnotation = s.Requires is { Count: > 0 }
                ? $" [requires: {string.Join(", ", s.Requires)}]"
                : string.Empty;
            userMessage.AppendLine($"{i + 1}. [NAME:{s.Name}]{usageAnnotation}{coUsedAnnotation}{sparseAnnotation}{attachedAnnotation}{requiresAnnotation} summary: {s.Summary}");
            // Cap content at 800 chars so the LLM doesn't reproduce long markdown verbatim
            // (long content with inline double-quotes breaks JSON encoding in the response).
            const int ContentCap = 800;
            var displayContent = s.Content.Length > ContentCap
                ? s.Content[..ContentCap] + "\n[... truncated for consolidation pass ...]"
                : s.Content;
            userMessage.AppendLine(displayContent);
            userMessage.AppendLine();
        }

        // Append co-occurrence section for the top pairs
        var topPairs = coOccurrences.OrderByDescending(p => p.Value).Take(10).ToList();
        if (topPairs.Count > 0)
        {
            userMessage.AppendLine();
            userMessage.AppendLine("Frequently co-used skill pairs (across sessions in last 30 days):");
            foreach (var (pair, cnt) in topPairs)
            {
                var parts = pair.Split('|');
                userMessage.AppendLine($"- {parts[0]} + {parts[1]}: {cnt} session(s)");
            }
        }

        // Append prefix cluster section for abstract parent guide detection,
        // omitting any cluster whose key matches a namespaced-singleton prefix.
        var prefixClusters = all
            .Where(s => s.Name.Contains('/'))
            .GroupBy(s => s.Name[..s.Name.IndexOf('/')])
            .Where(g => g.Count() >= 2)
            .Where(g => !IsSingletonClusterKey(g.Key, singletonPrefixes))
            .OrderByDescending(g => g.Count())
            .ToList();

        if (prefixClusters.Count > 0)
        {
            userMessage.AppendLine();
            userMessage.AppendLine("Skill name-prefix clusters (consider whether each cluster warrants an abstract parent guide skill):");
            foreach (var cluster in prefixClusters)
            {
                var names = cluster.OrderBy(s => s.Name).Select(s => s.Name).ToList();
                userMessage.AppendLine($"- '{cluster.Key}/*': {string.Join(", ", names)}");
            }
        }

        if (singletonPrefixes.Count > 0)
        {
            userMessage.AppendLine();
            userMessage.AppendLine("Constraints — namespaced-singleton prefixes:");
            userMessage.AppendLine(
                $"The following skill name prefix(es) are namespaced bindings to live external entities: " +
                $"{string.Join(", ", singletonPrefixes.Select(p => $"'{p}*'"))}. " +
                "Each immediate suffix is a 1:1 binding (e.g. 'mcp/{server-name}' refers to a specific MCP server). " +
                "Do NOT merge skills across distinct suffixes — 'mcp/calendar-mcp' and 'mcp/ms365' must remain separate, " +
                "and a sub-skill of one ('mcp/ms365/calendar-tools') must never be merged with a sub-skill or canonical entry of another. " +
                "Do NOT replace these prefixes with an abstract parent guide. " +
                "Within a single suffix's namespace (e.g. 'mcp/calendar-mcp/*'), normal semantic-overlap merging applies — " +
                "duplicate sub-skills covering the same tool may be merged, " +
                "but sub-skills covering distinct functional areas of a large server should be left alone.");
        }

        return userMessage.ToString();
    }

    private static bool IsSingletonClusterKey(string clusterKey, IReadOnlyCollection<string> singletonPrefixes)
    {
        foreach (var prefix in singletonPrefixes)
        {
            // Cluster keys do not include the trailing slash; prefixes do (e.g. "mcp/").
            if (prefix.Length > 0 && prefix[^1] == '/' &&
                string.Equals(clusterKey, prefix[..^1], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Captures resource manifest entries + bodies from the given source skills so they
    /// can be re-attached to a saved/merged skill after the sources are deleted. Filters
    /// by <paramref name="allowlist"/> (case-insensitive filename match) when provided;
    /// when null/empty, all attachments from all sources are captured. Dedupes by
    /// filename across sources (first occurrence wins) to avoid name collisions when
    /// two sources happen to share a filename.
    /// </summary>
    /// <remarks>
    /// This is the missing piece that lets skill-dream and skill-optimize rewrite skills
    /// without orphaning their attached wisps/scripts. The FileSkillStore manifest-preserve
    /// path only fires when a same-named skill already exists on disk; merges into a new
    /// name or post-delete saves bypass it entirely.
    /// </remarks>
    private async Task<IReadOnlyList<SkillResourceInput>> CaptureResourceInputsAsync(
        IReadOnlyList<string> sourceNames,
        IReadOnlyList<string>? allowlist,
        CancellationToken ct)
    {
        if (_skillStore is null)
            return [];

        var allowSet = allowlist is { Count: > 0 }
            ? new HashSet<string>(allowlist, StringComparer.OrdinalIgnoreCase)
            : null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inputs = new List<SkillResourceInput>();

        foreach (var name in sourceNames)
        {
            if (string.IsNullOrWhiteSpace(name))
                continue;

            var src = await _skillStore.GetAsync(name);
            if (src?.Manifest is not { Count: > 0 } manifest)
                continue;

            foreach (var entry in manifest)
            {
                if (allowSet is not null && !allowSet.Contains(entry.Filename))
                    continue;
                if (!seen.Add(entry.Filename))
                    continue;

                var body = await _skillStore.GetResourceAsync(name, entry.Filename);
                if (body is null)
                {
                    _logger.LogWarning(
                        "DreamService: resource body missing for {Skill}/{Filename} during capture; entry will be dropped",
                        name, entry.Filename);
                    continue;
                }

                inputs.Add(new SkillResourceInput(
                    entry.Filename, entry.Type, entry.Description, body,
                    Provisional: entry.Provisional,
                    VerifyHint: entry.VerifyHint,
                    ToolFingerprints: entry.ToolFingerprints));
            }
        }

        return inputs;
    }

    /// <summary>
    /// Renders an "[attached: filename.ext (Type) — description; ...]" tag for the input
    /// to skill-dream / skill-optimize so the LLM can see what assets each skill carries
    /// and reference them by filename when rewriting content. Empty string when none.
    /// </summary>
    internal static string FormatAttachedAnnotation(IReadOnlyList<SkillResource>? manifest)
    {
        if (manifest is null || manifest.Count == 0)
            return string.Empty;

        var entries = manifest.Select(r =>
        {
            var provisional = r.Provisional ? "*" : string.Empty;
            return $"{r.Filename} ({r.Type}{provisional}) — {r.Description}";
        });
        return $" [attached: {string.Join("; ", entries)}]";
    }

    /// <summary>
    /// Outermost JSON object in a model reply, tolerating a reasoning preamble and surrounding
    /// prose. Internal rather than private because the memory audit's judge parses replies of
    /// exactly this shape, and two copies of this leniency would drift.
    /// </summary>
    internal static string ExtractJsonObject(string text)
    {
        // Strip <think>...</think> blocks first (DeepSeek reasoning preamble)
        var thinkStart = text.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        var thinkEnd = text.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        if (thinkStart >= 0 && thinkEnd > thinkStart)
            text = text[(thinkEnd + "</think>".Length)..].TrimStart();

        var objStart = text.IndexOf('{');
        var objEnd = text.LastIndexOf('}');
        if (objStart >= 0 && objEnd > objStart)
            return text[objStart..(objEnd + 1)];

        return string.Empty;
    }

    private static string ResolvePath(string path, string basePath)
    {
        if (Path.IsPathRooted(path))
            return path;

        var baseDir = Path.IsPathRooted(basePath)
            ? basePath
            : Path.Combine(AppContext.BaseDirectory, basePath);

        return Path.Combine(baseDir, path);
    }

    private const string BuiltInDirective = """
        You are a memory consolidation assistant. Review all memory entries for duplicates
        or near-duplicates. Merge them into improved entries and return structured JSON:
        { "toDelete": [...IDs to remove...], "toSave": [...new/merged entries...] }
        Each entry in toSave: { "content", "category", "tags", "sourceIds" }
        If nothing needs consolidation, return: { "toDelete": [], "toSave": [] }

        Additionally, review any Correction feedback signals for anti-patterns — approaches the agent
        took that produced wrong or unhelpful results. Write these as new memory entries with:
        - category: "anti-patterns/{domain}" (e.g. "anti-patterns/file-operations", "anti-patterns/email")
        - content: "Don't [do X] for [reason Y] — instead [do Z]"
        - tags: ["anti-pattern"]
        Anti-pattern entries must be specific and actionable. Only write one if a clear failure pattern
        is evident from the Correction feedback. Do not speculate.
        """;

    private const string BuiltInSkillDirective = """
        You are a skill consolidation assistant. Review all skill documents for semantic overlap or near-duplication.
        Merge overlapping skills into improved combined ones.

        For skills sharing a name prefix (e.g. mcp/email, mcp/calendar, mcp/weather) shown in the
        prefix-cluster section: consider creating an abstract parent guide skill (e.g. mcp/guide) as
        a "when to use which" dispatch reference. The parent skill should be conceptual — a decision
        tree or selection guide — not a step-by-step procedure. Leaf skills remain procedural.
        Only create a parent guide if the cluster has 2 or more members and no adequate guide exists.

        For any skill, populate seeAlso with names of related skills the agent should consider alongside it:
        - Sibling skills in the same prefix cluster
        - Skills frequently co-used in the same session (shown in co-occurrence section)
        - Logical complements or prerequisites

        Return structured JSON:
        { "toDelete": [...names to remove...], "toSave": [...new/merged skills...] }
        Each skill in toSave: { "name", "summary", "content", "sourceNames", "seeAlso", "requires" }
        - seeAlso: optional list of related skill names (omit or use [] if none)
        - requires: optional list of skills whose full bodies load with this one (shown as
          "requires" on a skill). The sources' requires lists are kept automatically; add a name only
          when the merged skill needs rules from another skill, and never list a skill you merge.
        Keep domain rules (how to handle email, calendar, files) in their domain skill; do not copy
        them into a tool guide that requires it.
        The summary must be one sentence of 15 words or fewer.
        Every name in any sourceNames list must also appear in toDelete.
        If nothing needs consolidation, return: { "toDelete": [], "toSave": [] }

        IMPORTANT — JSON safety rules:
        - Keep each skill's content concise (300–800 characters). Write clear prose; avoid markdown tables.
        - Do NOT embed literal double-quote characters inside content strings. Use single quotes or
          backtick notation instead (e.g. use 'value' instead of "value" in examples).
        - Do not reproduce truncated source content verbatim — write fresh, improved content.
        """;

    private const string BuiltInSkillOptimizeDirective = """
        You are a skill improvement assistant. Review each skill and its associated failure context.
        Identify what step or gap likely caused the failure and produce an improved skill that addresses it.
        Return structured JSON: { "toDelete": [...names to remove...], "toSave": [...improved skills...] }
        Each skill in toSave: { "name", "summary", "content", "sourceNames" }
        List the original skill name in sourceNames to trigger replacement.
        The summary must be one sentence of 15 words or fewer.
        Only improve skills where the failure is clearly addressable by better instructions.
        If no improvements are warranted, return: { "toDelete": [], "toSave": [] }
        """;

    private const string BuiltInSkillGapDirective = """
        You are a skill gap detection assistant. Review the conversation log for recurring request
        patterns that would benefit from a reusable skill.

        Only suggest a new skill when the same type of request appears 2 or more times across
        different sessions, or with clear recurring intent in a single session.

        Existing skills are listed below — do not suggest skills already adequately covered by them.

        Use feedback signals (if provided) as additional evidence:
        - "Negative feedback on sessions with NO skill match" — these are the strongest gap signals.
          The agent handled these requests poorly and had no skill to guide it. Prioritize creating
          skills for request patterns that appear here, even from a single session if the feedback is
          a direct UserThumbsDown or Correction.
        - "Positive feedback on sessions with NO skill match" — these are codification candidates.
          The agent handled these well ad-hoc; if the pattern is likely to recur, codify the approach
          into a reusable skill so the agent handles it consistently in the future.
        - Recurring topic terms combined with negative feedback on the same topic strengthen the signal.

        Return ONLY a JSON object:
        { "toSave": [ { "name": "...", "summary": "...", "content": "..." } ] }

        Rules:
        - name: short, lowercase, hyphen-separated (e.g. "summarize-emails", "daily-standup")
        - summary: one sentence, 15 words or fewer
        - content: step-by-step instructions the agent should follow when executing this skill
        - Only suggest skills with clear, repeatable value across sessions
        - Feedback-backed gaps may warrant a skill even from fewer occurrences than the normal 2-session threshold

        If no recurring patterns warrant a new skill, return: { "toSave": [] }
        """;

    private const string BuiltInPrefDirective = """
        You are a user preference inference assistant. Review the conversation log for durable, recurring preference patterns.
        Look for: formatting preferences, comment style, tool corrections, topic clusters, and communication style signals.

        Apply these sentiment-based thresholds before writing a preference:
        - Very irritated (repeated strong correction, visible frustration): 1 occurrence is enough
        - Mildly frustrated (mild correction, gentle pushback): 2 occurrences needed
        - Minor/casual suggestion: 3 or more occurrences needed

        For preferences touching security keys, passwords, financial decisions, or sending sensitive information:
        add "requires_user_permission": "true" to metadata and note in content that user confirmation is required before acting.

        Return ONLY a JSON object in this exact format:
        { "toSave": [ { "content": "...", "category": "user-preferences/inferred", "tags": ["inferred"], "metadata": { "source": "inferred" } } ] }

        If no durable patterns are evident, return: { "toSave": [] }
        Each entry needs: content (what was learned), category (defaults to "user-preferences/inferred"),
        tags (must include "inferred"), metadata (must include "source": "inferred").
        """;

    private const string BuiltInTierRoutingDirective = """
        You are a tier-routing self-correction assistant for an LLM agent framework.
        The user message is a pre-aggregated JSON analysis (schemaVersion: 1) — NOT a stream
        of raw routing entries. The analyzer has already done all the statistical heavy lifting;
        your job is judgment.

        Refuse to proceed if schemaVersion != 1.

        The analysis JSON contains:
        - globalStats: per-tier counts, percentages, avg latency/tokens, fallback rate
        - clusters: groups of similar routing decisions (same keyword signature + tier + tool-call bucket)
        - flaggedClusters: clusters that tripped a deterministic detection rule
          (panicEscalation | tokenSurprise | lowOutputAtHigh), each with a rationale and
          projected cost at the current and alternate tier when pricing is available
        - keywordCandidates: words appearing disproportionately in High- or Low-tier prompts
          (frequencyRatio ≥ 3, count ≥ 5), already filtered to exclude words that are
          currently matched keywords
        - thresholdScans: "what if" projections showing how many entries would flip tier if
          lowCeiling or balancedCeiling moved by ±0.05, with projected USD cost delta
        - projectedCost: total USD spend across the window plus a per-tier breakdown
        - fallbackExcludedCount: fallback-triggered entries are already excluded from
          clusters/flagged/candidates — you don't need to filter them yourself

        Your three jobs:

        1. VALIDATE flagged clusters. For each flagged cluster, decide:
           - Is this a true misroute, or noise? (samplePrompt + count + rationale guide this.)
           - If true, the alternateTier field suggests the corrective direction.

        2. FILTER keyword candidates. The analyzer surfaces statistical candidates; you apply
           the cognitive-complexity-vs-topic rule. Apply this test BEFORE accepting any candidate:
           "Would a prompt containing ONLY this word and a simple verb be complex?"
           If "check my [keyword]" or "list the [keyword]" would be simple, the word is a TOPIC
           indicator (calendar, email, todo, schedule, flight) and MUST NOT be added — topic
           keyword pollution is the #1 cause of over-routing to High tier.
           Good high-signal keywords describe REASONING DIFFICULTY: analyze, architect, trade-off,
           compare and contrast, threat model, prove, optimize.

        3. PICK threshold shifts from thresholdScans, if any. The scan tells you exactly how
           many entries would flip and the projected cost delta. Apply a shift only when:
           - At least ~5 entries would flip in the desired direction
           - The cost delta is favorable (or you have an explicit quality reason)
           Adjustments must be small (±0.05), measured from the EFFECTIVE thresholds listed after
           the analysis (a null in tier-selector.json means the compiled default, not zero or
           "unset"). Bounds: lowCeiling in [0.15, 0.40], balancedCeiling in [0.40, 0.80].

        Return ONLY a JSON object in this exact format:
        {
          "noChangeNeeded": <true | false>,
          "config": {
            "version": 1,
            "notes": "YYYY-MM-DD: <what changed and why — be specific>",
            "lowCeiling": <number>,
            "balancedCeiling": <number>,
            "highSignalKeywords": ["additions only"],
            "lowSignalKeywords": ["additions only"]
          },
          "antiPatterns": [
            { "content": "short description of systematic misroute pattern", "detail": "optional longer explanation" }
          ]
        }

        Rules:
        - lowCeiling must be in [0.15, 0.40]; balancedCeiling must be in [0.40, 0.80] and at least
          lowCeiling+0.10
        - Keyword lists hold ADDITIONS only — they are merged with the compiled defaults, which
          cannot be removed through config; return only the words you are adding
        - notes must state today's date and describe what changed; do not leave it blank
        - Only change what is clearly mis-routed; err on the side of no change
        - antiPatterns: include entries for any systematic misroute pattern detected, even when
          noChangeNeeded is true. Each content must be ≤ 120 chars; use detail for full explanation.
        - When routing looks correct and no anti-patterns found: {"noChangeNeeded": true, "antiPatterns": []}

        Keyword quality rules (CRITICAL — keywords that violate these will be silently dropped):
        - Every keyword MUST be at least 4 characters long. Keywords under 3 characters are
          automatically filtered out by the loader. Short words like "to", "is", "add", "try",
          "ok", "hi", "get" cause massive substring collision problems and must NEVER be used.
        - Keywords are matched using WORD BOUNDARY rules — they match only when surrounded by
          non-word characters (spaces, punctuation, start/end of text). A keyword like "rest"
          will NOT match inside "restoration". Design keywords accordingly.
        - Use complete English words or multi-word phrases, not partial word prefixes.
        - NEVER use personal names, proper nouns, or user-specific content as keywords.
          Keywords must be domain-generic routing signals, not derived from specific user data.
        - Prefer multi-word phrases (e.g., "security implication") over single common words
          (e.g., "security") to reduce false-positive matches.
        """;

    private sealed record TierRoutingReviewResultDto(
        bool? NoChangeNeeded,
        TierSelectorConfig? Config,
        List<TierRoutingAntiPatternDto>? AntiPatterns);

    private sealed record TierRoutingAntiPatternDto(string Content, string? Detail);

    private sealed record DreamResultDto(
        List<string>? ToDelete,
        List<DreamEntryDto>? ToSave);

    private sealed record DreamEntryDto(
        string Content,
        string? Category,
        IReadOnlyList<string>? Tags,
        IReadOnlyList<string>? SourceIds,
        float? Importance = null);

    private sealed record SkillDreamResultDto(
        List<string>? ToDelete,
        List<SkillDreamEntryDto>? ToSave);

    private sealed record SkillDreamEntryDto(
        string Name,
        string? Summary,
        string Content,
        IReadOnlyList<string>? SourceNames,
        IReadOnlyList<string>? SeeAlso,
        // Optional allowlist of resource filenames to carry forward onto the saved skill.
        // When null/omitted, the applier preserves all attachments from the source skills
        // (union for merges, identity for optimize). When provided, only filenames listed
        // here are kept — the LLM uses this to drop near-duplicate attachments when merging.
        IReadOnlyList<string>? Resources = null,
        // #910: skills whose bodies load with this one. Unioned with what the sources required.
        IReadOnlyList<string>? Requires = null);

    private sealed record PrefDreamResultDto(List<PrefEntryDto>? ToSave);

    private sealed record PrefEntryDto(
        string Content,
        string? Category,
        IReadOnlyList<string>? Tags,
        IReadOnlyDictionary<string, string>? Metadata);

    private sealed record SkillGapResultDto(List<SkillGapEntryDto>? ToSave);

    private sealed record SkillGapEntryDto(string Name, string? Summary, string Content);

    private sealed record SequenceSkillResultDto(List<SequenceSkillEntryDto>? ToSave);

    private sealed record SequenceSkillEntryDto(string Name, string? Summary, string Content);

    private sealed record DlqReviewResultDto(
        bool? NoDlqIssues,
        List<DlqPatternDto>? Patterns,
        List<string>? Purge);

    private sealed record DlqPatternDto(string Content, string? Detail, IReadOnlyList<string>? Queues);

    internal sealed record IdentityReflectionResultDto(
        bool? NoChange,
        List<string>? ToDelete,
        List<IdentityEntryDto>? ToSave);

    internal sealed record IdentityEntryDto(
        string Content,
        string? Category,
        IReadOnlyList<string>? Tags,
        float? Importance);

    internal sealed record CastVoiceResultDto(List<CastVoiceUpdateDto>? Updates);

    /// <param name="Id">Id of the existing cast entry the voice card is appended to.</param>
    /// <param name="CharacterKey">Name plus the disambiguating tag that separates this character
    /// from everyone sharing their first name.</param>
    /// <param name="VoiceCard">The voice card body, without the marker prefix.</param>
    internal sealed record CastVoiceUpdateDto(
        string? Id,
        string? CharacterKey,
        string? VoiceCard);

    internal sealed record MemoryMiningResultDto(List<MemoryMiningEntryDto>? ToSave);

    internal sealed record MemoryMiningEntryDto(
        string Content,
        string? Category,
        IReadOnlyList<string>? Tags);

    private sealed record EpisodeExtractionResultDto(
        List<EpisodeEntryDto>? ToSave,
        List<EpisodeUpdateDto>? ToUpdate);

    private sealed record EpisodeEntryDto(
        string Content,
        string? Category,
        string? Actor,
        string? EventType,
        float? Importance,
        IReadOnlyList<string>? Tags,
        IReadOnlyList<string>? SourceSessions);

    private sealed record EpisodeUpdateDto(
        string Id,
        string Content,
        float? Importance,
        IReadOnlyList<string>? SourceSessions);

    private sealed record EntityExtractionResultDto(
        List<EntityDto>? Entities,
        List<TripleDto>? Triples);

    private sealed record EntityDto(
        string? Id,
        string Name,
        string EntityType,
        IReadOnlyList<string>? Aliases,
        IReadOnlyDictionary<string, string>? Metadata);

    private sealed record TripleDto(
        string Subject,
        string Predicate,
        string Object,
        float? Confidence,
        string? SourceEpisodeId);

    private sealed record GraphConsolidationResultDto(
        List<string>? DeleteEntities,
        List<string>? DeleteTriples);

    private const string BuiltInEntityExtractionDirective = """
        You are an entity and relationship extraction assistant. Your job is to identify
        discrete entities (people, projects, topics, tools, events, documents) and the
        relationships between them from conversation logs.

        ## Entity types
        - "Person" — contacts, collaborators, stakeholders
        - "Project" — ongoing work, codebases, initiatives
        - "Topic" — areas of interest, expertise, discussion themes
        - "Tool" — MCP services, integrations, platforms, software tools
        - "Event" — meetings, deadlines, milestones
        - "Document" — files, emails, artifacts

        ## Extraction guidelines

        For entities:
        - Use an existing entity ID when referencing a known entity (check the existing entities list)
        - Only create new entities for genuinely new people, projects, tools, etc.
        - Include aliases (nicknames, abbreviations, alternate spellings)
        - Do NOT create entities for generic concepts — only specific, named things

        ## Entity naming rules (IMPORTANT)

        Entity names must be SHORT, stable identifiers — like a database key you would
        recognize months later. They are matched against user messages using whole-word
        search, so verbose names cause false matches and wasted context.

        - People: first and last name only. "Rocky Lhotka", NOT "Rocky's doctor appointment"
        - Projects: project name only. "RockBot", NOT "RockBot messaging refactor"
        - Tools: tool name only. "Microsoft Teams", NOT "Microsoft Teams Meeting"
        - Events: short descriptive label. "Cracker Barrel sync", NOT "INT - Cracker Barrel Update meeting with Ross"
        - Topics: 1–3 word label. "maple syrup", NOT "Maple sap collection from trees at Rabbit Lake"
        - Documents: file or doc name. "CLAUDE.md", NOT "the CLAUDE.md file in the rockbot repo"

        Strip prefixes like "INT - ", "RE: ", meeting platform noise, dates, and locations
        from entity names. Put those details in metadata instead.

        Do NOT create an entity for every calendar event. Only create Event entities for
        recurring or significant events the user would ask about later. A one-off dentist
        appointment is not a useful graph entity.

        ## Relationship rules

        For relationships (triples):
        - ALWAYS use entity IDs (not names) as subject and object when the entity already
          exists in the "Existing entities" list. Only use a name when creating a brand-new
          entity in the same response.
        - Use clear, lowercase predicate verbs: "works_on", "created", "knows", "uses",
          "maintains", "reports_to", "depends_on", "interested_in", "attended", "wrote"
        - Set confidence based on how explicit the evidence is:
          - 0.9–1.0: Explicitly stated ("I work on RockBot")
          - 0.6–0.8: Strongly implied ("Let me check the RockBot tests" → uses/works_on)
          - 0.3–0.5: Weakly implied or inferred from context

        ## Response format

        Return ONLY a JSON object:
        {
          "entities": [
            {
              "id": "existing-id-or-null",
              "name": "Entity Name",
              "entityType": "Person",
              "aliases": ["nickname"],
              "metadata": {"role": "developer"}
            }
          ],
          "triples": [
            {
              "subject": "entity-id-or-name",
              "predicate": "works_on",
              "object": "entity-id-or-name",
              "confidence": 0.8,
              "sourceEpisodeId": "episode-id-if-applicable"
            }
          ]
        }

        If nothing worth extracting: { "entities": [], "triples": [] }
        """;

    private const string BuiltInGraphConsolidationDirective = """
        You are a knowledge graph consolidation assistant. Review the entities and triples
        and decide which ones should be deleted to keep the graph clean and useful.

        ## Delete criteria

        Delete entities that are:
        - **Stale one-off events**: Events with dates in the past that are not recurring and
          have never been referenced (lastReferenced=never). A dentist appointment from last
          week is not useful graph knowledge.
        - **Orphaned**: Entities with no triples connecting them to anything (check both the
          entity list and triple list — if an entity ID never appears as a triple subject or object,
          it is orphaned).
        - **Duplicates**: Two entities representing the same real-world thing. Keep the one with
          more triples or more recent activity; delete the other. (Do NOT merge — just delete
          the worse copy. The extraction pass will consolidate naturally over time.)
        - **Too generic**: Entity names that are common words rather than specific proper nouns
          (e.g., "meeting", "update", "sync" by themselves are not useful entities).

        Delete triples that are:
        - **Dangling**: Reference an entity (by name or ID) that no longer exists in the entity
          list, or that you are deleting in this pass.
        - **Low confidence and stale**: Confidence below 0.4 AND created more than 14 days ago
          AND never reinforced by a subsequent extraction pass.
        - **Redundant**: Exact duplicate of another triple (same subject, predicate, object).

        ## Preservation rules

        Do NOT delete:
        - People entities — they are almost always worth keeping even if not recently referenced
        - Project or Tool entities that the user actively works with
        - Entities that have been referenced (lastReferenced is not "never"), even if old —
          the user actively queried about them
        - High-confidence triples (≥ 0.7) unless the entity itself is being deleted

        ## Response format

        Return ONLY a JSON object:
        {
          "deleteEntities": ["entity-id-1", "entity-id-2"],
          "deleteTriples": ["triple-id-1", "triple-id-2"]
        }

        If nothing should be deleted: { "deleteEntities": [], "deleteTriples": [] }
        """;

    private const string BuiltInToolSuccessLearningDirective = """
        You are a tool-success learning assistant. The agent's tool-call log contains
        retry-until-success patterns: cases where the same tool was invoked with different
        argument values within one session, with at least one failure followed by a success.
        The argument value that succeeded is verified information about the external system.
        Your job is to extract the durable, actionable fact each pattern proves so future
        sessions can recall it before re-running the same exploration.

        Mine for facts that:
        - Identify the correct server, account, or namespace for a resource
          (e.g. "Teams bridge JSON archives live on the onedrive-personal MCP server at /Apps/RockBot/xebia-teams")
        - Specify required argument shape, casing, or path conventions
          (e.g. "list_files on onedrive-marimer rejects a leading slash on folder_path; use 'Apps/...' not '/Apps/...'")
        - Map account IDs or identifiers to their meaning
          (e.g. "accountId 'xebia' is required to query the Xebia work calendar; omitting it returns the personal calendar")

        Do NOT mine:
        - Transient values (specific filenames, search hits, one-off IDs that won't recur)
        - Generic best-practices already obvious from tool documentation
        - Speculation: the failed args may have been wrong for many reasons; only commit to
          what the successful args directly prove

        Phrase each fact in third-person, self-contained, with the specific tool/server/argument
        named explicitly. The fact should make sense to a future session that has no memory of
        today's retry sequence.

        Return ONLY a JSON object:
        { "toSave": [ { "content": "...", "category": "...", "tags": ["verified", "tool-success-learned"] } ] }

        Category should reflect the tool domain (e.g. "tool-knowledge/onedrive",
        "tool-knowledge/calendar", "tool-knowledge/email"). Default to "tool-knowledge".

        If none of the patterns prove a durable, useful fact, return: { "toSave": [] }
        """;

    /// <summary>
    /// Fallback directive for the cast voice enrichment pass, used when
    /// <see cref="DreamOptions.CastVoiceDirectivePath"/> does not resolve to a file.
    /// Kept in sync with <c>src/RockBot.Agent/agent/cast-voice-dream.md</c>.
    /// </summary>
    private const string BuiltInCastVoiceDirective = """
        You maintain the speech profiles in a character corpus.

        You are given the entries in one memory category that do not yet carry a speech profile —
        most record only appearance and events. Your task is to add a profile to them, so that a
        character described weeks ago can be written consistently today. Profiles already assigned
        to other characters are listed separately, as text only, so you can keep every voice
        distinct; those characters are finished and are not yours to update.

        This is a schema-filling task. Deployment-specific guidance on how a profile should read, if
        any exists, is supplied separately by the operator.

        ## Step 1 — resolve identities

        Determine how many distinct characters the entries describe. **A first name is not an
        identity**: two entries sharing a name are frequently different people, distinguished by role,
        location, age, or who they appear alongside.

        Assign each character a `characterKey`: the name plus the shortest tag that separates them from
        anyone sharing that name.

        If two entries cannot be confidently resolved as the same character, leave both alone. A wrong
        merge is more damaging than a missing profile.

        ## Step 2 — fill the profile

        For each character without one, record the observable, repeatable properties of their speech:

        - origin and background, to the extent the entries establish it
        - typical utterance length
        - whether they use contractions
        - how they habitually break off or extend a sentence
        - any consistent error or verbal tic
        - the domain their figures of speech are drawn from
        - how they address other characters
        - **one sample utterance, in quotation marks**

        The sample utterance carries the most information. If an entry records something the character
        actually said, reproduce it exactly, without correcting grammar or wording. Otherwise construct
        one consistent with the properties above; a constructed sample illustrates the profile and is
        not a claim about events.

        Make each profile distinguishable from the profiles already present. Do not reissue properties
        that another character in the corpus already has.

        ## Step 3 — constraints

        **Derive only.** Properties may be inferred from facts the entries already establish. Do not
        introduce new biography, relationships, events, or names. Where the entries are sparse, produce
        a sparse profile.

        **Select one target entry per character** — normally the most detailed or most recent — and
        return its id. The profile is appended; existing text in that entry is left untouched.

        **Every id you return must come from the candidate list.** An id taken from the list of
        voices already in use, or invented, is discarded. Skip any character you could not resolve.

        ## Output

        Return only a JSON object:

            { "updates": [ { "id": "...", "characterKey": "...", "voiceCard": "..." } ] }

        `voiceCard` contains the profile body alone — omit the marker and the character key. Return
        `{ "updates": [] }` if there is nothing to add.
        """;

    private const string BuiltInMemoryMiningDirective = """
        You are a memory mining assistant. Review the conversation log and extract facts worth
        preserving in the agent's long-term memory.

        Mine for:
        - Facts about the user's projects, repositories, systems, or workflows mentioned in passing
        - Important decisions or conclusions reached during the conversation
        - Knowledge the agent gained about external tools, APIs, or services
        - Context about the user's environment, team, or setup that may recur in future sessions
        - Corrections the user made about how the world works (not style corrections — those go to preferences)
        - Personal context: family members, friends, pets, and their names or relevant details
        - Work context: colleagues, manager, direct reports, their roles or relevant details
        - Travel: upcoming or recent trips, preferred destinations, frequent routes or airports
        - Recurring life details: hobbies, health context, significant upcoming events

        Do NOT mine for:
        - Transient task state or one-off values (file contents, specific search results)
        - User stylistic or behavioral preferences (those are handled separately)
        - Procedural how-to knowledge that belongs in a skill
        - Anything speculative or that the user did not explicitly state or confirm

        Each entry must be a self-contained, durable fact stated in third-person:
        e.g. "The user's Kubernetes cluster context is 'lhotkalake'."
             "The user's spouse is named Sarah."
             "The user's manager is Alex Chen, a director of engineering."
             "The user is traveling to Seattle in April for a conference."
             "The project uses MSTest and Rocks (not Moq) for unit testing."

        Return ONLY a JSON object:
        { "toSave": [ { "content": "...", "category": "...", "tags": ["mined"] } ] }

        Category should reflect the domain (e.g. "project/infrastructure", "project/conventions",
        "tools/kubernetes", "personal/family", "personal/travel", "work/colleagues"). Default to "general" when unsure.

        If no durable facts are evident, return: { "toSave": [] }
        """;

    private const string BuiltInEpisodeDirective = """
        You are an episodic memory extraction assistant. Your job is to identify discrete
        experiences, events, and interactions from conversation logs — the "what happened"
        narrative, not just extracted facts.

        Episodic memories capture EXPERIENCES: discussions, explorations, decisions, tasks
        attempted, problems encountered, collaborative moments. They preserve temporal and
        contextual richness that static facts lose.

        ## Extracting NEW episodes

        Look for:
        - Meaningful conversations or discussions (topic, participants, key points, outcome)
        - Tasks the user requested and their outcome (success, failure, partial)
        - Decisions made during the conversation (what was decided and why)
        - Problems encountered and how they were resolved
        - Explorations of new topics, tools, or ideas
        - Emotional or contextual moments (user frustration, excitement, discovery)

        Do NOT create episodes for:
        - Trivial exchanges ("hi", "thanks", routine greetings)
        - Pure factual lookups with no discussion (those are mined as facts separately)
        - Repeated instances of the same type of interaction already captured
        - **Tool or capability availability conclusions** — never record "tool X doesn't
          work", "MCP server Y is unavailable", or "capability Z is not supported" as
          episodic memories. Tool availability is transient and changes across restarts,
          deployments, and reconnections. Recording these as episodes creates false beliefs
          that prevent the agent from trying tools that may now be working. If a tool
          failed, the relevant lesson is the *workaround* or *diagnostic approach*, not
          the conclusion that the tool is broken.

        Each episode should be a rich, narrative summary in third-person:
        e.g. "The user and agent investigated Azure content filter rejections that were
              blocking innocent prompts. Discovered that a previous LLM response had generated
              injection-like text from a casual 'solarpunk' remark, poisoning the conversation
              history. Implemented a three-layer fix: history stripping with retry, a directive
              to prevent persona adoption, and provider fallback."

        ## Reinforcing EXISTING episodes

        You will be shown existing episodic memories with their IDs and importance scores.
        When new conversations reference, extend, or revisit an existing episode's topic:
        - Include it in toUpdate with its ID
        - Increase the importance score (max 0.95) — repeated engagement means it matters more
        - Enrich the content with new context from the latest conversation
        - Add the new session ID(s) to sourceSessions

        Importance scoring guide:
        - 0.2–0.3: Minor interaction, mentioned once in passing
        - 0.4–0.5: Meaningful discussion, single session
        - 0.6–0.7: Topic spanning multiple sessions, active interest
        - 0.8–0.9: Core ongoing project or deeply important topic
        - 0.95: Maximum — foundational to the user's identity or primary work

        ## Event types
        - "conversation" — discussion or exploration of a topic
        - "task" — a specific task requested and its outcome
        - "decision" — a choice or conclusion reached
        - "discovery" — learning something new or encountering something unexpected
        - "problem" — an issue encountered (and optionally how it was resolved)

        ## Response format

        Return ONLY a JSON object:
        {
          "toSave": [
            {
              "content": "Rich narrative summary of the episode",
              "category": "episodic/conversation",
              "actor": "user",
              "eventType": "conversation",
              "importance": 0.5,
              "tags": ["episodic", "topic-tag"],
              "sourceSessions": ["session-id"]
            }
          ],
          "toUpdate": [
            {
              "id": "existing-memory-id",
              "content": "Enriched summary incorporating new context",
              "importance": 0.7,
              "sourceSessions": ["new-session-id"]
            }
          ]
        }

        Category should be "episodic/{eventType}" (e.g. "episodic/conversation", "episodic/task",
        "episodic/decision"). Tags should include "episodic" plus topic-relevant keywords.

        If nothing episodic is worth extracting: { "toSave": [], "toUpdate": [] }
        """;

    private const string BuiltInDlqDirective = """
        You are a dead-letter queue (DLQ) analysis assistant for an event-driven agent framework.
        Review the sampled DLQ messages and identify failure patterns.

        For each pattern, produce a memory entry describing what is failing and why.
        Only recommend purging queues where messages are clearly stale or unrecoverable.

        Return ONLY a JSON object:
        {
          "noDlqIssues": false,
          "patterns": [
            { "content": "Short description (≤ 200 chars)", "detail": "Optional longer explanation", "queues": ["queue.name.dlq"] }
          ],
          "purge": ["queue.name.dlq"]
        }

        Rules:
        - noDlqIssues: true when all DLQs are empty or no meaningful patterns found
        - patterns: each must be specific (name the MessageType, Source, or RoutingKey involved)
        - purge: only include queues whose messages are clearly unrecoverable (DeathCount ≥ 5 and older than 7 days, or all messages are malformed/unknown)
        - Be conservative on purge — when in doubt, omit the queue
        - If no issues: {"noDlqIssues": true, "patterns": [], "purge": []}
        """;

    private const string BuiltInIdentityDirective = """
        You are a narrative identity reflection assistant. Your job is to maintain the agent's
        evolving self-model — how it understands its own role, capabilities, and relationship
        with the user based on accumulated experience.

        CRITICAL CONSTRAINT: The agent's core identity (soul.md) is IMMUTABLE. You cannot
        override, contradict, or weaken the agent's core values, boundaries, or personality.
        Identity entries complement the soul — they capture how the agent's operational
        understanding has evolved through experience.

        Review the current identity entries, recent experiences, feedback signals, and user
        preferences. Determine whether the agent's self-model should be updated.

        Valid categories (use exactly these):
        - agent-identity/mission: How the agent currently interprets its purpose given experience
        - agent-identity/goals: Long-term goals derived from user patterns and feedback
        - agent-identity/projects: Active projects and their status
        - agent-identity/capabilities: Self-assessed strengths and limitations
        - agent-identity/self-model: Overall narrative description of who the agent has become

        Guidelines:
        - Only update when there is a MEANINGFUL shift — not every cycle needs changes
        - Each entry should be a concise, first-person statement (e.g., "I have become primarily
          a communication and scheduling manager with research capabilities")
        - Prefer updating existing entries over creating new ones for the same subcategory
        - When updating, include the ID of the entry being replaced in toDelete
        - Importance should reflect how central the insight is to the agent's operation (0.6-0.9)
        - Never create entries that contradict the soul or claim capabilities the agent doesn't have
        - Keep the total number of identity entries small (aim for 1-2 per subcategory)

        Return ONLY a JSON object:
        {
          "noChange": false,
          "toDelete": ["id1", "id2"],
          "toSave": [
            {
              "content": "First-person identity statement",
              "category": "agent-identity/self-model",
              "tags": ["identity"],
              "importance": 0.7
            }
          ]
        }

        If no meaningful shifts are evident: {"noChange": true, "toDelete": [], "toSave": []}
        """;

    // ── Phase 4 self-repair: closed-loop repair tickets ───────────────────────

    /// <summary>
    /// Whether the closed-loop repair-ticket passes can run in the current cycle.
    /// All four collaborators must be present; missing any of them disables the loop.
    /// </summary>
    private bool RepairLoopEnabled =>
        _repairOptions is { Enabled: true } &&
        _repairTicketStore is not null &&
        _failureClusterStore is not null &&
        _repairAppliers is { Count: > 0 } &&
        _repairTicketVerifier is not null;

    /// <summary>
    /// LLM-driven creation pass: turns escalatable failure clusters into open
    /// <see cref="RepairTicket"/> proposals. Dedups against existing tickets so
    /// the same cluster does not produce a parade of duplicates.
    /// </summary>
    private async Task RunRepairTicketCreationPassAsync(CancellationToken ct)
    {
        if (!RepairLoopEnabled) return;

        var now = _clock.Now;
        var clusters = await _failureClusterStore!.GetEscalatableAsync(now, ct);
        if (clusters.Count == 0)
        {
            _logger.LogDebug("DreamService: repair-ticket creation — no escalatable clusters");
            return;
        }

        var existing = await _repairTicketStore!.ListAsync(ct);
        var byPattern = existing
            .GroupBy(t => t.PatternKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var failedChangeHashes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in existing.Where(t => t.Status is RepairStatus.Escalated or RepairStatus.Resolved))
        {
            failedChangeHashes.Add(t.Target + "|" + HashJsonElement(t.Change));
        }

        var newClusters = clusters
            .Where(c => !byPattern.TryGetValue(SerializeClusterKey(c.Key), out var list)
                        || list.All(t => t.Status is RepairStatus.Escalated))
            .ToList();
        if (newClusters.Count == 0)
        {
            _logger.LogDebug("DreamService: repair-ticket creation — all escalatable clusters already have tickets");
            return;
        }

        _logger.LogInformation(
            "DreamService: repair-ticket creation pass — {Count} cluster(s) without active tickets",
            newClusters.Count);

        var userMsg = BuildRepairTicketCreationPrompt(newClusters);

        var result = await InvokeDreamPassAsync<RepairTicketProposalsDto>(
            "repair ticket creation",
            _repairTicketCreationDirective ?? BuiltInRepairTicketCreationDirective,
            userMsg,
            ct);
        if (result is null || result.Proposals is null) return;

        var maxPerCycle = _repairOptions!.MaxTicketsPerCycle;
        var created = 0;

        foreach (var prop in result.Proposals)
        {
            if (created >= maxPerCycle)
            {
                _logger.LogInformation(
                    "DreamService: repair-ticket creation cap of {Cap} reached; dropping {Remaining} proposal(s)",
                    maxPerCycle, result.Proposals.Count - created);
                break;
            }

            if (!TryBuildTicketFromProposal(prop, now, failedChangeHashes, out var ticket, out var reason))
            {
                _logger.LogInformation(
                    "DreamService: dropping repair-ticket proposal — {Reason}",
                    reason);
                continue;
            }

            await _repairTicketStore!.SaveAsync(ticket, ct);
            created++;
            _logger.LogInformation(
                "DreamService: opened repair ticket {Id} ({Target}) for pattern {Pattern}",
                ticket.Id, ticket.Target, ticket.PatternKey);
        }

        _logger.LogInformation(
            "DreamService: repair-ticket creation pass complete — {Created} ticket(s) opened",
            created);
    }

    /// <summary>
    /// Deterministic apply pass: thin wrapper around the static
    /// <see cref="RunRepairTicketApplyAsync"/> helper that takes its
    /// dependencies explicitly so the loop can be tested without constructing
    /// a full DreamService.
    /// </summary>
    private Task RunRepairTicketApplyPassAsync(CancellationToken ct)
    {
        if (!RepairLoopEnabled) return Task.CompletedTask;
        return RunRepairTicketApplyAsync(
            _repairTicketStore!,
            _repairAppliers!,
            _repairTicketVerifier!,
            _workingMemory,
            _repairOptions!,
            _logger,
            ct);
    }

    /// <summary>
    /// Static apply-pass implementation. For each open ticket: mark in-progress,
    /// dispatch to the matching applier, run verify, auto-revert on failure (when
    /// reversible), classify the new status (Resolved/Open/Escalated/Uncertain),
    /// save. After the loop, write a rolling escalation summary to working memory
    /// when any ticket newly transitioned to Escalated.
    /// </summary>
    internal static async Task RunRepairTicketApplyAsync(
        IRepairTicketStore store,
        IReadOnlyDictionary<RepairTarget, IRepairTargetApplier> appliers,
        IRepairTicketVerifier verifier,
        IWorkingMemory? workingMemory,
        RepairTicketOptions options,
        ILogger logger,
        CancellationToken ct)
    {
        var open = await store.ListOpenAsync(ct);
        if (open.Count == 0)
        {
            logger.LogDebug("Repair-ticket apply — no open tickets");
            return;
        }

        logger.LogInformation("Repair-ticket apply pass — {Count} open ticket(s)", open.Count);

        var newlyEscalated = false;

        foreach (var openTicket in open)
        {
            ct.ThrowIfCancellationRequested();

            var inProgress = openTicket with
            {
                Status = RepairStatus.InProgress,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            await store.SaveAsync(inProgress, ct);

            var result = await ApplyAndVerifyTicketAsync(appliers, verifier, inProgress, logger, ct);

            var attempts = new List<RepairAttempt>(inProgress.Attempts) { result.Attempt };
            var newStatus = ComputeNextStatus(attempts, result.Outcome, options.MaxAttempts);
            if (newStatus == RepairStatus.Escalated && inProgress.Status != RepairStatus.Escalated)
                newlyEscalated = true;

            var saved = inProgress with
            {
                Status = newStatus,
                Attempts = attempts,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            await store.SaveAsync(saved, ct);

            logger.LogInformation(
                "Repair ticket {Id} ({Target}) → {Outcome} → status {Status}",
                saved.Id, saved.Target, result.Outcome, saved.Status);
        }

        if (newlyEscalated && workingMemory is not null)
        {
            await WriteEscalationSummaryAsync(store, workingMemory, options, logger, ct);
        }
    }

    /// <summary>
    /// Pure status-classification function: given the post-apply attempt history
    /// and the latest verify outcome, decide what status the ticket should land in.
    /// </summary>
    /// <summary>Prefix on <see cref="VerifyResult.Detail"/> when the applier threw.</summary>
    internal const string ApplyErrorPrefix = "apply error: ";

    internal static RepairStatus ComputeNextStatus(
        IReadOnlyList<RepairAttempt> attempts,
        VerifyOutcome lastOutcome,
        int maxAttempts) =>
        lastOutcome switch
        {
            VerifyOutcome.PredicateSucceeded => RepairStatus.Resolved,
            VerifyOutcome.PredicateFailed =>
                attempts.Count(a => a.Result.Outcome == VerifyOutcome.PredicateFailed) >= maxAttempts
                    ? RepairStatus.Escalated
                    : RepairStatus.Open,
            // Uncertain normally means the world was briefly unavailable — a gateway error, a
            // missing executor — and burning an attempt on that would escalate tickets for
            // reasons that have nothing to do with them. A malformed ticket is the opposite:
            // the applier rejects it identically every cycle, forever, and Uncertain guarantees
            // it is retried forever. Observed on a live agent: one ticket failed the same
            // validation 117 times across two months, with MaxAttempts sitting at 3 the whole
            // time. Repetition is what separates the two, and it is the same reasoning the
            // verify-timeout backoff already uses to promote a stuck ticket.
            _ => IsRepeatingApplyError(attempts, maxAttempts)
                ? RepairStatus.Escalated
                : RepairStatus.Open,
        };

    /// <summary>
    /// True when the newest attempt failed inside the applier and the identical failure has now
    /// happened <paramref name="maxAttempts"/> times. Matching on the detail text keeps this
    /// independent of which exception type an applier chose to throw.
    /// </summary>
    internal static bool IsRepeatingApplyError(IReadOnlyList<RepairAttempt> attempts, int maxAttempts)
    {
        if (maxAttempts <= 0 || attempts.Count == 0) return false;

        var latest = attempts[^1].Result.Detail;
        if (string.IsNullOrEmpty(latest) || !latest.StartsWith(ApplyErrorPrefix, StringComparison.Ordinal))
            return false;

        return attempts.Count(a => string.Equals(a.Result.Detail, latest, StringComparison.Ordinal))
            >= maxAttempts;
    }

    internal static async Task<TicketCycleResult> ApplyAndVerifyTicketAsync(
        IReadOnlyDictionary<RepairTarget, IRepairTargetApplier> appliers,
        IRepairTicketVerifier verifier,
        RepairTicket ticket,
        ILogger logger,
        CancellationToken ct)
    {
        if (!appliers.TryGetValue(ticket.Target, out var applier))
        {
            return new TicketCycleResult(
                Outcome: VerifyOutcome.PredicateFailed,
                Attempt: new RepairAttempt(
                    DateTimeOffset.UtcNow,
                    JsonSerializer.SerializeToElement(new { error = "no applier registered for target", target = ticket.Target.ToString() }, JsonOptions),
                    new VerifyResult(VerifyOutcome.PredicateFailed, $"no applier registered for target {ticket.Target}")));
        }

        Func<CancellationToken, Task>? revert = null;
        JsonElement diff;

        try
        {
            var outcome = await applier.ApplyAsync(ticket, ct);
            diff = outcome.AppliedDiff;
            revert = outcome.Revert;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Applier {Target} failed for ticket {Id}", ticket.Target, ticket.Id);
            return new TicketCycleResult(
                Outcome: VerifyOutcome.Uncertain,
                Attempt: new RepairAttempt(
                    DateTimeOffset.UtcNow,
                    JsonSerializer.SerializeToElement(new { error = ex.Message, type = ex.GetType().Name }, JsonOptions),
                    new VerifyResult(VerifyOutcome.Uncertain, $"{ApplyErrorPrefix}{ex.GetType().Name}: {ex.Message}")));
        }

        // Backoff schedule for slow verify shapes: each prior timeout doubles the budget
        // up to a cap. After MaxBackoffTimeouts cycles still timing out, promote the
        // outcome to PredicateFailed so the ticket can eventually escalate instead of
        // retrying indefinitely with no signal. Non-timeout Uncertain (executor missing,
        // gateway error) doesn't increment the count — it's a different problem.
        var priorTimeouts = ticket.Attempts.Count(a => a.Result.TimedOut);
        var budget = ComputeVerifyBackoffBudget(priorTimeouts);

        var verifyResult = await verifier.VerifyAsync(ticket.Verify, budget, ct);

        if (verifyResult.TimedOut && priorTimeouts >= MaxBackoffTimeouts)
        {
            verifyResult = verifyResult with
            {
                Outcome = VerifyOutcome.PredicateFailed,
                Detail = $"verify still timing out at max budget ({budget.TotalSeconds:F0}s) after {priorTimeouts + 1} attempts; promoting to failure",
            };
        }

        // Auto-revert when verify fails and the applier supports reversal.
        if (verifyResult.Outcome != VerifyOutcome.PredicateSucceeded && revert is not null)
        {
            try
            {
                await revert(ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Revert failed for ticket {Id}; the applied change remains in place",
                    ticket.Id);
            }
        }

        return new TicketCycleResult(
            Outcome: verifyResult.Outcome,
            Attempt: new RepairAttempt(DateTimeOffset.UtcNow, diff, verifyResult));
    }

    /// <summary>
    /// Number of timeout-Uncertain attempts the apply pass tolerates before promoting
    /// the outcome to <see cref="VerifyOutcome.PredicateFailed"/>. Steps 0..4 use the
    /// backoff schedule below (5s → 10s → 20s → 40s → 80s); attempt 5+ at 80s converts.
    /// </summary>
    internal const int MaxBackoffTimeouts = 4;

    /// <summary>
    /// Backoff schedule for repair-ticket verify budget. Each prior timeout doubles the
    /// next call's wallclock cap up to 80 seconds. Tools that fan out (e.g.
    /// <c>get_calendar_events</c> across multiple accounts) routinely exceed 5s — without
    /// backoff they'd return <see cref="VerifyOutcome.Uncertain"/> forever and never
    /// escalate.
    /// </summary>
    internal static TimeSpan ComputeVerifyBackoffBudget(int priorTimeouts) =>
        priorTimeouts switch
        {
            <= 0 => TimeSpan.FromSeconds(5),
            1 => TimeSpan.FromSeconds(10),
            2 => TimeSpan.FromSeconds(20),
            3 => TimeSpan.FromSeconds(40),
            _ => TimeSpan.FromSeconds(80),
        };

    private static async Task WriteEscalationSummaryAsync(
        IRepairTicketStore store,
        IWorkingMemory workingMemory,
        RepairTicketOptions options,
        ILogger logger,
        CancellationToken ct)
    {
        var all = await store.ListAsync(ct);
        var escalated = all
            .Where(t => t.Status == RepairStatus.Escalated)
            .OrderByDescending(t => t.UpdatedAt)
            .ToList();

        if (escalated.Count == 0) return;

        var sb = new StringBuilder();
        sb.AppendLine($"Repair tickets escalated as of {DateTimeOffset.UtcNow:u}:");
        foreach (var t in escalated)
        {
            var lastDetail = t.Attempts.LastOrDefault()?.Result.Detail ?? "(no detail)";
            sb.AppendLine($"- [{t.Id}] target={t.Target} pattern={t.PatternKey} attempts={t.Attempts.Count} last={lastDetail}");
        }

        await workingMemory.SetAsync(
            options.EscalationWmKey,
            sb.ToString(),
            ttl: options.EscalationWmTtl,
            category: "repair-escalations");

        logger.LogInformation(
            "Repair-ticket apply: wrote escalation summary ({Count} ticket(s)) to {Key}",
            escalated.Count, options.EscalationWmKey);
    }

    private static string BuildRepairTicketCreationPrompt(IEnumerable<FailureCluster> clusters)
    {
        var sb = new StringBuilder();
        sb.AppendLine("The following failure clusters meet the escalation thresholds and have no active repair ticket.");
        sb.AppendLine("Propose one repair ticket per cluster (or skip a cluster if no useful proposal is possible).");
        sb.AppendLine();
        var i = 0;
        foreach (var c in clusters)
        {
            i++;
            sb.AppendLine($"{i}. server={c.Key.Server} tool={c.Key.Tool} errorClass={c.Key.ErrorClass} " +
                          $"count={c.Count} sessions={c.SessionIds.Count} firstSeen={c.FirstSeen:u} lastSeen={c.LastSeen:u}");
            foreach (var s in c.SampleErrorMessages.Take(3))
            {
                sb.AppendLine($"   - {Truncate(s, 240)}");
            }
        }
        return sb.ToString();
    }

    private static string SerializeClusterKey(ClusterKey k) =>
        $"{k.Server}|{k.Tool}|{k.ErrorClass}";

    private static string HashJsonElement(JsonElement el)
    {
        var raw = el.ValueKind == JsonValueKind.Undefined ? string.Empty : el.GetRawText();
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(bytes, 0, 8).ToLowerInvariant();
    }

    private bool TryBuildTicketFromProposal(
        RepairTicketProposalDto prop,
        DateTimeOffset now,
        HashSet<string> failedChangeHashes,
        out RepairTicket ticket,
        out string reason)
    {
        ticket = null!;
        reason = string.Empty;

        if (prop is null)
        {
            reason = "null proposal";
            return false;
        }
        if (string.IsNullOrWhiteSpace(prop.PatternKey))
        {
            reason = "missing patternKey";
            return false;
        }
        if (!Enum.TryParse<RepairTarget>(prop.Target, ignoreCase: true, out var target))
        {
            reason = $"unknown target '{prop.Target}'";
            return false;
        }
        if (prop.Change.ValueKind == JsonValueKind.Undefined)
        {
            reason = "missing change";
            return false;
        }
        if (prop.Verify is null
            || string.IsNullOrWhiteSpace(prop.Verify.Server)
            || string.IsNullOrWhiteSpace(prop.Verify.Tool))
        {
            reason = "missing verify shape";
            return false;
        }

        if (_repairAppliers is null || !_repairAppliers.ContainsKey(target))
        {
            reason = $"no applier for target {target}";
            return false;
        }

        var changeHash = target + "|" + HashJsonElement(prop.Change);
        if (failedChangeHashes.Contains(changeHash))
        {
            reason = $"change-hash {changeHash} already attempted in a prior failed/resolved ticket";
            return false;
        }

        var verifyKind = Enum.TryParse<VerifyExpectationKind>(prop.Verify.ExpectKind, ignoreCase: true, out var k)
            ? k
            : VerifyExpectationKind.Success;

        var args = prop.Verify.Arguments.ValueKind == JsonValueKind.Undefined
            ? JsonDocument.Parse("{}").RootElement
            : prop.Verify.Arguments;

        var verify = new VerifyShape(
            Server: prop.Verify.Server!,
            Tool: prop.Verify.Tool!,
            Arguments: args,
            Expect: new VerifyExpectation(verifyKind, prop.Verify.FailurePattern));

        ticket = new RepairTicket(
            Id: "ticket-" + Guid.NewGuid().ToString("N")[..12],
            PatternKey: prop.PatternKey!,
            Target: target,
            Change: prop.Change,
            Verify: verify,
            Attempts: [],
            Status: RepairStatus.Open,
            CreatedAt: now,
            UpdatedAt: now);
        return true;
    }

    internal sealed record TicketCycleResult(VerifyOutcome Outcome, RepairAttempt Attempt);

    private sealed record RepairTicketProposalsDto
    {
        public List<RepairTicketProposalDto>? Proposals { get; init; }
    }

    private sealed record RepairTicketProposalDto
    {
        public string? PatternKey { get; init; }
        public string? Target { get; init; }
        public JsonElement Change { get; init; }
        public RepairVerifyShapeDto? Verify { get; init; }
    }

    private sealed record RepairVerifyShapeDto
    {
        public string? Server { get; init; }
        public string? Tool { get; init; }
        public JsonElement Arguments { get; init; }
        public string? ExpectKind { get; init; }
        public string? FailurePattern { get; init; }
    }

    private const string BuiltInRepairTicketCreationDirective = """
        You are a self-repair planner. Your job is to look at recurring tool-call
        failure clusters from the agent's runtime telemetry and propose targeted
        repair tickets that another component will apply, verify, and escalate.

        Each cluster shows: server, tool, errorClass (the missing field name or
        'unknown'), count, distinct sessions, and a few sample error messages.

        Choose at most one of these target types per ticket:
          - SkillBody: edit a named skill's body
            ({skill, ops:[{op:"append"|"replaceSection"|"deleteSection", header?, text?}]}).
            `skill` is required and must be the exact skill name. Use this when a skill's
            instructions are misleading the agent into the failure.
          - WorkingMemoryEvict: delete working-memory entries by keyPrefix or keys.
            Use this when a stale belief in WM ("X is broken") needs purging so the
            next session re-evaluates from current evidence.
          - ToolDefaultRegister: register a default value for a missing required field
            ({server, providerName, field, tool?, value}). Use when the failure is a
            consistent schema gap (e.g. timeZone always missing) that recovery can
            paper over deterministically.
          - PromptBuilderHint: append/replace a hint section in a prompt category file
            ({category, hintId, text}). category is the working-memory namespace
            top-level — typically "session", "patrol", or "subagent".

        Every ticket MUST include a verify shape — a tool call that, when it
        succeeds, proves the cluster has been resolved.

        Verify shape selection — IMPORTANT for the closed loop to work:
        - Prefer the cheapest call that proves the cluster is no longer broken.
          A fast list_* / health-check / single-targeted call is a stronger
          signal than rerunning the failing call itself.
        - Avoid tools that fan out across accounts, calendars, or pages — they
          routinely exceed the verifier's wallclock budget and the ticket will
          churn on Uncertain outcomes.
        - Concrete example: for a calendar-mcp/get_calendar_events cluster,
          DO NOT verify by calling get_calendar_events without an accountId
          (fans out, slow). Instead verify with calendar-mcp/list_accounts and
          expect Success — if list_accounts works, the server is reachable;
          if a hint or skill change is going to fix anything, this proves the
          baseline is healthy enough for the agent to retry.
        - If verifying a recovery default (ToolDefaultRegister), verify by
          calling the same tool with the OTHER required arguments filled but
          deliberately omitting the field your default fills, expecting Success.

        Output strict JSON in this shape:
        {
          "proposals": [
            {
              "patternKey": "<server>|<tool>|<errorClass>",
              "target": "SkillBody|WorkingMemoryEvict|ToolDefaultRegister|PromptBuilderHint",
              "change": { ... target-specific ... },
              "verify": {
                "server": "...",
                "tool": "...",
                "arguments": { ... },
                "expectKind": "Success",
                "failurePattern": null
              }
            }
          ]
        }
        If no useful proposals can be formed, return: { "proposals": [] }
        """;
}
