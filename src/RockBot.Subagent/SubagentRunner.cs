using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RockBot.Host;
using RockBot.Llm;
using RockBot.Memory;
using RockBot.Messaging;
using RockBot.Skills;
using RockBot.Tools;
using RockBot.UserProxy;

namespace RockBot.Subagent;

/// <summary>
/// Executes a single subagent run: builds focused context, runs the LLM tool loop,
/// publishes progress via report_progress tool, and publishes final result.
/// Resolved per-task from a DI scope.
/// </summary>
internal sealed class SubagentRunner(
    AgentLoopRunner agentLoopRunner,
    AgentContextBuilder agentContextBuilder,
    ILlmClient llmClient,
    ILlmTierSelector tierSelector,
    TieredChatClientRegistry registry,
    IWorkingMemory workingMemory,
    MemoryTools memoryTools,
    ISkillStore skillStore,
    IToolRegistry toolRegistry,
    ToolGuideTools toolGuideTools,
    IMessagePublisher publisher,
    AgentIdentity agent,
    TierRoutingLogger tierRoutingLogger,
    AgentProfile agentProfile,
    SessionClientCapabilityStore clientCapabilityStore,
    IOptions<WorkingMemoryOptions> workingMemoryOptions,
    ILogger<SubagentRunner> logger,
    ISkillResourceUsageStore? skillResourceUsageStore = null,
    IEnumerable<ISessionA2AAwaiter>? a2aAwaiters = null,
    IMcpSkillSurface? mcpSkillSurface = null,
    IMcpToolDirectory? mcpToolDirectory = null,
    IEnumerable<ISessionEndListener>? sessionEndListeners = null,
    ISessionWorkRegistry? sessionWorkRegistry = null,
    IOptions<SubagentOptions>? subagentOptions = null,
    TrailingOfferStripper? offerStripper = null,
    TierRoutingRefiner? tierRefiner = null,
    IScheduledTaskStore? scheduledTaskStore = null,
    ScheduledTaskRunCosts? runCosts = null,
    ToolEffectClassifier? toolEffects = null)
{
    /// <summary>
    /// The completion-evaluator triggers a subagent's own loop runs on (#686): claims of work it
    /// must back with tool calls before the result is relayed. The other triggers stay off, so an
    /// unfinished-looking subagent is not pushed to do work its task did not include.
    /// </summary>
    internal static readonly IReadOnlySet<CompletionEvalTrigger> SelfCheckTriggers =
        new HashSet<CompletionEvalTrigger>
        {
            CompletionEvalTrigger.SideEffect,
            CompletionEvalTrigger.BareClaim,
            CompletionEvalTrigger.ClaimedChange,
        };

    /// <summary>
    /// The subagent's tier. Keyword score, then the decision model on a near-tie. #846: a scheduled
    /// task's subagent is not promoted to High on a near-tie (only the keyword score can send it
    /// there), and the task's <see cref="ScheduledTask.MaxTier"/> ceiling, when set, caps it.
    /// </summary>
    internal async Task<TierClassification> ClassifyAsync(string description, string primarySessionId, CancellationToken ct)
    {
        var classification = tierSelector.Classify(description, new TierRoutingContext(Origin: "subagent"));
        var taskName = WellKnownSessions.ScheduledTaskName(primarySessionId);

        if (tierRefiner is not null)
            classification = await tierRefiner.RefineAsync(description, "subagent", classification, ct,
                promotionCeiling: taskName is null ? ModelTier.High : ModelTier.Balanced);

        if (taskName is null)
            return classification;

        var task = scheduledTaskStore is null ? null : await scheduledTaskStore.GetAsync(taskName);
        if (task?.Cap(classification.Tier) is { } capped && capped != classification.Tier)
        {
            logger.LogInformation(
                "Subagent of scheduled task '{Task}' capped at {MaxTier} (routed {Tier}): {Reason}",
                taskName, capped, classification.Tier, task.MaxTierReason);
            classification = classification with
            {
                Tier = capped, IntrinsicTier = capped, Rule = TierRoutingRules.TaskCeiling,
            };
        }

        runCosts?.NoteTier(taskName, classification.Tier);
        return classification;
    }

    public async Task<SubagentRunOutcome> RunAsync(
        string runId,
        string subagentSessionId,
        string description,
        string? context,
        string primarySessionId,
        string? batchId,
        bool consolidate,
        int? maxIterations,
        TimeSpan timeout,
        CancellationToken ct,
        // #666: the user message that led to the spawn; passed through to the result so the
        // primary's synthesis turn is checked against it.
        string? originatingUserRequest = null,
        // #665: spawn_subagent inputs, resolved at spawn; inlined ahead of other prior work.
        IReadOnlyList<SubagentInput>? inputs = null,
        // #685: the consequential-action scope captured at spawn (already marked as a subagent's).
        // Null leaves RunAsync to inherit whatever scope flows in, or none.
        ActionGateScope? actionGate = null,
        // #715: when the subagent was spawned; null uses the run's own start time.
        DateTimeOffset? spawnedAt = null)
    {
        var classification = await ClassifyAsync(description, primarySessionId, ct);
        var tier = classification.Tier;
        logger.LogInformation(
            "Subagent {RunId} starting (session {SessionId}) tier={Tier} (score={Score:F3}, rule={Rule})",
            runId, subagentSessionId, tier, classification.ComplexityScore, classification.Rule);

        var subagentNamespace = $"subagent/{runId}";
        var whiteboardCategory = $"subagent-whiteboards/{runId}";

        // Dynamic preamble — includes runtime values (namespace, working memory keys).
        var preamble =
            "You are a subagent executing a specific background task. Execute the task directly " +
            "using your tools — do not design frameworks or plan methodology. " +
            "Start calling the required tools immediately. " +
            "Call ReportProgress after each significant step so the user stays informed. " +
            "When you know a set of calls before you make them (a fixed sequence, the same call " +
            "for each item of a list, several independent fetches), send them as one spawn_wisps " +
            "call rather than calling the tools one at a time. Wisps don't consume your " +
            "iteration budget and run concurrently. Use Direct mode steps with the correct " +
            "gateway and put tool arguments in the \"params\" field. " +
            "To ask another agent a single question, invoke_agent returns its answer directly. " +
            "For more than one agent call, or an agent call that is one step of a sequence, use a " +
            "wisp with A2A steps (for_each or a parallel group for several). " +
            "When a wisp you wrote succeeds and the task could come up again, save it with " +
            "promote_skill_asset before you finish. " +
            $"For large outputs (reports, document lists, structured data): use save_to_working_memory " +
            $"to store them (set ttl_minutes to 240 or more). Your working memory namespace is " +
            $"'{subagentNamespace}' and the primary agent can retrieve them using " +
            $"search_working_memory(namespace: '{subagentNamespace}') or " +
            $"get_from_working_memory('{subagentNamespace}/your-key'). " +
            $"For long-term memory entries the primary agent should read after you complete, use " +
            $"the category '{whiteboardCategory}' when calling save_memory. This is a long-term " +
            $"memory CATEGORY (passed to save_memory's category parameter), NOT a working-memory " +
            $"key — do not use it as a key with save_to_working_memory. Substitute the literal " +
            $"value above; never write the placeholder text {{run_id}} into a category or key. " +
            "Your final message must summarise what was done and list each key you saved " +
            "so the primary agent knows where to find the detailed data. " +
            "Do not return an empty or vague final response.";

        // Build subagent system prompt from profile documents:
        //   preamble → soul → safety-rules → common-directives → subagent-directives → memory-rules → style
        // Safety rules are the shared prompt-injection guardrail (also injected to workers).
        // Common directives carry cross-rung behavioral rules (search, resolve references, etc.).
        // Subagent directives add subagent-specific rules (whiteboard category, spawn scope,
        // pattern-review walk). Falls back to primary directives if no subagent-specific file exists.
        var profileDocs = new[] {
            agentProfile.Soul,
            agentProfile.SafetyRules,
            agentProfile.CommonDirectives,
            agentProfile.SubagentDirectives ?? agentProfile.Directives,
            agentProfile.MemoryRules,
            agentProfile.Style,
        }.Where(d => d is not null).Select(d => d!.RawContent.TrimEnd());
        var systemPrompt = preamble + "\n\n" + string.Join("\n\n", profileDocs);

        // Use AgentContextBuilder for the full context: system prompt, datetime, rules,
        // model guardrails, long-term memory recall, skill/service hints, working memory.
        // The subagent session has no conversation history, so that section is a no-op.
        //
        // primarySessionId is the WM namespace (e.g. "session/blazor-session") for user
        // sessions; the capability stash is keyed by raw session id (e.g. "blazor-session").
        // Strip the "session/" prefix to match — for non-user origins (subagent/wisp) the
        // lookup naturally misses and returns None.
        const string SessionPrefix = "session/";
        var primaryRawSessionId = primarySessionId.StartsWith(SessionPrefix, StringComparison.OrdinalIgnoreCase)
            ? primarySessionId[SessionPrefix.Length..]
            : primarySessionId;
        var chatMessages = await agentContextBuilder.BuildAsync(
            subagentSessionId, description, ct,
            workingMemoryNamespace: subagentNamespace,
            systemPromptOverride: systemPrompt,
            clientCapabilities: clientCapabilityStore.Get(primaryRawSessionId));

        if (!string.IsNullOrEmpty(context))
            chatMessages.Add(new ChatMessage(ChatRole.System, $"Context: {context}"));

        // #665: what earlier subagents in this conversation produced, the files it wrote, the user's
        // request, and the inputs the primary named — so this task builds on prior research even
        // when the primary did not pass it along.
        var lineage = BuildLineage(description, context, primarySessionId, originatingUserRequest, inputs);
        if (lineage is not null)
        {
            chatMessages.Add(new ChatMessage(ChatRole.System, lineage).Tag(ContextCategory.Lineage));
            logger.LogInformation(
                "Subagent {RunId}: injected prior-work lineage ({Chars} chars, {Inputs} input(s))",
                runId, lineage.Length, inputs?.Count ?? 0);
        }

        chatMessages.Add(new ChatMessage(ChatRole.User, description));

        // Long-term memory tools (search_memory, save_memory, etc.)
        // MemoryTools is a singleton — safe to use directly.

        // Skill tools (get_skill, list_skills, save_skill, promote_skill_asset). Subagents
        // get promote_skill_asset, as the primary agent and scheduled tasks do — they
        // perform the exploratory tool-call discovery whose result is worth capturing
        // as a typed asset.
        var skillTools = new SkillTools(skillStore, llmClient, logger, subagentSessionId,
            enablePromote: true, resourceUsageStore: skillResourceUsageStore,
            mcpSkillSurface: mcpSkillSurface, mcpToolDirectory: mcpToolDirectory);

        // Working memory tools scoped to this subagent's namespace. The TTL floor keeps
        // findings alive until the primary reads them after batch consolidation.
        var sessionWorkingMemoryTools = new WorkingMemoryTools(workingMemory, subagentNamespace, logger,
            workingMemoryOptions.Value.BackgroundTaskMinimumTtl, workingMemoryOptions.Value);

        // Registry tools — include MCP data tools and web/script tools.
        // Excluded:
        //   "subagent"           — no spawning nested subagents
        //   "scheduling"         — no creating new scheduled tasks
        //   register_agent / unregister_agent / refresh_agent_card — the agent directory is
        //                          the primary's to change
        //   mcp_register_server / mcp_unregister_server — infrastructure-only; subagents
        //                          must not reconfigure the MCP bridge
        // Allowed from source "mcp:management":
        //   mcp_invoke_tool, mcp_list_services, mcp_get_service_details — subagents need
        //   these to call MCP servers (calendar, email, openrouter, etc.)
        // Allowed from source "a2a" (#916): invoke_agent, list_known_agents, get_agent_details.
        //   inlineAgentResults makes invoke_agent wait for the agent and return its answer as
        //   the tool result, as it does inside a wisp; there is no later turn of the subagent's
        //   own for a dispatched answer to arrive in.
        // ToolProfiles.Subagent encodes these rules so the surface is drift-tested.
        var registryTools = BuildRegistryTools(toolRegistry, subagentNamespace);

        // report_progress tool — baked with runId and primarySessionId.
        // The onReport callback feeds a rolling buffer used to populate the
        // failure-details working-memory entry when the subagent fails or is cancelled.
        var subagentId = $"subagent-{runId}";
        var recentProgress = new System.Collections.Generic.Queue<(DateTimeOffset At, string Message)>();
        const int RecentProgressCapacity = 5;
        var reportProgressFunctions = new ReportProgressFunctions(
            runId, primarySessionId, publisher, subagentId, agent.Name, logger,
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
                ..memoryTools.Tools,
                ..sessionWorkingMemoryTools.Tools,
                ..skillTools.Tools,
                ..toolGuideTools.Tools,
                ..registryTools,
                ..reportProgressFunctions.Tools
            ]
        };

        // Estimate post-injection context size for telemetry
        var postInjectionTokenEstimate = chatMessages.Sum(m => (m.Text?.Length ?? 0) / 4 + 1);

        string finalOutput;
        bool isSuccess;
        string? error = null;
        string? failureReason = null;
        var diagnostics = new LoopDiagnostics();
        var subagentSw = System.Diagnostics.Stopwatch.StartNew();
        var startedAt = DateTimeOffset.UtcNow;

        using var subagentActivity = SubagentDiagnostics.Source.StartActivity("rockbot.subagent.task");
        subagentActivity?.SetTag("rockbot.subagent.run_id", runId);
        // The tag's name before #920, kept for one release so saved trace queries still match (#929).
        subagentActivity?.SetTag("rockbot.subagent.task_id", runId);
        subagentActivity?.SetTag("rockbot.subagent.primary_session", primarySessionId);
        subagentActivity?.SetTag("rockbot.llm.tier", tier.ToString());
        subagentActivity?.SetTag("rockbot.subagent.description",
            description.Length > 120 ? description[..120] : description);

        try
        {
            using var progressCtx = ToolProgressNotifier.SetContext(new ToolProgressContext
            {
                SessionId = primarySessionId,
                AgentName = $"subagent-{runId}",
                ReplyTo = $"{UserProxy.UserProxyTopics.UserResponse}.{agent.Name}",
                Source = UserProxy.ReplySource.Subagent(runId),
                ThreadId = primaryRawSessionId,
            });

            // #686: the subagent checks its own claims of work before they are relayed. It is a
            // narrow check, not the full gate: it runs only when the subagent changed something,
            // opened with "Done."-style claims, or claims a change no call made. A subagent once
            // reported seven events "created and verified" when one create had succeeded.
            //
            // #916: the run's own bookkeeping (completion check, wisp nudge, fetch registry) reads
            // this scope to know that agent calls here return inline; the tools also opt in
            // themselves (BuildRegistryTools).
            using var inlineAgentCalls = A2AInlineResultContext.Begin();
            finalOutput = await agentLoopRunner.RunAsync(
                chatMessages, chatOptions, subagentSessionId,
                tier: tier, enableFollowUp: false, enableCompletionEval: true,
                maxIterationsOverride: maxIterations,
                diagnostics: diagnostics,
                cancellationToken: ct,
                actionGate: actionGate,
                completionEvalTriggers: SelfCheckTriggers,
                wispNudge: true);
            finalOutput = await (offerStripper ?? new TrailingOfferStripper()).StripAsync(finalOutput, ct);
            isSuccess = true;
            subagentActivity?.SetStatus(ActivityStatusCode.Ok);
        }
        catch (OperationCanceledException)
        {
            // Distinguish timeout (CTS fired at deadline) from explicit cancel
            // (manager called CancelAsync before the deadline). We compare elapsed
            // time against the configured timeout — if we're at or past the
            // deadline the trigger was the timer, otherwise it was an external call.
            var elapsedAtCancel = DateTimeOffset.UtcNow - startedAt;
            failureReason = timeout > TimeSpan.Zero && elapsedAtCancel >= timeout - TimeSpan.FromSeconds(2)
                ? "timeout"
                : "cancelled";
            logger.LogWarning(
                "Subagent {RunId} {Reason} after {ElapsedSec:F1}s (timeout={TimeoutSec:F0}s)",
                runId, failureReason, elapsedAtCancel.TotalSeconds, timeout.TotalSeconds);
            finalOutput = failureReason == "timeout"
                ? $"Subagent timed out after {timeout.TotalMinutes:0.#} minutes. " +
                  $"Failure diagnostics in working memory at 'subagent/{runId}/failure-details'."
                : $"Subagent was cancelled before completing. " +
                  $"Failure diagnostics in working memory at 'subagent/{runId}/failure-details'.";
            isSuccess = false;
            error = failureReason == "timeout"
                ? $"Timed out after {timeout.TotalMinutes:0.#} minutes"
                : "Cancelled by request";
            subagentActivity?.SetStatus(ActivityStatusCode.Error, failureReason);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Subagent {RunId} tool loop failed", runId);
            failureReason = "exception";
            finalOutput = $"Subagent failed: {ex.Message}. " +
                          $"Failure diagnostics in working memory at 'subagent/{runId}/failure-details'.";
            isSuccess = false;
            error = ex.Message;
            subagentActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
        }

        // On any non-success path, write a structured failure-details entry to working
        // memory so the primary agent can answer "why did it fail" without having to
        // re-investigate from logs. Lives under the same subagent/{runId}/ namespace
        // as the rest of the subagent's outputs so the SubagentResultHandler's existing
        // whiteboard-hint flow surfaces it automatically.
        if (!isSuccess)
        {
            await SaveFailureDetailsAsync(
                runId, description, failureReason ?? "unknown",
                error, startedAt, subagentSw.Elapsed, timeout,
                diagnostics, recentProgress, ct);
        }

        // Wait for any outstanding work the subagent started to reach a terminal state before
        // publishing the subagent result (each awaiter covers one kind of work). The wait uses
        // the subagent's overall CancellationToken so a subagent timeout/cancel doesn't get
        // stretched waiting on remote work.
        //
        // Background MCP tasks land their results under subagent/{runId}/mcp-task/.
        //
        // A2A: agent calls made in a subagent, directly or in a wisp, return their answer inline
        // (#912, #916), so the A2A awaiter normally finds nothing here. It stays as a safety net:
        // a dispatched-but-unanswered task would otherwise have its late answer dropped by
        // A2ATaskResultHandler once this session has exited.
        foreach (var awaiter in a2aAwaiters ?? [])
        {
            try
            {
                var awaited = await awaiter.WaitForSessionAsync(subagentNamespace, ct);
                if (awaited > 0)
                {
                    logger.LogInformation(
                        "Subagent {RunId} awaited {Count} outstanding task(s) ({Kind}) before publishing result",
                        runId, awaited, awaiter.GetType().Name);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex,
                    "Subagent {RunId} {Kind} await threw — continuing to publish anyway", runId, awaiter.GetType().Name);
            }
        }

        // The run is over and its session with it. Anything it left open there — an MCP question
        // handed back to it and never answered — is released now rather than left waiting.
        foreach (var listener in sessionEndListeners ?? [])
        {
            try
            {
                await listener.OnSessionEndedAsync(subagentNamespace, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Subagent {RunId}: a session-end listener failed", runId);
            }
        }

        subagentSw.Stop();

        SubagentDiagnostics.Duration.Record(subagentSw.Elapsed.TotalMilliseconds,
            new KeyValuePair<string, object?>("rockbot.subagent.status", isSuccess ? "ok" : "error"));
        if (!isSuccess)
            SubagentDiagnostics.Failures.Add(1);

        _ = tierRoutingLogger.AppendAsync(new TierRoutingEntry
        {
            Timestamp = DateTimeOffset.UtcNow,
            PromptPreview = description.Length > 150 ? description[..150] : description,
            Tier = classification.Tier,
            Context = "subagent",
            ComplexityScore = classification.ComplexityScore,
            MatchedHighKeywords = classification.MatchedHighKeywords,
            MatchedLowKeywords = classification.MatchedLowKeywords,
            // #846: without these every subagent entry read routingRule: null, whatever decided it.
            RoutingRule = classification.Rule,
            Refinement = classification.Refinement,
            EscalatedTier = diagnostics.EscalatedTier,
            EscalationReason = diagnostics.EscalationReason,
            ParentSessionId = primarySessionId,
            PostInjectionTokenEstimate = postInjectionTokenEstimate,
            ModelId = diagnostics.ModelId ?? registry.GetModelId(classification.Tier),
            InputTokens = diagnostics.InputTokens > 0 ? diagnostics.InputTokens : null,
            CachedInputTokens = diagnostics.CachedInputTokens > 0 ? diagnostics.CachedInputTokens : null,
            OutputTokens = diagnostics.OutputTokens > 0 ? diagnostics.OutputTokens : null,
            ToolCallCount = diagnostics.ToolCalls > 0 ? diagnostics.ToolCalls : null,
            LatencyMs = subagentSw.ElapsedMilliseconds,
        });

        // #683: the calls this run made travel with the result. The primary's synthesis turn only
        // reads the saved output, so its completion check needs them to see the writes and uploads
        // the relayed report describes.
        var ledgerCalls = diagnostics.ToolCallLedger?.Snapshot();

        // Publish result
        var result = new SubagentResultMessage
        {
            RunId = runId,
            SubagentSessionId = subagentSessionId,
            PrimarySessionId = primarySessionId,
            Output = finalOutput,
            IsSuccess = isSuccess,
            Error = error,
            Timestamp = DateTimeOffset.UtcNow,
            BatchId = batchId,
            Consolidate = consolidate,
            OriginatingUserRequest = originatingUserRequest,
            SpawnedAt = spawnedAt ?? startedAt,
            Description = description,
            ToolCalls = ledgerCalls is null ? null : CompletionEvalTriggers.SummarizeForRelay(ledgerCalls, effects: toolEffects),
            ToolCallCount = ledgerCalls?.Count,
            // #685: the synthesis turn relaying this result runs under the same gate.
            RunOrigin = actionGate is null ? null : ActionGateScope.LogName(actionGate.Origin),
            UserAskedFor = actionGate?.UserAskedFor is { } askedFor ? CompletionEvalTriggers.LogName(askedFor) : null,
        };

        var envelope = result.ToEnvelope<SubagentResultMessage>(source: subagentId);
        await publisher.PublishAsync($"{SubagentTopics.Result}.{agent.Name}", envelope, CancellationToken.None);

        logger.LogInformation("Subagent {RunId} published result (success={Success})", runId, isSuccess);
        return new SubagentRunOutcome(isSuccess, failureReason, error);
    }

    /// <summary>
    /// The registry tools a subagent gets: those <see cref="ToolProfiles.Subagent"/> admits, bound to
    /// the subagent's session and set to return agent answers inline (#916).
    /// </summary>
    internal static AIFunction[] BuildRegistryTools(IToolRegistry toolRegistry, string subagentNamespace) =>
        toolRegistry.GetTools()
            .Where(ToolProfiles.Subagent.Matches)
            .Select(r => (AIFunction)new SubagentRegistryToolFunction(
                r, toolRegistry.GetExecutor(r.Name)!, subagentNamespace, inlineAgentResults: true))
            .ToArray();

    /// <summary>
    /// The prior-work block for this subagent (#665), or null when there is none. Never throws:
    /// lineage is an aid, and a failure building it must not stop the task.
    /// </summary>
    private string? BuildLineage(
        string description, string? context, string primarySessionId,
        string? originatingUserRequest, IReadOnlyList<SubagentInput>? inputs)
    {
        try
        {
            var snapshot = sessionWorkRegistry?.GetSnapshot(primarySessionId)
                ?? SessionWorkSnapshot.Empty(SessionWorkRegistry.NormalizeSessionId(primarySessionId));
            var budget = (subagentOptions?.Value ?? new SubagentOptions()).LineageInlineBudgetChars;
            return SubagentLineage.Build(
                snapshot, description, context, originatingUserRequest, inputs ?? [],
                budget, DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not build prior-work lineage for a subagent of {Session}", primarySessionId);
            return null;
        }
    }

    /// <summary>
    /// Persists a structured failure-details payload to working memory under
    /// <c>subagent/{runId}/failure-details</c>. The primary agent reads this entry
    /// (surfaced automatically by SubagentResultHandler's whiteboard hint) to answer
    /// "why did the subagent fail" without having to dig through pod logs.
    /// </summary>
    private async Task SaveFailureDetailsAsync(
        string runId,
        string description,
        string reason,
        string? errorMessage,
        DateTimeOffset startedAt,
        TimeSpan elapsed,
        TimeSpan timeout,
        LoopDiagnostics diagnostics,
        Queue<(DateTimeOffset At, string Message)> recentProgress,
        CancellationToken ct)
    {
        try
        {
            (DateTimeOffset At, string Message)[] progressSnapshot;
            lock (recentProgress)
                progressSnapshot = recentProgress.ToArray();

            var json = BuildFailureDetailsPayload(
                runId, description, reason, errorMessage,
                startedAt, elapsed, timeout, diagnostics, progressSnapshot);

            // TTL 240 minutes matches the convention subagents use for their other
            // long-lived outputs so the primary can refer back across follow-ups.
            await workingMemory.SetAsync(
                $"subagent/{runId}/failure-details",
                json,
                TimeSpan.FromMinutes(240),
                category: "subagent-failure",
                tags: ["subagent-failure", reason]);

            logger.LogInformation(
                "Subagent {RunId} failure details saved to working memory (reason={Reason}, lastTool={Tool})",
                runId, reason, diagnostics.LastToolName ?? "(none)");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Failure-detail persistence is best-effort — never block the result publish.
            logger.LogWarning(ex,
                "Failed to persist failure details for subagent {RunId}; primary agent will see only the inline reason",
                runId);
        }
    }

    /// <summary>
    /// Builds the JSON payload that <see cref="SaveFailureDetailsAsync"/> writes to
    /// working memory. Exposed as <c>internal static</c> so unit tests can exercise
    /// the payload shape without instantiating the full SubagentRunner DI graph.
    /// </summary>
    internal static string BuildFailureDetailsPayload(
        string runId,
        string description,
        string reason,
        string? errorMessage,
        DateTimeOffset startedAt,
        TimeSpan elapsed,
        TimeSpan timeout,
        LoopDiagnostics diagnostics,
        IReadOnlyList<(DateTimeOffset At, string Message)> recentProgress)
    {
        var payload = new
        {
            runId,
            reason,
            description = description.Length > 500 ? description[..500] + "…" : description,
            error = errorMessage,
            startedAt = startedAt.ToString("O"),
            elapsedSeconds = Math.Round(elapsed.TotalSeconds, 1),
            timeoutMinutes = timeout.TotalMinutes > 0 ? Math.Round(timeout.TotalMinutes, 1) : (double?)null,
            iterations = diagnostics.Iterations,
            toolCalls = diagnostics.ToolCalls,
            lastAssistantText = diagnostics.LastAssistantText,
            lastTool = diagnostics.LastToolName is null ? null : new
            {
                name = diagnostics.LastToolName,
                arguments = diagnostics.LastToolArguments,
                status = diagnostics.LastToolStatus,
                result = diagnostics.LastToolResult,
                startedAt = diagnostics.LastToolStartedAt?.ToString("O"),
                completedAt = diagnostics.LastToolCompletedAt?.ToString("O"),
            },
            recentProgress = recentProgress.Select(p => new
            {
                at = p.At.ToString("O"),
                message = p.Message
            }).ToArray(),
        };

        return JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        });
    }
}
