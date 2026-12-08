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
/// Handles subagent result messages on the primary agent side.
/// Uses a two-phase approach: Phase 1 records the result immediately,
/// Phase 2 runs consolidated synthesis only when all sibling results are in.
/// </summary>
internal sealed class SubagentResultHandler(
    AgentLoopRunner agentLoopRunner,
    AgentContextBuilder agentContextBuilder,
    ILlmClient llmClient,
    IMessagePublisher publisher,
    AgentIdentity agent,
    IWorkingMemory workingMemory,
    MemoryTools memoryTools,
    ISkillStore skillStore,
    IToolRegistry toolRegistry,
    RulesTools rulesTools,
    ToolGuideTools toolGuideTools,
    IConversationMemory conversationMemory,
    SubagentResultGate gate,
    ISubagentManager subagentManager,
    ISessionTracker sessionTracker,
    SessionOriginStore originStore,
    ILogger<SubagentResultHandler> logger,
    IMcpSkillSurface? mcpSkillSurface = null,
    SessionTierHistory? tierHistory = null,
    ISessionWorkRegistry? sessionWorkRegistry = null,
    IOptions<AgentHostOptions>? hostOptions = null,
    IncompleteReplyCheck? incompleteCheck = null,
    ResultArchive? resultArchive = null,
    ScheduledTaskRunCosts? runCosts = null,
    IScheduledTaskStore? scheduledTaskStore = null) : IMessageHandler<SubagentResultMessage>
{
    public async Task HandleAsync(SubagentResultMessage message, MessageHandlerContext context)
    {
        var ct = context.CancellationToken;

        // RunId is not `required` (#920: an older sender writes only taskId), so the compiler no
        // longer stops a sender that leaves it out. Without one the result would land under
        // "subagent//…" and every such result would look like the same run to the batch gate.
        if (string.IsNullOrWhiteSpace(message.RunId))
        {
            logger.LogError(
                "Subagent result for primary session {SessionId} has no run id (session {SubagentSessionId}); dead-lettering it",
                message.PrimarySessionId, message.SubagentSessionId);
            context.Result = MessageResult.DeadLetter;
            return;
        }

        logger.LogInformation(
            "Subagent result for run {RunId} in primary session {SessionId}: success={Success}, output={OutputLen} chars, batchId={BatchId}, consolidate={Consolidate}",
            message.RunId, message.PrimarySessionId, message.IsSuccess, message.Output.Length,
            message.BatchId, message.Consolidate);

        if (string.IsNullOrWhiteSpace(message.Output))
            logger.LogWarning("Subagent {RunId} returned empty output — primary agent will have nothing to relay", message.RunId);

        // PrimarySessionId is the full WM session namespace (e.g. "session/blazor-session"),
        // as populated by SpawnSubagentExecutor from the RegistryToolFunction's sessionId parameter.
        // Derive the raw session ID by stripping the prefix so conversation memory, context builder,
        // and skill tools all use the same key as UserMessageHandler.
        var sessionNamespace = message.PrimarySessionId;
        const string SessionPrefix = "session/";
        var rawSessionId = sessionNamespace.StartsWith(SessionPrefix, StringComparison.OrdinalIgnoreCase)
            ? sessionNamespace[SessionPrefix.Length..]
            : sessionNamespace;

        // A subagent result coming back into the thread means the thread carries delegated
        // work: the user's next follow-ups inherit at least Balanced (#663). Balanced, not the
        // subagent's own tier — a High research brief should not push every reply to High.
        tierHistory?.Record(rawSessionId, $"subagent:{message.RunId}", ModelTier.Balanced);

        // ── Phase 1: immediate per-result work (every result) ──────────────────

        var safeOutput = message.IsSuccess
                         && await (incompleteCheck ?? new IncompleteReplyCheck()).IsIncompleteAsync(message.Output, ct)
            ? message.Output.TrimEnd(':').TrimEnd() +
              " — but the task ran out of steps before completing this action. No data was saved to shared memory."
            : message.Output;

        // Publish completion bubble to UI (non-final)
        try
        {
            var completionContent = message.IsSuccess
                ? safeOutput
                : $"Task failed: {message.Error}\n\n{message.Output}";
            var completionReply = new AgentReply
            {
                Source = UserProxy.ReplySource.Subagent(message.RunId),
                Content = completionContent,
                SessionId = rawSessionId,
                AgentName = $"subagent-{message.RunId}",
                IsFinal = false,
                IsCompletion = true,
                Origin = originStore.Get(rawSessionId)
            };
            var completionEnvelope = completionReply.ToEnvelope<AgentReply>(
                source: $"subagent-{message.RunId}");
            await publisher.PublishAsync($"{UserProxyTopics.UserResponse}.{agent.Name}", completionEnvelope, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to publish completion bubble for subagent {RunId}", message.RunId);
        }

        // Build whiteboard hint for this result
        var subagentPrefix = $"subagent/{message.RunId}/";
        var whiteboardEntries = await ListOutputsAsync(subagentPrefix);

        var whiteboardHint = whiteboardEntries.Count > 0
            ? $" The subagent stored {whiteboardEntries.Count} output(s) in working memory under namespace '{subagentPrefix.TrimEnd('/')}'. " +
              $"Keys: {string.Join(", ", whiteboardEntries.Select(e => $"'{e.Key}'"))}. " +
              "Retrieve and present them to the user using get_from_working_memory with the full key."
            : string.Empty;

        // #670: once relayed, this result replays in history shortened to its start and end. Keep
        // the full text in working memory so a later turn can still read it. Saved after the
        // whiteboard hint is built, so the synthesis isn't told to fetch what it already has inline.
        var relayCap = hostOptions?.Value.RelayedSubagentTurnMaxChars ?? new AgentHostOptions().RelayedSubagentTurnMaxChars;
        if (relayCap > 0 && safeOutput.Length > relayCap)
        {
            try
            {
                await workingMemory.SetAsync(
                    HistoryCompaction.SubagentOutputKey(message.RunId), safeOutput,
                    ttl: TimeSpan.FromHours(24), category: "subagent-output");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Failed to keep the full output of subagent {RunId} in working memory", message.RunId);
            }
        }

        // #665: record the result in the conversation's work registry, so the next subagent this
        // conversation spawns starts with it (and the primary's context names its keys).
        try
        {
            sessionWorkRegistry?.RecordSubagentResult(sessionNamespace, SubagentWorkResult.Create(
                message.RunId,
                message.Description ?? "(task description not recorded)",
                safeOutput,
                whiteboardEntries.Select(e => e.Key),
                message.IsSuccess,
                message.Timestamp));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to record subagent {RunId} in the session work registry", message.RunId);
        }

        // Add synthetic user turn to conversation memory.
        // On the failure path, explicitly point the primary at the structured
        // failure-details working-memory entry SubagentRunner writes — otherwise
        // the primary only has the terse Error/Output strings and cannot answer
        // "why did it fail?" without spawning another investigation subagent.
        string syntheticUserTurn;
        if (message.IsSuccess)
        {
            syntheticUserTurn = $"[Subagent run {message.RunId} completed]: {safeOutput}{whiteboardHint}";
        }
        else
        {
            var failureKey = $"subagent/{message.RunId}/failure-details";
            var hasFailureDetails = whiteboardEntries.Any(e =>
                string.Equals(e.Key, failureKey, StringComparison.OrdinalIgnoreCase));
            var failurePointer = hasFailureDetails
                ? $" Structured failure diagnostics are in working memory at '{failureKey}' " +
                  $"(reason, last tool call, last assistant message, recent progress notes, " +
                  $"elapsed time). Retrieve with get_from_working_memory('{failureKey}') " +
                  $"before answering any question about why the subagent failed."
                : string.Empty;
            syntheticUserTurn =
                $"[Subagent run {message.RunId} failed with error: {message.Error}]: " +
                $"{message.Output}{failurePointer}{whiteboardHint}";
        }

        await conversationMemory.AddTurnAsync(
            rawSessionId,
            new ConversationTurn("user", syntheticUserTurn, DateTimeOffset.UtcNow)
            {
                AgentName = $"subagent-{message.RunId}",
                // #809: so a reloaded history shows it as the subagent's, anchored to its request.
                Source = new ConversationTurnSource(UserProxy.ReplySourceKind.Subagent, message.RunId),
                Origin = originStore.Get(rawSessionId).ToTurnOrigin(),
            },
            ct);

        // ── Gate: accumulate and decide who synthesizes ─────────────────────────

        var batchedResults = await gate.AccumulateAsync(message, subagentManager, ct);

        if (batchedResults is null)
        {
            // Another handler invocation will perform consolidated synthesis
            logger.LogInformation(
                "Subagent result {RunId} deferred to batch consolidation winner", message.RunId);
            return;
        }

        // ── Phase 2: consolidated synthesis (winner only) ───────────────────────

        logger.LogInformation(
            "Running consolidated synthesis for {Count} result(s) in session {SessionId}",
            batchedResults.Count, rawSessionId);

        // For multi-result batches, collect whiteboard hints for ALL results
        // and add a final synthetic turn requesting consolidation
        if (batchedResults.Count > 1)
        {
            var allHints = new List<string>();
            foreach (var r in batchedResults.Where(r => r.RunId != message.RunId))
            {
                var prefix = $"subagent/{r.RunId}/";
                var entries = await ListOutputsAsync(prefix);
                if (entries.Count > 0)
                {
                    allHints.Add(
                        $"Subagent {r.RunId} stored {entries.Count} output(s) under '{prefix.TrimEnd('/')}': " +
                        string.Join(", ", entries.Select(e => $"'{e.Key}'")));
                }
            }

            var consolidationNote = allHints.Count > 0
                ? " " + string.Join(" ", allHints)
                : string.Empty;

            var consolidationTurn =
                $"[All {batchedResults.Count} subagent runs completed. " +
                $"Synthesize the results above into a single unified response.]{consolidationNote}";

            await conversationMemory.AddTurnAsync(
                rawSessionId,
                new ConversationTurn("system", consolidationTurn, DateTimeOffset.UtcNow),
                ct);
        }

        var chatMessages = await agentContextBuilder.BuildAsync(
            rawSessionId,
            batchedResults.Count > 1
                ? $"[Consolidating {batchedResults.Count} subagent results]"
                : syntheticUserTurn,
            ct);

        // Detect whether the user has already sent a new message and moved on.
        if (sessionTracker.HasActiveUserLoop(rawSessionId))
        {
            logger.LogInformation(
                "User has an active message loop for session {BaseSessionId} — adding background-work framing to synthesis",
                rawSessionId);

            chatMessages.Add(new ChatMessage(ChatRole.System,
                "IMPORTANT: The user has sent a new message and moved on to a different topic while this " +
                "background task was running. Frame your response as a brief follow-up delivering results " +
                "from earlier background work — e.g. 'Circling back on the earlier [topic] research…' " +
                "Keep it concise and do not address or repeat anything related to the user's current question."));
        }

        var sessionWorkingMemoryTools = new WorkingMemoryTools(workingMemory, sessionNamespace, logger);
        var sessionSkillTools = new SkillTools(skillStore, llmClient, logger, rawSessionId,
            mcpSkillSurface: mcpSkillSurface);
        var registryTools = toolRegistry.GetTools()
            .Select(r => (AIFunction)new SubagentRegistryToolFunction(
                r, toolRegistry.GetExecutor(r.Name)!, sessionNamespace))
            .ToArray();

        var chatOptions = new ChatOptions
        {
            Tools = [..memoryTools.Tools, ..sessionWorkingMemoryTools.Tools, ..sessionSkillTools.Tools,
                     ..rulesTools.Tools, ..toolGuideTools.Tools, ..registryTools]
        };

        // #715: what the user has said since the spawn amends the request the results are judged by.
        var laterUserMessages = await ReadLaterUserMessagesAsync(rawSessionId, batchedResults, ct);

        try
        {
            using var progressCtx = ToolProgressNotifier.SetContext(new ToolProgressContext
            {
                SessionId = rawSessionId,
                AgentName = agent.Name,
                ReplyTo = $"{UserProxyTopics.UserResponse}.{agent.Name}"
            });

            // #666: the synthesis is always checked by the completion evaluator, against the
            // user request that led to the spawn — not just the subagent's self-report.
            var finalContent = await agentLoopRunner.RunAsync(
                chatMessages, chatOptions, rawSessionId,
                enableFollowUp: false, cancellationToken: ct,
                subagentSynthesis: true,
                originatingUserRequest: CombineOriginatingRequests(batchedResults),
                // #683: what each relayed subagent actually did, so the check doesn't read an honest
                // relay of its writes and uploads as an unsupported claim.
                relayedWork: BuildRelayedWork(batchedResults, sessionWorkRegistry, sessionNamespace),
                // #685: the relay runs under the gate the subagent ran under — an information-only
                // request doesn't become an instruction because a subagent reported back.
                actionGate: ActionGateScope.FromRelayedResults(batchedResults),
                // #670: the primary's own tool surface, rare families included only once loaded.
                deferRareTools: true,
                laterUserMessages: laterUserMessages);


            // The synthesis is the consolidated answer bubble. The parent loop already
            // emitted its own final reply (with the original user correlationId) before
            // spawning subagents, so this synthesis arrives as an unsolicited final
            // reply and renders as a separate chat bubble in the UI — the user sees
            // the parent's "I'll delegate…" announcement followed by this consolidated
            // answer once all subagents complete.
            var reply = await PublishFinalReplyAsync(rawSessionId, finalContent, ct);

            await ArchiveSynthesisAsync(rawSessionId, reply, batchedResults, ct);
        }
        // An HTTP timeout surfaces as TaskCanceledException without ct being cancelled. Treat it
        // like any other synthesis failure: rethrowing dead-letters the message and the user
        // gets nothing at all.
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex,
                "Failed to handle subagent result consolidation for session {SessionId} — emitting degraded reply",
                rawSessionId);

            await PublishDegradedReplyAsync(rawSessionId, batchedResults, ex, ct);
        }
        // Note: subagent working memory entries ("subagent/{runId}/...") are intentionally NOT
        // deleted here. They persist until their TTL expires so the primary agent can reference
        // them across multiple follow-up turns.
    }

    /// <summary>
    /// A subagent's outputs under <paramref name="prefix"/>. What its resource watches delivered is
    /// for the run itself, not output to present to the user: a watch's notices quote the user's
    /// own instructions for it (#854).
    /// </summary>
    private async Task<List<WorkingMemoryEntry>> ListOutputsAsync(string prefix) =>
        Outputs(await workingMemory.ListAsync(prefix));

    /// <summary>The entries of a subagent's namespace that are its outputs; see <see cref="ListOutputsAsync"/>.</summary>
    internal static List<WorkingMemoryEntry> Outputs(IEnumerable<WorkingMemoryEntry> entries) =>
        [.. entries.Where(e => !WorkingMemoryCategories.IsWatchDelivery(e.Category))];

    /// <summary>
    /// Synthesis LLM call failed (e.g. all providers 503'd). The per-subagent outputs are still
    /// in working memory and conversation memory — stitch them into a plain reply so the user
    /// receives the work that did succeed instead of silent failure.
    /// </summary>
    private async Task PublishDegradedReplyAsync(
        string rawSessionId,
        IReadOnlyList<SubagentResultMessage> batchedResults,
        Exception synthesisError,
        CancellationToken ct)
    {
        try
        {
            var content = BuildDegradedReplyContent(batchedResults, synthesisError);

            var reply = await PublishFinalReplyAsync(rawSessionId, content, ct);

            // The stitched per-subagent outputs are still the work's result.
            await ArchiveSynthesisAsync(rawSessionId, reply, batchedResults, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex,
                "Degraded subagent consolidation reply also failed for session {SessionId}",
                rawSessionId);
        }
    }

    /// <summary>
    /// Publishes the consolidated (or degraded) answer as the batch's final reply and stores it.
    /// The work's own session keeps a copy as its assistant turn. A scheduled task's reply also goes
    /// into the broadcast session it is addressed to, so a reloaded history still has it.
    /// </summary>
    private async Task<AgentReply> PublishFinalReplyAsync(string rawSessionId, string content, CancellationToken ct)
    {
        var taskName = WellKnownSessions.ScheduledTaskName(rawSessionId);
        var isSystemTask = taskName is not null && await IsSystemTaskAsync(taskName);

        var reply = BuildFinalReply(
            rawSessionId, content, agent.Name, originStore.Get(rawSessionId), isSystemTask, DateTimeOffset.UtcNow);

        await conversationMemory.AddTurnAsync(rawSessionId, AssistantTurn(reply), ct);
        reply = await conversationMemory.RecordBroadcastReplyAsync(reply, logger, ct);

        var envelope = reply.ToEnvelope<AgentReply>(source: agent.Name);
        await publisher.PublishAsync($"{UserProxyTopics.UserResponse}.{agent.Name}", envelope, ct);
        return reply;
    }

    /// <summary>
    /// The final reply a synthesis publishes. Most go back to the session that spawned the work. A
    /// scheduled task's run session (<c>patrol/{task}</c>) belongs to no conversation, and no client
    /// shows it. So a task that delegated replies in the session it would have replied in without
    /// delegating: <see cref="WellKnownSessions.Scheduled"/>, or
    /// <see cref="WellKnownSessions.ScheduledSystem"/> for a system task. Its source and origin also
    /// match that direct reply's (<c>ScheduledTaskHandler</c>).
    /// </summary>
    internal static AgentReply BuildFinalReply(
        string rawSessionId, string content, string agentName, ReplyOrigin? sessionOrigin,
        bool isSystemTask, DateTimeOffset now)
    {
        var reply = new AgentReply
        {
            Source = UserProxy.ReplySource.Primary,
            Content = content,
            SessionId = rawSessionId,
            AgentName = agentName,
            IsFinal = true,
            Origin = sessionOrigin,
            MessageId = ConversationTurn.NewId(),
        };

        if (WellKnownSessions.ScheduledTaskName(rawSessionId) is not { } taskName)
            return reply;

        var deliverySessionId = isSystemTask ? WellKnownSessions.ScheduledSystem : WellKnownSessions.Scheduled;
        return reply with
        {
            Source = UserProxy.ReplySource.Scheduled,
            SessionId = deliverySessionId,
            Origin = new ReplyOrigin(
                Channel: "scheduled",
                PromptSummary: taskName,
                StartedAt: now,
                SessionId: deliverySessionId),
        };
    }

    /// <summary>Whether the scheduled task is a system task. Unknown, or no store: it's the user's.</summary>
    private async Task<bool> IsSystemTaskAsync(string taskName)
    {
        if (scheduledTaskStore is null)
            return false;
        try
        {
            return (await scheduledTaskStore.GetAsync(taskName))?.IsSystemTask == true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not look up scheduled task '{TaskName}'; replying as a user task", taskName);
            return false;
        }
    }

    /// <summary>The stored copy of a reply, sharing its id, origin and source (#809).</summary>
    private static ConversationTurn AssistantTurn(AgentReply reply) =>
        new ConversationTurn("assistant", reply.Content, DateTimeOffset.UtcNow) { AgentName = reply.AgentName }.Matching(reply);

    /// <summary>
    /// #418: keeps the consolidated result after conversation history expires. A scheduled task
    /// that delegated (a <c>patrol/</c> session) is saved as that task's report, under its name,
    /// so the store keeps only its latest runs; otherwise the label is the user request(s) behind
    /// the spawn. The session's origin prompt is only a fallback: it is the session's first
    /// prompt, not necessarily this work's.
    /// </summary>
    /// <remarks>
    /// #846: for a scheduled task this is where its delegated run ends — the synthesis has run, so
    /// every request of the run is in the ledger. An unusually expensive run says so in its saved copy.
    /// </remarks>
    private async Task ArchiveSynthesisAsync(
        string rawSessionId, AgentReply reply, IReadOnlyList<SubagentResultMessage> batchedResults,
        CancellationToken ct)
    {
        var costCheck = runCosts is not null && WellKnownSessions.ScheduledTaskName(rawSessionId) is { } taskName
            ? await runCosts.EndRunAsync(taskName, ScheduledRunOutcome.Replied, reply.Content, ct)
            : null;

        if (resultArchive is null)
            return;

        var (source, label) = ArchiveSourceAndLabel(rawSessionId, batchedResults, reply.Origin);
        await resultArchive.ArchiveAsync(
            source, label, costCheck?.Annotate(reply.Content) ?? reply.Content, reply.AgentName, rawSessionId, ct);
    }

    /// <summary>How a consolidated result is saved: see <see cref="ArchiveSynthesisAsync"/>.</summary>
    internal static (string Source, string? Label) ArchiveSourceAndLabel(
        string rawSessionId, IReadOnlyList<SubagentResultMessage> batchedResults, ReplyOrigin? origin) =>
        rawSessionId.StartsWith(WellKnownSessions.ScheduledTaskPrefix, StringComparison.Ordinal)
            ? (SavedResponseSources.Scheduled, rawSessionId[WellKnownSessions.ScheduledTaskPrefix.Length..])
            : (SavedResponseSources.Subagent, CombineOriginatingRequests(batchedResults) ?? origin?.PromptSummary);

    /// <summary>
    /// The user request(s) behind a batch of results, for the synthesis turn's completion check
    /// (#666). Siblings spawned from one turn share a request, so duplicates collapse; distinct
    /// requests are listed in arrival order. Null when no result carries one (e.g. results from
    /// an older build, or a spawn made outside a user turn).
    /// </summary>
    internal static string? CombineOriginatingRequests(IReadOnlyList<SubagentResultMessage> results)
    {
        var distinct = results
            .Select(r => r.OriginatingUserRequest?.Trim())
            .Where(r => !string.IsNullOrEmpty(r))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return distinct.Count switch
        {
            0 => null,
            1 => distinct[0],
            _ => string.Join("\n\n", distinct.Select((r, i) => $"({i + 1}) {r}")),
        };
    }

    /// <summary>
    /// The user's own messages in <paramref name="turns"/> sent after the earliest spawn in the batch
    /// (#715), oldest first, at most <see cref="CompletionEvalTriggers.RecentUserMessageCount"/>. A
    /// correction sent while a subagent ran ("no, I meant my personal calendar") amends the request
    /// the subagent was spawned for. Synthetic user-role turns (subagent and A2A reports, bridge
    /// notices) carry an agent name and are skipped. The turn that led to a spawn is recorded
    /// before its loop runs, so the time filter alone leaves it out; a later message with the
    /// same text is kept, since repeating the original request can undo a correction. Empty when
    /// no result records its spawn time.
    /// </summary>
    internal static IReadOnlyList<string> LaterUserMessages(
        IReadOnlyList<ConversationTurn> turns, IReadOnlyList<SubagentResultMessage> results)
    {
        var spawns = results.Where(r => r.SpawnedAt is not null).Select(r => r.SpawnedAt!.Value).ToList();
        if (spawns.Count == 0)
            return [];
        var earliestSpawn = spawns.Min();

        var later = turns
            .Where(t => string.Equals(t.Role, "user", StringComparison.OrdinalIgnoreCase)
                        && t.AgentName is null
                        && t.Timestamp > earliestSpawn
                        && !string.IsNullOrWhiteSpace(t.Content))
            .OrderBy(t => t.Timestamp)
            .Select(t => t.Content.Trim())
            .ToList();

        return later.Count > CompletionEvalTriggers.RecentUserMessageCount
            ? later[^CompletionEvalTriggers.RecentUserMessageCount..]
            : later;
    }

    /// <summary><see cref="LaterUserMessages"/> for the session. Never throws — the messages are an aid.</summary>
    private async Task<IReadOnlyList<string>> ReadLaterUserMessagesAsync(
        string rawSessionId, IReadOnlyList<SubagentResultMessage> results, CancellationToken ct)
    {
        if (!results.Any(r => r.SpawnedAt is not null))
            return [];
        try
        {
            var turns = await conversationMemory.GetTurnsAsync(rawSessionId, ct);
            var later = LaterUserMessages(turns, results);
            if (later.Count > 0)
                logger.LogInformation(
                    "Synthesis for session {SessionId}: {Count} user message(s) arrived after the spawn; judged as amending the request",
                    rawSessionId, later.Count);
            return later;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to read later user messages for session {SessionId}", rawSessionId);
            return [];
        }
    }

    /// <summary>
    /// The work of each subagent in a batch, for the synthesis turn's completion check (#683): the
    /// tool calls its result carries, plus the files and uploads the session work registry recorded
    /// for its session and the wisps and workers it ran. Never throws — the evidence is an aid.
    /// </summary>
    internal static IReadOnlyList<RelayedSubagentWork> BuildRelayedWork(
        IReadOnlyList<SubagentResultMessage> results, ISessionWorkRegistry? registry, string primarySessionId)
    {
        IReadOnlyList<SessionArtifact> artifacts = [];
        try
        {
            if (registry is not null)
                artifacts = registry.GetSnapshot(primarySessionId).Artifacts;
        }
        catch
        {
            // Best-effort: the tool calls on the results are the main evidence.
        }

        return results.Select(r => new RelayedSubagentWork(
            r.RunId,
            r.ToolCalls,
            r.ToolCallCount,
            ArtifactsWrittenBy(r, artifacts, registry))).ToList();
    }

    private static IReadOnlyList<string> ArtifactsWrittenBy(
        SubagentResultMessage result, IReadOnlyList<SessionArtifact> artifacts, ISessionWorkRegistry? registry)
    {
        if (registry is null || artifacts.Count == 0) return [];
        try
        {
            return artifacts
                .Where(a => registry.IsSessionWithin(a.LastWriterSessionId, result.SubagentSessionId))
                .Select(a => a.IsRemoteOnly
                    ? $"uploaded to {a.RemoteTarget ?? a.Path} (by {a.LastTool})"
                    : a.RemoteTarget is { Length: > 0 } remote
                        ? $"{a.Path} (last change by {a.LastTool}; uploaded to {remote})"
                        : $"{a.Path} (last change by {a.LastTool})")
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    internal static string BuildDegradedReplyContent(
        IReadOnlyList<SubagentResultMessage> batchedResults,
        Exception synthesisError)
    {
        var successCount = batchedResults.Count(r => r.IsSuccess);
        var failCount = batchedResults.Count - successCount;

        var sb = new System.Text.StringBuilder();
        sb.AppendLine(
            $"I couldn't synthesize a unified summary — the synthesis step itself failed ({synthesisError.Message.Trim()}). " +
            $"Here are the raw subagent results ({successCount} succeeded, {failCount} failed):");
        sb.AppendLine();

        foreach (var r in batchedResults)
        {
            sb.AppendLine($"### Subagent {r.RunId} — {(r.IsSuccess ? "succeeded" : "failed")}");
            if (!r.IsSuccess && !string.IsNullOrWhiteSpace(r.Error))
                sb.AppendLine($"_Error: {r.Error}_");
            sb.AppendLine();
            sb.AppendLine(string.IsNullOrWhiteSpace(r.Output) ? "_(no output)_" : r.Output);
            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }
}
