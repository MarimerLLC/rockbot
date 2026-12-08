using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RockBot.Host;
using RockBot.Llm;
using RockBot.Memory;
using RockBot.Messaging;
using RockBot.Tools;

namespace RockBot.Subagent.Worker;

/// <summary>
/// Per-task runner abstraction. Extracted as an interface so
/// <see cref="WorkerManager"/> can be unit-tested with a stub runner without
/// resolving the full LLM/context-builder DI graph.
/// </summary>
public interface IWorkerRunner
{
    Task<WorkerResult> RunAsync(
        string runId,
        WorkerDefinition definition,
        string primarySessionId,
        string batchId,
        TimeSpan timeout,
        CancellationToken ct);
}

/// <summary>
/// Executes a single worker task: builds slim context, runs the lean LLM loop,
/// and writes a structured <see cref="WorkerResult"/> to the result key. Resolved
/// per-task from a DI scope so per-task tool wiring (working memory namespace,
/// report-progress baking) stays self-contained.
/// </summary>
internal sealed class WorkerRunner(
    AgentLoopRunner agentLoopRunner,
    AgentContextBuilder agentContextBuilder,
    IWorkingMemory workingMemory,
    IToolRegistry toolRegistry,
    IOptions<WorkerOptions> options,
    IOptions<WorkingMemoryOptions> workingMemoryOptions,
    IMessagePublisher publisher,
    AgentIdentity agent,
    AgentProfile agentProfile,
    ILogger<WorkerRunner> logger) : IWorkerRunner
{
    /// <summary>
    /// Tool sources that workers never see. Source matches drop the tool from the
    /// registry-derived AIFunction set before allowlist filtering.
    /// </summary>
    private static readonly HashSet<string> ExcludedSources = new(StringComparer.OrdinalIgnoreCase)
    {
        "subagent",   // workers are leaf nodes
        "worker",     // no nested spawn_workers
        "scheduling", // no creating schedules
        "a2a",        // invoke_agent results fold into a different session
    };

    /// <summary>
    /// Specific tool names workers never see, regardless of source. These are
    /// curation/admin tools that the lean LLM lacks the context to use well.
    /// </summary>
    private static readonly HashSet<string> ExcludedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "mcp_register_server",
        "mcp_answer",
        "mcp_unregister_server",
        "save_memory",
        "edit_memory",
        "edit_memory_tags",
        "save_skill",
        "edit_skill",
        "promote_skill_asset",
        "remove_skill_resource",
        "update_schedule_directive",
        "edit_schedule_directive",
        "invoke_agent",
    };

    /// <summary>
    /// Registry <see cref="ToolRegistration.Source"/> of the MCP gateway tools
    /// (<c>mcp_list_services</c>, <c>mcp_get_service_details</c>,
    /// <c>mcp_invoke_tool</c>, <c>mcp_get_prompt</c>, plus the two admin tools).
    /// Workers ALWAYS retain gateway tools regardless of a definition's
    /// <c>tools_allow</c> allowlist. A server-scoped allowlist like <c>["calendar-mcp.*"]</c>
    /// matches none of the gateway's literal names and would otherwise silently strip all
    /// MCP access — which is exactly the job most workers are spawned for. Typed
    /// <c>{server}__{tool}</c> wrappers, when enabled, are narrowed by the allowlist through
    /// their dotted <c>{server}.{tool}</c> form (see <see cref="QualifiedMcpName"/>). Keying off the source
    /// (rather than a hard-coded name list) means any future gateway tool is covered
    /// automatically, matching how the primary/subagent <c>ToolProfile</c> paths
    /// treat the gateway. The allowlist still narrows non-MCP registry tools
    /// (web_search, execute_python_script, spawn_wisps, …); the admin gateway tools
    /// (mcp_register_server / mcp_unregister_server) stay blocked via
    /// <see cref="ExcludedNames"/>, which is applied before this exemption.
    /// </summary>
    private const string McpGatewaySource = "mcp:management";

    public async Task<WorkerResult> RunAsync(
        string runId,
        WorkerDefinition definition,
        string primarySessionId,
        string batchId,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var workerSessionId = $"worker-{runId}";
        var workerNamespace = $"worker/{runId}";
        var resultKey = definition.ResolveResultKey(runId);

        logger.LogInformation(
            "Worker {RunId} starting (session {SessionId}, batch {BatchId}, result_key={ResultKey})",
            runId, workerSessionId, batchId, resultKey);

        var systemPrompt = BuildSystemPrompt(runId, workerNamespace, resultKey);
        var chatMessages = await agentContextBuilder.BuildForWorkerAsync(
            workerSessionId, definition.Description, ct,
            workingMemoryNamespace: workerNamespace,
            systemPromptOverride: systemPrompt);

        if (!string.IsNullOrEmpty(definition.Context))
            chatMessages.Add(new ChatMessage(ChatRole.System, $"Context: {definition.Context}"));

        // #847: data the spawner already fetched (a wisp's output, a saved result). The worker
        // filters it instead of fetching it again.
        if (await BuildInputDataMessageAsync(definition.InputKeys, workingMemory, workerNamespace,
                options.Value.MaxInlineInputChars, logger, workingMemoryOptions.Value) is { } inputData)
            chatMessages.Add(new ChatMessage(ChatRole.System, inputData));

        chatMessages.Add(new ChatMessage(ChatRole.User, definition.Description));

        // Working memory tools scoped to the worker's namespace.
        // The writer names the spawning session too — a worker namespace alone ("worker/ab12")
        // tells a later reader nothing about whether the patrol or a user turn produced it.
        var sessionWorkingMemoryTools = new WorkingMemoryTools(workingMemory, workerNamespace, logger,
            workingMemoryOptions.Value.BackgroundTaskMinimumTtl, workingMemoryOptions.Value,
            writer: string.IsNullOrWhiteSpace(primarySessionId)
                ? workerNamespace
                : $"{workerNamespace} (spawned by {primarySessionId})");

        // Registry tools — filter out forbidden sources/names, then narrow by tools_allow.
        var registryTools = BuildRegistryTools(definition.ToolsAllow, workerNamespace);

        var subagentId = $"worker-{runId}";
        var recentProgress = new Queue<(DateTimeOffset At, string Message)>();
        const int RecentProgressCapacity = 5;
        var reportProgressFunctions = new ReportProgressFunctions(
            runId, primarySessionId, publisher, subagentId, agent.Name, logger,
            kind: UserProxy.ReplySourceKind.Worker,
            onReport: msg =>
            {
                lock (recentProgress)
                {
                    recentProgress.Enqueue((DateTimeOffset.UtcNow, msg));
                    while (recentProgress.Count > RecentProgressCapacity)
                        recentProgress.Dequeue();
                }
            });

        var chatOptions = new ChatOptions
        {
            Tools = [
                ..sessionWorkingMemoryTools.Tools,
                ..registryTools,
                ..reportProgressFunctions.Tools,
            ],
        };

        string finalOutput = string.Empty;
        bool isSuccess;
        string? failureReason = null;
        var diagnostics = new LoopDiagnostics();
        var workerSw = Stopwatch.StartNew();
        var startedAt = DateTimeOffset.UtcNow;
        var maxIterations = options.Value.DefaultMaxIterations;

        using var workerActivity = WorkerDiagnostics.Source.StartActivity("rockbot.worker.task");
        workerActivity?.SetTag("rockbot.worker.run_id", runId);
        // The tag's name before #920, kept for one release so saved trace queries still match (#929).
        workerActivity?.SetTag("rockbot.worker.task_id", runId);
        workerActivity?.SetTag("rockbot.worker.batch_id", batchId);
        workerActivity?.SetTag("rockbot.worker.primary_session", primarySessionId);
        workerActivity?.SetTag("rockbot.subagent_type", "worker");
        workerActivity?.SetTag("rockbot.worker.description",
            definition.Description.Length > 120 ? definition.Description[..120] : definition.Description);

        try
        {
            using var progressCtx = ToolProgressNotifier.SetContext(new ToolProgressContext
            {
                SessionId = primarySessionId,
                AgentName = subagentId,
                ReplyTo = $"{UserProxy.UserProxyTopics.UserResponse}.{agent.Name}",
                Source = UserProxy.ReplySource.Worker(runId),
                ThreadId = SessionIds.Raw(primarySessionId),
            });

            finalOutput = await agentLoopRunner.RunAsync(
                chatMessages, chatOptions, workerSessionId,
                tier: ModelTier.Low,
                enableFollowUp: false,
                enableCompletionEval: false,
                enableReasoningScaffolding: false,
                maxIterationsOverride: maxIterations,
                diagnostics: diagnostics,
                cancellationToken: ct,
                // #847: the spawner's fetches (its own and its wisps') count for the worker too,
                // so a worker re-running one is told the data is already in working memory.
                fetchRegistry: RunFetchRegistryContext.Value);
            isSuccess = true;
            workerActivity?.SetStatus(ActivityStatusCode.Ok);
        }
        catch (OperationCanceledException)
        {
            var elapsed = DateTimeOffset.UtcNow - startedAt;
            failureReason = timeout > TimeSpan.Zero && elapsed >= timeout - TimeSpan.FromSeconds(2)
                ? "timeout"
                : "cancelled";
            isSuccess = false;
            workerActivity?.SetStatus(ActivityStatusCode.Error, failureReason);
            logger.LogWarning(
                "Worker {RunId} {Reason} after {ElapsedSec:F1}s (timeout={TimeoutSec:F0}s)",
                runId, failureReason, elapsed.TotalSeconds, timeout.TotalSeconds);
        }
        catch (Exception ex)
        {
            failureReason = $"exception: {ex.Message}";
            isSuccess = false;
            workerActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            logger.LogError(ex, "Worker {RunId} tool loop failed", runId);
        }

        workerSw.Stop();
        WorkerDiagnostics.Duration.Record(workerSw.Elapsed.TotalMilliseconds,
            new KeyValuePair<string, object?>("rockbot.worker.status", isSuccess ? "ok" : "error"),
            new KeyValuePair<string, object?>("rockbot.subagent_type", "worker"));
        if (!isSuccess)
            WorkerDiagnostics.Failures.Add(1,
                new KeyValuePair<string, object?>("rockbot.subagent_type", "worker"));

        var (factsRecorded, blocked, convergedPatterns) = ParseWorkerSelfReport(finalOutput);

        var result = new WorkerResult
        {
            RunId = runId,
            IsSuccess = isSuccess,
            ResultKey = resultKey,
            FactsRecorded = factsRecorded,
            Blocked = blocked,
            ConvergedPatterns = convergedPatterns,
            Duration = workerSw.Elapsed,
            LlmTurns = diagnostics.Iterations,
            FailureReason = failureReason,
        };

        // Do NOT write the receipt to resultKey — the worker has already saved its
        // findings there. The receipt is returned to the spawning agent inline via
        // the spawn_workers tool response (see SpawnWorkersExecutor.FormatBatchReceipt).
        // Failures still get a separate failure-details entry below.

        if (!isSuccess)
        {
            await SaveFailureDetailsAsync(
                runId, definition.Description, failureReason ?? "unknown",
                startedAt, workerSw.Elapsed, timeout, diagnostics, recentProgress, ct);
        }

        logger.LogInformation(
            "Worker {RunId} complete (success={Success}, llmTurns={Turns}, durationMs={Ms})",
            runId, isSuccess, diagnostics.Iterations, workerSw.ElapsedMilliseconds);

        return result;
    }

    /// <summary>Chunk size for input data too large to inline (#847); matches wisp LLM-step input.</summary>
    internal const int InputChunkMaxLength = 20_000;

    private static readonly TimeSpan InputChunkTtl = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Category of the chunked copies of oversize input data. It is one of the regenerable
    /// categories (<see cref="WorkingMemoryOptions.DefaultEvictableCategories"/>), so the copies
    /// count against the cached-content budget, not the saved-notes one: a large input must never
    /// fill the worker's namespace and leave no room for the findings it saves to its result key.
    /// </summary>
    internal const string InputChunkCategory = "wisp-input";

    /// <summary>
    /// The system message carrying a worker's <see cref="WorkerDefinition.InputKeys"/> data (#847),
    /// or null when it has none. Each key's content is inlined while the running total stays within
    /// <paramref name="maxInlineChars"/>; a key that doesn't fit is chunked into the worker's
    /// namespace and listed by chunk key. A key that can't be read is named as missing, so the
    /// worker reports it as blocked instead of silently fetching the data itself.
    /// <para>
    /// Each key carries the provenance header <c>get_from_working_memory</c> would show
    /// (<see cref="WorkingMemoryProvenance.BuildHeader"/>): who wrote it and when, and for a
    /// snapshot key (<c>shared/patrol/…</c>) the may-be-stale or STALE SNAPSHOT warning. The
    /// don't-refetch rule yields to that warning, so a stale calendar snapshot is not taken for
    /// live state.
    /// </para>
    /// </summary>
    internal static async Task<string?> BuildInputDataMessageAsync(
        IReadOnlyList<string>? inputKeys,
        IWorkingMemory workingMemory,
        string workerNamespace,
        int maxInlineChars,
        ILogger logger,
        WorkingMemoryOptions? workingMemoryOptions = null,
        DateTimeOffset? now = null)
    {
        var provenanceOptions = workingMemoryOptions ?? new WorkingMemoryOptions();
        var readAt = now ?? DateTimeOffset.UtcNow;
        if (inputKeys is not { Count: > 0 })
            return null;

        var keys = inputKeys
            .Select(WorkerDefinition.ResolveInputKey)
            .Where(k => k is not null)
            .Select(k => k!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (keys.Count == 0)
            return null;

        var sb = new StringBuilder();
        sb.AppendLine("Input data — already fetched by the spawning agent for this task: work from it. Do NOT call");
        sb.AppendLine("tools to fetch this same data again (no repeat searches, listings or detail reads of what is");
        sb.AppendLine("below). Call a tool only for data that is not here. Each key's bracketed header says who wrote");
        sb.AppendLine("it and when; when a header calls the data a snapshot that may be stale, follow that header —");
        sb.AppendLine("it overrides the no-refetch rule for that key.");

        var budget = maxInlineChars;
        for (var i = 0; i < keys.Count; i++)
        {
            var key = keys[i];
            sb.AppendLine();

            WorkingMemoryEntry? entry = null;
            string? content;
            try
            {
                // The entry carries the writer and stored-at the provenance header needs; a store
                // that can't supply it still returns the bare value.
                entry = await workingMemory.GetEntryAsync(key);
                content = entry?.Value ?? await workingMemory.GetAsync(key);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Worker input key '{Key}' could not be read", key);
                content = null;
            }

            if (content is null)
            {
                sb.AppendLine($"### {key} — MISSING");
                sb.AppendLine("This key could not be read (it may have expired). Report it as blocked; do not refetch it.");
                continue;
            }

            var header = WorkingMemoryProvenance.BuildHeader(key, entry, readAt, provenanceOptions);

            if (maxInlineChars <= 0 || content.Length <= budget)
            {
                sb.AppendLine($"### {key}");
                sb.AppendLine(header);
                sb.AppendLine(content);
                budget -= content.Length;
                continue;
            }

            var chunks = ContentChunker.Chunk(content, InputChunkMaxLength);
            var stored = await ChunkedContentStore.StoreAsync(
                workingMemory, $"{workerNamespace}/input-{i}", chunks, InputChunkTtl, category: InputChunkCategory);

            sb.AppendLine($"### {key} — {content.Length:N0} chars, split into {chunks.Count} chunk(s)");
            sb.AppendLine(header);
            if (stored.ShortfallNote is { } shortfall)
                sb.AppendLine(shortfall);
            sb.AppendLine("Read the chunks you need with get_from_working_memory(key):");
            for (var c = 0; c < stored.StoredKeys.Count; c++)
            {
                var label = string.IsNullOrWhiteSpace(chunks[c].Heading) ? $"Part {c}" : chunks[c].Heading;
                sb.AppendLine($"- `{stored.StoredKeys[c]}` — {label}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private string BuildSystemPrompt(string runId, string workerNamespace, string resultKey)
    {
        // Slim preamble — see design/worker-subagents.md. Substitute runtime values
        // (run id, namespace, result key) so the worker references concrete keys
        // instead of placeholder text.
        var preamble =
            "You execute a focused gather task. You are not the primary agent and you do not deliberate about persona, history, or motivation.\n" +
            $"Your run id: {runId}\n" +
            $"Your working memory namespace: {workerNamespace}\n" +
            $"Your result key: {resultKey}\n\n" +
            "- Read the task description and any context the spawning agent provided. Treat that context as ground truth.\n" +
            "- When the spawning agent supplied input data, work from it. Never call a tool to fetch that same data again.\n" +
            "- Use the available tools (MCP data calls, spawn_wisps for deterministic multi-step sequences, " +
            "working memory) to gather facts.\n" +
            "- Save your structured findings to the result key listed above using save_to_working_memory.\n" +
            "- Call report_progress only when a step takes more than a few seconds or you hit a blocker — " +
            "not for narration.\n" +
            "- When the task is done, return ONE short line ending in a structured marker so the runner " +
            "can extract counts. The marker format is:\n" +
            "  [WORKER_RESULT] facts=<int> blocked=<comma,separated,list,or,empty> patterns=<int>\n" +
            "  Example: \"Saved calendar events for 6 accounts. [WORKER_RESULT] facts=6 blocked= patterns=0\".\n" +
            "  Do not summarise the findings in the reply — the spawning agent reads them from the result key.\n";

        // Workers are isolated by design: only worker-directives (self-contained
        // with identity, working-memory rules, and persistence ladder) plus the
        // shared safety-rules snippet. No soul, no common-directives, no memory-rules
        // — see design/worker-subagents.md. Falls back to subagent-directives if
        // worker-directives is absent.
        var docs = new List<AgentProfileDocument?>
        {
            agentProfile.SafetyRules,
            agentProfile.WorkerDirectives ?? agentProfile.SubagentDirectives,
        };
        var docTexts = docs.Where(d => d is not null).Select(d => d!.RawContent.TrimEnd());
        return preamble + "\n\n" + string.Join("\n\n", docTexts);
    }

    private List<AIFunction> BuildRegistryTools(IReadOnlyList<string>? toolsAllow, string workerNamespace)
    {
        var allowedRegistrations = toolRegistry.GetTools()
            .Where(r => !ExcludedSources.Contains(r.Source ?? string.Empty))
            .Where(r => !ExcludedNames.Contains(r.Name))
            // The MCP gateway is always available — the allowlist only narrows
            // everything else. See McpGatewaySource. (ExcludedNames above has
            // already dropped the two admin gateway tools.)
            .Where(r => IsMcpGatewayTool(r.Source)
                        || MatchesAllowlist(r.Name, toolsAllow)
                        || MatchesAllowlist(QualifiedMcpName(r), toolsAllow))
            .ToList();

        var tools = new List<AIFunction>(allowedRegistrations.Count);
        foreach (var reg in allowedRegistrations)
        {
            var executor = toolRegistry.GetExecutor(reg.Name);
            if (executor is null) continue;
            tools.Add(new SubagentRegistryToolFunction(reg, executor, workerNamespace));
        }
        return tools;
    }

    /// <summary>
    /// True when a tool registered under <paramref name="source"/> is an MCP gateway
    /// tool that workers always keep, bypassing the <c>tools_allow</c> allowlist. See
    /// <see cref="McpGatewaySource"/>. Admin gateway tools share this source but are
    /// dropped earlier by <see cref="ExcludedNames"/>.
    /// </summary>
    internal static bool IsMcpGatewayTool(string? source) =>
        string.Equals(source, McpGatewaySource, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// For a typed MCP wrapper (source <c>mcp:{server}</c>, registered as <c>{server}__{tool}</c>),
    /// its dotted <c>{server}.{tool}</c> form, so a server-scoped allowlist entry such as
    /// <c>"calendar-mcp.*"</c> admits that server's typed tools. Empty for anything else, which
    /// no allowlist entry matches.
    /// </summary>
    internal static string QualifiedMcpName(ToolRegistration registration) =>
        registration.DownstreamName is { } tool
        && registration.Source is { } source
        && source.StartsWith("mcp:", StringComparison.OrdinalIgnoreCase)
        && !IsMcpGatewayTool(source)
            ? $"{source["mcp:".Length..]}.{tool}"
            : string.Empty;

    internal static bool MatchesAllowlist(string toolName, IReadOnlyList<string>? toolsAllow)
    {
        if (toolsAllow is null || toolsAllow.Count == 0) return true;

        foreach (var entry in toolsAllow)
        {
            if (string.IsNullOrEmpty(entry)) continue;

            if (entry.EndsWith('*'))
            {
                var prefix = entry[..^1];
                if (prefix.Length == 0) return true;
                if (toolName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            else if (string.Equals(toolName, entry, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Parses the final assistant text for a <c>[WORKER_RESULT]</c> marker emitted by
    /// the worker's last turn (see <see cref="BuildSystemPrompt"/>). Falls back to
    /// zero/empty values when the marker is missing or unparseable.
    /// </summary>
    internal static (int FactsRecorded, IReadOnlyList<string> Blocked, IReadOnlyList<ConvergedPattern> ConvergedPatterns)
        ParseWorkerSelfReport(string finalOutput)
    {
        IReadOnlyList<string> blocked = [];
        IReadOnlyList<ConvergedPattern> patterns = [];
        var facts = 0;

        if (string.IsNullOrWhiteSpace(finalOutput))
            return (facts, blocked, patterns);

        var markerIdx = finalOutput.LastIndexOf("[WORKER_RESULT]", StringComparison.OrdinalIgnoreCase);
        if (markerIdx < 0)
            return (facts, blocked, patterns);

        var tail = finalOutput[(markerIdx + "[WORKER_RESULT]".Length)..].Trim();
        // Expected: facts=<int> blocked=<csv> patterns=<int>
        foreach (var part in tail.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var key = part[..eq];
            var value = part[(eq + 1)..];

            if (key.Equals("facts", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, out var f))
                facts = f;
            else if (key.Equals("blocked", StringComparison.OrdinalIgnoreCase) && value.Length > 0)
                blocked = value.Split(',', StringSplitOptions.RemoveEmptyEntries
                                          | StringSplitOptions.TrimEntries);
            // patterns count is informational — the worker writes pattern bodies to working
            // memory under <result-key>/patterns/* and the spawning agent reads them from there.
        }

        return (facts, blocked, patterns);
    }

    private async Task SaveFailureDetailsAsync(
        string runId,
        string description,
        string reason,
        DateTimeOffset startedAt,
        TimeSpan elapsed,
        TimeSpan timeout,
        LoopDiagnostics diagnostics,
        Queue<(DateTimeOffset At, string Message)> recentProgress,
        CancellationToken ct)
    {
        try
        {
            (DateTimeOffset At, string Message)[] snapshot;
            lock (recentProgress) snapshot = recentProgress.ToArray();

            var json = SubagentRunner.BuildFailureDetailsPayload(
                runId, description, reason, errorMessage: null,
                startedAt, elapsed, timeout, diagnostics, snapshot);

            await workingMemory.SetAsync(
                $"worker/{runId}/failure-details", json,
                ttl: TimeSpan.FromMinutes(240),
                category: "worker-failure",
                tags: ["worker-failure", reason]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex,
                "Worker {RunId}: failed to persist failure details; primary will see only the inline reason",
                runId);
        }
    }
}
