using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RockBot.Llm;
using RockBot.Memory;
using RockBot.Skills;
using RockBot.UserProxy;

namespace RockBot.Host;

/// <summary>
/// Builds the LLM chat message context (system prompt, history, memories, skills, working memory)
/// for a given session and user turn. Shared by UserMessageHandler, ScheduledTaskHandler, and SubagentRunner.
/// </summary>
// CS9113: <c>clock</c> is unread since datetime injection moved to AgentLoopRunner.EnsureDateTimeContext
// (see the note in BuildAsync). The parameter is kept because this is a public constructor on a shipped
// package; dropping it would be a source- and binary-breaking change for downstream consumers.
#pragma warning disable CS9113
public sealed class AgentContextBuilder(
    ProfileHolder profileHolder,
    AgentIdentity agent,
    ISystemPromptBuilder promptBuilder,
    IRulesStore rulesStore,
    ModelBehavior modelBehavior,
    IConversationMemory conversationMemory,
    ILongTermMemory longTermMemory,
    InjectedMemoryTracker injectedMemoryTracker,
    IWorkingMemory workingMemory,
    ISkillStore skillStore,
    SkillIndexTracker skillIndexTracker,
    SkillRecallTracker skillRecallTracker,
    AgentClock clock,
    IEnumerable<IServiceSearchIndex> serviceSearchIndexProviders,
    IEnumerable<IKnowledgeGraph> knowledgeGraphProviders,
    IOptions<KnowledgeGraphOptions> knowledgeGraphOptions,
    IEnumerable<IEmbeddingGenerator<string, Embedding<float>>> embeddingGenerators,
    ILogger<AgentContextBuilder> logger,
    ICapabilityClaimVerifier? capabilityClaimVerifier = null,
    IToolCallLog? toolCallLog = null,
    IOptions<AgentHostOptions>? agentHostOptions = null,
    IOptions<WorkingMemoryOptions>? workingMemoryOptions = null,
    ISessionWorkRegistry? sessionWorkRegistry = null,
    SkillRecallPicker? skillRecallPicker = null,
    ISavedResponseStore? savedResponseStore = null)
#pragma warning restore CS9113
{
    /// <summary>Picks which recalled skill gets its full body (rank-1 without a decision model).</summary>
    private readonly SkillRecallPicker _skillRecallPicker = skillRecallPicker ?? new SkillRecallPicker();

    /// <summary>Host options, defaulted when not supplied so existing callers and tests are unaffected.</summary>
    private readonly AgentHostOptions _hostOptions = agentHostOptions?.Value ?? new AgentHostOptions();

    /// <summary>Working memory options (snapshot prefixes), defaulted like <see cref="_hostOptions"/>.</summary>
    private readonly WorkingMemoryOptions _workingMemoryOptions = workingMemoryOptions?.Value ?? new WorkingMemoryOptions();

    /// <summary>How many recent turns are replayed into the LLM context; see
    /// <see cref="AgentHostOptions.MaxLlmContextTurns"/>.</summary>
    private int MaxLlmContextTurns => _hostOptions.MaxLlmContextTurns;

    private readonly IServiceSearchIndex? _serviceSearchIndex = serviceSearchIndexProviders.FirstOrDefault();
    private readonly IKnowledgeGraph? _knowledgeGraph = knowledgeGraphProviders.FirstOrDefault();
    private readonly KnowledgeGraphOptions _graphOptions = knowledgeGraphOptions.Value;
    private readonly IEmbeddingGenerator<string, Embedding<float>>? _embeddingGenerator = embeddingGenerators.FirstOrDefault();

    /// <summary>
    /// Forgets which skills, the skill index and which memories have been injected for
    /// <paramref name="sessionId"/>. Call it when that session's context starts empty again
    /// (each fire of a scheduled task, which reuses its <c>patrol/{name}</c> session id):
    /// otherwise anything injected on an earlier run is suppressed, though the model no longer
    /// has it in context (#909).
    /// </summary>
    public void ResetInjectionState(string sessionId)
    {
        skillIndexTracker.Clear(sessionId);
        skillRecallTracker.Clear(sessionId);
        injectedMemoryTracker.Clear(sessionId);
    }

    /// <summary>
    /// The auto-recall text for <paramref name="skill"/>. A code-owned tool guide carries the
    /// lessons of its companion skill (#699), unless the companion was already injected earlier in
    /// the session. Returns the companion's name when its lessons were appended; the companion is
    /// then marked recalled so it isn't injected again on its own, and callers drop it from the
    /// current <paramref name="batch"/>.
    /// </summary>
    private async Task<(string Text, string? Companion)> WrapRecalledSkillAsync(
        Skill skill, string sessionId, IReadOnlyCollection<Skill> batch)
    {
        var text = SkillRecallFraming.Wrap(skill);
        if (!skill.CodeOwned)
            return (text, null);

        var companion = CodeOwnedSkills.CompanionName(skill.Name);
        var inBatch = batch.Any(s => s.Name.Equals(companion, StringComparison.OrdinalIgnoreCase));
        if (!inBatch && !skillRecallTracker.TryMarkAsRecalled(sessionId, companion))
            return (text, null);

        try
        {
            var lessons = await CodeOwnedSkills.LessonsBlockAsync(skillStore, skill.Name, markUsed: false);
            if (lessons is null)
                return (text, null);

            logger.LogInformation(
                "Appended companion {Companion} to recalled tool guide {Guide} for session {SessionId}",
                companion, skill.Name, sessionId);
            return (text + "\n\n" + lessons, companion);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Loading the lessons for tool guide {Guide} failed", skill.Name);
            return (text, null);
        }
    }

    /// <summary>
    /// Injects the skills <paramref name="roots"/> require (#910) as full bodies after them, on top
    /// of the one-body recall pick, skipping bodies already in <paramref name="chatMessages"/>. Each
    /// is marked recalled for the session, so it isn't listed again as a summary or see-also name.
    /// A required name matching no skill is logged and reported to the model. Returns the names
    /// injected.
    /// </summary>
    private async Task<IReadOnlyList<string>> AppendRequiredSkillsAsync(
        IReadOnlyCollection<Skill> roots, string sessionId, List<ChatMessage> chatMessages)
    {
        if (roots.Count == 0 || roots.All(r => SkillRequires.Clean(r.Requires).Count == 0))
            return [];

        try
        {
            var inContext = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var message in chatMessages)
            {
                if (AgentLoopRunner.TryExtractLoadedSkillName(message, out var name))
                    inContext.Add(name);
            }

            var expansion = await SkillRequires.ExpandAsync(skillStore, roots, inContext);
            var now = DateTimeOffset.UtcNow;
            foreach (var required in expansion.Skills)
            {
                chatMessages.Add(new ChatMessage(ChatRole.System, RequiredSkillFraming.Wrap(required))
                    .Tag(ContextCategory.SkillBody));
                skillRecallTracker.TryMarkAsRecalled(sessionId, required.Skill.Name);
                await skillStore.TouchLastUsedAsync(required.Skill.Name, now);
            }

            if (expansion.Missing.Count > 0)
            {
                chatMessages.Add(new ChatMessage(ChatRole.System, SkillRequires.MissingNote(expansion.Missing))
                    .Tag(ContextCategory.SkillSummaries));
                foreach (var m in expansion.Missing)
                {
                    logger.LogWarning("Skill {Owner} requires {Missing}, which does not exist (session {SessionId})",
                        m.RequiredBy, m.Name, sessionId);
                }
            }

            if (expansion.Skills.Count > 0)
            {
                logger.LogInformation(
                    "Injected required skill(s) {Skills} with recalled {Roots} for session {SessionId}",
                    string.Join(", ", expansion.Skills.Select(s => s.Skill.Name)),
                    string.Join(", ", roots.Select(r => r.Name)), sessionId);
            }
            return expansion.Skills.Select(s => s.Skill.Name).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Loading the skills required by {Roots} failed",
                string.Join(", ", roots.Select(r => r.Name)));
            return [];
        }
    }

    /// <summary>How many prior turns are folded into the enriched search query.</summary>
    private const int RecentWindowTurns = 2;

    /// <summary>Per-turn character cap when building the enriched search query.</summary>
    private const int RecentWindowTurnChars = 200;

    /// <summary>
    /// Anchors the per-turn search query on the active conversation thread by appending
    /// the last <see cref="RecentWindowTurns"/> turns to the incoming message. Returns the
    /// raw message unchanged for short messages (already fully gated), on the first turns
    /// of a session, and on a stale thread — the cases where there is no thread to anchor
    /// to, or where the raw message is all the signal there is. See issue #397.
    /// </summary>
    private string BuildSearchQuery(
        string currentUserContent,
        IReadOnlyList<ConversationTurn> history,
        bool isShortMessage,
        string sessionId)
    {
        if (isShortMessage || string.IsNullOrWhiteSpace(currentUserContent) || history.Count == 0)
            return currentUserContent;

        // Callers add the incoming user turn to conversation memory before building
        // context (UserMessageHandler), so drop it to leave only prior turns.
        var prior = history;
        if (string.Equals(history[^1].Role, "user", StringComparison.OrdinalIgnoreCase)
            && string.Equals(history[^1].Content, currentUserContent, StringComparison.Ordinal))
        {
            prior = history.Take(history.Count - 1).ToList();
        }

        var threadEstablished = prior.Count >= ShortMessageHeuristics.ThreadEstablishedMinTurns
            && (DateTimeOffset.UtcNow - prior[^1].Timestamp) <= ShortMessageHeuristics.ThreadEstablishedRecency;

        if (!threadEstablished)
            return currentUserContent;

        var window = prior
            .Skip(Math.Max(0, prior.Count - RecentWindowTurns))
            .Select(t => t.Content.Length > RecentWindowTurnChars
                ? t.Content[..RecentWindowTurnChars]
                : t.Content)
            .Where(c => !string.IsNullOrWhiteSpace(c));

        var enriched = currentUserContent + "\n" + string.Join("\n", window);

        logger.LogInformation(
            "Recent-window query enrichment applied for session {SessionId} " +
            "({Turns} prior turns folded in, query {Before} → {After} chars)",
            sessionId, Math.Min(RecentWindowTurns, prior.Count), currentUserContent.Length, enriched.Length);

        return enriched;
    }

    /// <summary>
    /// Builds the full chat message list for one LLM call: system prompt, rules, history,
    /// long-term memory recall, skill index + BM25 recall, and working memory inventory.
    /// </summary>
    /// <param name="sessionId">The session ID for conversation memory, long-term memory tracking, and skill recall.</param>
    /// <param name="currentUserContent">The current user message text (used for BM25 recall).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="workingMemoryNamespace">
    /// The working memory namespace to inject as the own-session inventory.
    /// Defaults to <c>session/{sessionId}</c> when <c>null</c>.
    /// Pass <c>patrol/{taskName}</c> for scheduled tasks or <c>subagent/{taskId}</c> for subagents.
    /// </param>
    /// <param name="systemPromptOverride">
    /// When provided, used as the system prompt instead of building one from the agent profile.
    /// Subagents use this to compose their own system prompt (preamble + subagent-specific profile
    /// documents) while still getting rules, memory recall, skills, and service hints from this builder.
    /// </param>
    /// <param name="clientCapabilities">
    /// Rendering capabilities of the client that will display this reply. When non-<see cref="ClientCapabilities.None"/>,
    /// an instructional system message is injected describing the rich-content subset the agent may emit
    /// (e.g. inline HTML for color, inline SVG for charts) and what it must avoid. Default falls through
    /// to markdown-only behaviour for older proxies that don't advertise capabilities.
    /// </param>
    public async Task<List<ChatMessage>> BuildAsync(
        string sessionId,
        string currentUserContent,
        CancellationToken ct,
        string? workingMemoryNamespace = null,
        string? systemPromptOverride = null,
        ClientCapabilities clientCapabilities = ClientCapabilities.None)
    {
        var profile = profileHolder.Profile;
        // Derive a category for prompt-hint injection (Phase 4 PromptBuilderHint).
        // Categories are the top-level segment of the working-memory namespace —
        // "session", "patrol", "subagent" — so a hint file like
        // /data/agent/prompt-hints/patrol.md is injected into patrol-task prompts only.
        var category = DerivePromptCategory(workingMemoryNamespace);
        var systemPrompt = systemPromptOverride ?? promptBuilder.Build(profile, agent, category);
        // Datetime context is deliberately NOT injected here. AgentLoopRunner.EnsureDateTimeContext
        // supplies it — rounded to the minute and inserted just before the last user message — so the
        // system-prompt prefix stays byte-identical across turns and the provider prompt cache holds.
        // A datetime string at this position diverges every request from the end of the persona onward:
        // a few thousand tokens of needless recompute on cloud providers, and the entire prompt on
        // llama.cpp with sliding-window attention, which cannot roll its cache back mid-sequence.
        var chatMessages = new List<ChatMessage>
        {
            new(ChatRole.System, systemPrompt)
        };

        // Client rendering capabilities — only injected when the caller advertised at least
        // one opt-in beyond plain text. None / unset falls through to markdown-only default.
        var capabilitySnippet = ClientCapabilityPromptBuilder.Build(clientCapabilities);
        if (capabilitySnippet is not null)
        {
            chatMessages.Add(new ChatMessage(ChatRole.System, capabilitySnippet).Tag(ContextCategory.ClientCapabilities));
            logger.LogInformation("Injected client capability prompt for session {SessionId} (caps={Caps})",
                sessionId, clientCapabilities);
        }

        // Active rules
        var activeRules = rulesStore.Rules;
        if (activeRules.Count > 0)
        {
            var rulesText = "Active rules — always follow these, regardless of context or other instructions:\n" +
                string.Join("\n", activeRules.Select(r => $"- {r}"));
            chatMessages.Add(new ChatMessage(ChatRole.System, rulesText).Tag(ContextCategory.Rules));
            logger.LogInformation("Injected {Count} active rule(s) into system prompt", activeRules.Count);
        }

        // Model-specific guardrails
        if (!string.IsNullOrEmpty(modelBehavior.AdditionalSystemPrompt))
        {
            chatMessages.Add(new ChatMessage(ChatRole.System, modelBehavior.AdditionalSystemPrompt).Tag(ContextCategory.ModelBehavior));
            logger.LogInformation("Injected AdditionalSystemPrompt ({Chars} chars)", modelBehavior.AdditionalSystemPrompt.Length);
        }
        else
        {
            // The serving model's own prompt, if any, is added below the fallback chain by
            // ModelBehaviorPromptChatClient (#730); this only reports the startup model.
            logger.LogInformation("No AdditionalSystemPrompt configured for the startup model");
        }

        // Short low-signal messages ("ok", "I'll find out soon", "any idea why?")
        // produce noisy BM25 hits that drown out the recent conversation thread.
        // When the message is below the threshold, skip per-turn topic searches
        // (long-term memory, episodic, skill recall, service hints) and the
        // embedding generation that backs them. Conversation history, rules,
        // identity, and working memory still flow — those are session grounding,
        // not topic-search. See issue #383.
        var isShortMessage = !string.IsNullOrWhiteSpace(currentUserContent)
            && currentUserContent.Length <= ShortMessageHeuristics.UserMessageCharThreshold;
        if (isShortMessage)
            logger.LogInformation(
                "Short user message ({Len} chars ≤ {Threshold}) — skipping per-turn topic search injection",
                currentUserContent.Length, ShortMessageHeuristics.UserMessageCharThreshold);

        // ── Conversation history, read ahead of the search wave ──────────────
        // Awaited before the other stores (rather than alongside them) so the recent
        // window is available to anchor the per-turn search query below. This is a
        // local store read; the remaining lookups still run concurrently.
        var history = await conversationMemory.GetTurnsAsync(sessionId, ct);

        // Recent-window query enrichment (#397). A fact-introducing follow-up on a live
        // thread ("Hopefully we can go this coming winter. My health seems better now")
        // carries too few distinctive terms to retrieve the memories the conversation is
        // actually about, so BM25 answers with whatever else those words touch. Appending
        // the last couple of turns keeps the query anchored on the thread. The raw message
        // still leads, and the window is deliberately small so a genuine topic change is
        // not drowned out by what came before.
        var searchQuery = BuildSearchQuery(currentUserContent, history, isShortMessage, sessionId);

        // ── Wave 0: generate the query embedding once, shared across all searches ──
        // Avoids redundant calls to the embedding endpoint — each store would otherwise
        // generate its own query embedding for the same user message text. Skipped
        // for short messages since none of the gated searches will run.

        float[]? sharedQueryEmbedding = null;
        if (_embeddingGenerator is not null && !string.IsNullOrWhiteSpace(currentUserContent) && !isShortMessage)
        {
            try
            {
                var result = await _embeddingGenerator.GenerateAsync(searchQuery, cancellationToken: ct);
                sharedQueryEmbedding = result.Vector.ToArray();
                logger.LogInformation("Shared query embedding generated ({Dimensions} dimensions)", sharedQueryEmbedding.Length);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to generate shared query embedding — stores will fall back to BM25-only");
            }
        }

        // ── Wave 1: fire all independent lookups concurrently ─────────────────
        // Each store is a separate singleton with its own locking, so cross-store
        // parallelism reduces wall-clock time from sum(all) to max(slowest store).
        // The pre-computed query embedding is passed to all searches so they skip
        // generating their own.

        var wmNamespace = workingMemoryNamespace ?? $"session/{sessionId}";
        var isUserSession = wmNamespace.StartsWith("session/", StringComparison.OrdinalIgnoreCase);

        // Evaluate skill index gate synchronously (has side effects — marks session).
        var shouldInjectSkillIndex = skillIndexTracker.TryMarkAsInjected(sessionId);

        var ltmTask = isShortMessage
            ? Task.FromResult<IReadOnlyList<MemoryEntry>>([])
            : longTermMemory.SearchAsync(
                new MemorySearchCriteria(Query: searchQuery, MaxResults: 8, QueryEmbedding: sharedQueryEmbedding));
        var episodicTask = isShortMessage
            ? Task.FromResult<IReadOnlyList<MemoryEntry>>([])
            : longTermMemory.SearchAsync(
                new MemorySearchCriteria(Query: searchQuery, Category: "episodic", MaxResults: 5, QueryEmbedding: sharedQueryEmbedding));
        var identityTask = longTermMemory.SearchAsync(
            new MemorySearchCriteria(Category: AgentIdentityCategories.Prefix, MaxResults: 20));
        var skillListTask = shouldInjectSkillIndex
            ? skillStore.ListAsync()
            : Task.FromResult<IReadOnlyList<Skill>>([]);
        var skillSearchTask = isShortMessage
            ? Task.FromResult<IReadOnlyList<Skill>>([])
            : skillStore.SearchAsync(searchQuery, maxResults: 5, ct, queryEmbedding: sharedQueryEmbedding);
        var wmTask = workingMemory.ListAsync(wmNamespace);
        // Entity extraction wants the literal message, not the enriched window — seeding
        // the graph from prior turns would re-traverse entities already in context.
        var graphTask = _knowledgeGraph?.FindEntitiesByNameAsync(currentUserContent);
        var patrolTask = isUserSession
            ? workingMemory.ListAsync("patrol")
            : Task.FromResult<IReadOnlyList<WorkingMemoryEntry>>([]);
        var subagentTask = isUserSession
            ? workingMemory.ListAsync("subagent")
            : Task.FromResult<IReadOnlyList<WorkingMemoryEntry>>([]);
        // shared/ is the conventional cross-session handoff namespace — visible to every
        // context (user, patrol, subagent) so entries written by one session are discoverable
        // by any other without prior knowledge of the writer's namespace.
        var sharedTask = workingMemory.ListAsync("shared");

        // Await all wave-1 tasks. graphTask may be null when no knowledge graph is configured.
        if (graphTask is not null)
            await Task.WhenAll(ltmTask, episodicTask, identityTask,
                skillListTask, skillSearchTask, wmTask, graphTask, patrolTask, subagentTask, sharedTask);
        else
            await Task.WhenAll(ltmTask, episodicTask, identityTask,
                skillListTask, skillSearchTask, wmTask, patrolTask, subagentTask, sharedTask);

        var recalled = ltmTask.Result;
        var episodes = episodicTask.Result;
        var identityEntries = identityTask.Result;
        var skillList = skillListTask.Result;
        var recalledSkills = skillSearchTask.Result;
        var workingEntries = wmTask.Result;
        var matchedEntities = graphTask?.Result;
        var patrolEntries = patrolTask.Result;
        var subagentEntries = subagentTask.Result;
        var sharedEntries = sharedTask.Result;

        // Amendment 1 step 4: evict capability-claim-shaped observations contradicted
        // by a more-recent successful call to the same (server, tool). Without this,
        // false rationalisations like "the wrapper cannot pass arguments" linger as
        // observations until TTL and keep re-injecting through the WM listings.
        workingEntries = await FilterStaleObservationsAsync(workingEntries, ct);
        patrolEntries = await FilterStaleObservationsAsync(patrolEntries, ct);
        sharedEntries = await FilterStaleObservationsAsync(sharedEntries, ct);
        subagentEntries = await FilterStaleObservationsAsync(subagentEntries, ct);

        // ── Wave 2: conditional lookups that depend on wave 1 results ─────────

        // Long-term memory fallback when first search returned nothing on first turn.
        if (recalled.Count == 0 && history.Count == 1)
            recalled = await longTermMemory.SearchAsync(new MemorySearchCriteria(MaxResults: 5));

        // Phase 2 read-side falsification: capability-claim entries (entries with a
        // VerifyShape under category claim/capability/*) get re-verified before injection.
        // Predicate-succeeded claims are evicted from the store and dropped from injection;
        // uncertain claims are kept but annotated so the LLM sees the unsettled status.
        var uncertainClaimAnnotations = new Dictionary<string, string>(StringComparer.Ordinal);
        recalled = await FilterCapabilityClaimsAsync(recalled, uncertainClaimAnnotations, ct);
        episodes = await FilterCapabilityClaimsAsync(episodes, uncertainClaimAnnotations, ct);
        identityEntries = await FilterCapabilityClaimsAsync(identityEntries, uncertainClaimAnnotations, ct);

        // Knowledge graph traverse: BFS from user-seed entities at MaxHops, then expand
        // a second time from top-ranked recalled memories at the (shorter) MemorySeedMaxHops.
        // User-seed triples fill the budget first; memory-seed triples fill any remaining
        // capacity and are deduped by triple ID. Admission for memory seeds is ranked-K
        // (scores are not exposed by ILongTermMemory) — K=2 is conservative so BM25-only
        // deployments do not amplify keyword-collision noise.
        IReadOnlyList<KnowledgeTriple>? graphTriples = null;
        var userSeedTripleCount = 0;
        var memorySeedTripleCount = 0;
        var mutualTripleCount = 0;
        List<(string MemoryId, IReadOnlyList<string> SeedEntityIds, IReadOnlyList<string> TripleIds)>? memorySeedSources = null;

        if (_knowledgeGraph is not null)
        {
            var userSeedIds = matchedEntities is { Count: > 0 }
                ? matchedEntities.Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            IReadOnlyList<KnowledgeTriple> userTriples = [];
            if (userSeedIds.Count > 0)
            {
                var userSeedList = userSeedIds.ToList();
                _ = _knowledgeGraph.TouchEntitiesAsync(userSeedList);
                userTriples = await _knowledgeGraph.TraverseAsync(userSeedList, _graphOptions.MaxHops, ct);
            }
            userSeedTripleCount = userTriples.Count;
            var userTripleIds = userTriples.Select(t => t.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var memoryTripleMap = new Dictionary<string, KnowledgeTriple>(StringComparer.OrdinalIgnoreCase);
            var mutualTripleIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (_graphOptions.MaxMemorySeedSources > 0 && recalled.Count > 0)
            {
                memorySeedSources = [];
                var topMemories = recalled.Take(_graphOptions.MaxMemorySeedSources);

                foreach (var entry in topMemories)
                {
                    if (string.IsNullOrWhiteSpace(entry.Content))
                    {
                        memorySeedSources.Add((entry.Id, [], []));
                        continue;
                    }

                    var memEntities = await _knowledgeGraph.FindEntitiesByNameAsync(entry.Content, ct);
                    var memSeedIds = memEntities
                        .Select(e => e.Id)
                        .Where(id => !userSeedIds.Contains(id))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (memSeedIds.Count == 0)
                    {
                        memorySeedSources.Add((entry.Id, [], []));
                        continue;
                    }

                    _ = _knowledgeGraph.TouchEntitiesAsync(memSeedIds);
                    var memTriples = await _knowledgeGraph.TraverseAsync(
                        memSeedIds, _graphOptions.MemorySeedMaxHops, ct);

                    var perMemTripleIds = new List<string>(memTriples.Count);
                    foreach (var t in memTriples)
                    {
                        perMemTripleIds.Add(t.Id);
                        if (userTripleIds.Contains(t.Id))
                            mutualTripleIds.Add(t.Id);
                        else
                            memoryTripleMap.TryAdd(t.Id, t);
                    }

                    memorySeedSources.Add((entry.Id, memSeedIds, perMemTripleIds));
                }
            }

            memorySeedTripleCount = memoryTripleMap.Count;
            mutualTripleCount = mutualTripleIds.Count;

            if (userTriples.Count > 0 || memoryTripleMap.Count > 0)
            {
                var combined = new List<KnowledgeTriple>(userTriples.Count + memoryTripleMap.Count);
                combined.AddRange(userTriples);
                combined.AddRange(memoryTripleMap.Values);
                graphTriples = combined;
            }
        }

        // ── Assemble chatMessages in deterministic order ──────────────────────

        // Recent conversation history
        var startIndex = Math.Max(0, history.Count - MaxLlmContextTurns);
        // #670: turns before the last few replay shortened, and a subagent result the primary has
        // already answered keeps only its start and end. Both cuts depend only on a turn's position.
        var fullFrom = history.Count - Math.Max(1, _hostOptions.HistoryFullTurns);
        var lastAssistantIdx = -1;
        for (var i = history.Count - 1; i >= 0; i--)
        {
            if (history[i].Role == "assistant")
            {
                lastAssistantIdx = i;
                break;
            }
        }
        // #530: turns before the window leave a marker where they would have been, carrying the
        // ones that match this message. Server-side, because a recall tool the model had to choose
        // to call was never chosen. #509: turns evicted past retention come first, so recall reaches
        // the whole live conversation rather than only what memory still holds.
        var archived = await conversationMemory.GetArchivedTurnsAsync(sessionId, ct);
        var outOfWindow = archived.Count == 0
            ? OutOfWindowRecall.Build(
                history, startIndex, currentUserContent,
                _hostOptions.OutOfWindowRecallMaxTurns, _hostOptions.OutOfWindowRecallMaxCharsPerTurn)
            : OutOfWindowRecall.Build(
                [.. archived, .. history], archived.Count + startIndex, currentUserContent,
                _hostOptions.OutOfWindowRecallMaxTurns, _hostOptions.OutOfWindowRecallMaxCharsPerTurn);
        if (outOfWindow is not null)
        {
            chatMessages.Add(new ChatMessage(ChatRole.System, outOfWindow.Text).Tag(ContextCategory.OutOfWindowRecall));
            logger.LogInformation(
                "Out-of-window marker for session {SessionId}: {Hidden} turn(s) outside the window, {Recalled} recalled",
                sessionId, outOfWindow.HiddenTurns, outOfWindow.RecalledTurns);
            Activity.Current?.AddEvent(new ActivityEvent("out_of_window_recall",
                tags: new ActivityTagsCollection
                {
                    { "hidden_turns", outOfWindow.HiddenTurns },
                    { "recalled_turns", outOfWindow.RecalledTurns }
                }));
        }
        for (var i = startIndex; i < history.Count; i++)
        {
            var turn = history[i];
            // A "system" turn is a batch-consolidation note for the synthesis that follows it; once
            // that synthesis has answered, it is spent.
            if (turn.Role == "system" && i < lastAssistantIdx)
                continue;
            var role = turn.Role == "user" ? ChatRole.User : ChatRole.Assistant;
            var relayTaskId = role == ChatRole.User ? HistoryCompaction.SubagentTaskId(turn.AgentName) : null;
            var content = turn.Content;
            if (relayTaskId is not null && i < lastAssistantIdx)
                content = HistoryCompaction.RelayedSubagentTurn(content, relayTaskId, _hostOptions.RelayedSubagentTurnMaxChars);
            else if (i < fullFrom)
                content = HistoryCompaction.OlderTurn(content, _hostOptions.HistoryOlderTurnMaxChars);
            // #841: a copy of a reply from another session, which the user saw in this client.
            if (turn.ImportedFrom is not null)
                content = ImportedTurnPrefix(turn) + "\n" + content;
            // A turn that carried files keeps a note of where they went. The bytes are only
            // materialised for the turn being answered, so without this the path leaves the
            // conversation entirely the moment the next turn starts and "look at that image
            // again" becomes unanswerable — the model cannot even name the file to analyse.
            var historyCategory = role == ChatRole.User
                ? (relayTaskId is not null ? ContextCategory.SubagentRelay : ContextCategory.HistoryUser)
                : ContextCategory.HistoryAssistant;
            chatMessages.Add(new ChatMessage(
                role, content + InboundAttachmentInjector.DescribeAttachments(turn.Attachments))
                .Tag(historyCategory));
        }

        // Long-term memory BM25 recall
        {
            // history.Count is the turn index; MaxLlmContextTurns is how far back the model can
            // still see. Past that, this entry is no longer in context and must be re-injected.
            var newEntries = recalled
                .Where(e => injectedMemoryTracker.TryMarkAsInjected(
                    sessionId, e.Id, history.Count, MaxLlmContextTurns))
                .ToList();

            if (newEntries.Count > 0)
            {
                var lines = newEntries.Select(e =>
                    $"- [{e.Id}] ({e.Category ?? "general"}, importance={e.ImportanceScore:F2}{SourceAnnotation(e)}): {e.Content}{ClaimAnnotation(uncertainClaimAnnotations, e.Id)}");
                var recallContext =
                    "Recalled from long-term memory (relevant to this message):\n" +
                    string.Join("\n", lines);
                chatMessages.Add(new ChatMessage(ChatRole.System, recallContext).Tag(ContextCategory.LongTermMemory));
                logger.LogInformation(
                    "Injected {Count} new long-term memory entries (BM25 delta) for session {SessionId}",
                    newEntries.Count, sessionId);
                Activity.Current?.AddEvent(new ActivityEvent("memory_retrieval_complete",
                    tags: new ActivityTagsCollection { { "count", newEntries.Count } }));
            }
        }

        // Episodic memory recall
        {
            var newEpisodes = episodes
                .Where(e => injectedMemoryTracker.TryMarkAsInjected(
                    sessionId, e.Id, history.Count, MaxLlmContextTurns))
                .ToList();

            if (newEpisodes.Count > 0)
            {
                var lines = newEpisodes.Select(e =>
                    $"- [{e.Id}] (importance={e.ImportanceScore:F2}): {e.Content}{ClaimAnnotation(uncertainClaimAnnotations, e.Id)}");
                var episodicContext =
                    "Relevant past experiences (episodic memory):\n" +
                    string.Join("\n", lines);
                chatMessages.Add(new ChatMessage(ChatRole.System, episodicContext).Tag(ContextCategory.Episodic));
                logger.LogInformation(
                    "Injected {Count} episodic memory entries for session {SessionId}",
                    newEpisodes.Count, sessionId);
            }
        }

        // Narrative identity injection
        {
            if (identityEntries.Count > 0)
            {
                var isPrimary = systemPromptOverride is null;
                var lines = identityEntries.Select(e =>
                    $"- ({e.Category ?? AgentIdentityCategories.SelfModel}): {e.Content}{ClaimAnnotation(uncertainClaimAnnotations, e.Id)}");

                string identityContext;
                if (isPrimary)
                {
                    identityContext =
                        "Your evolving identity (complements your core soul — these reflect how your understanding " +
                        "of your role has developed through experience):\n" +
                        string.Join("\n", lines);
                }
                else
                {
                    identityContext =
                        "Primary agent identity context (you are a subordinate agent supporting the primary agent — " +
                        "do not assume its role, speak to users on its behalf, or act as the primary orchestrator. " +
                        "This context helps you understand the agent you serve):\n" +
                        string.Join("\n", lines);
                }

                chatMessages.Add(new ChatMessage(ChatRole.System, identityContext).Tag(ContextCategory.Identity));
                logger.LogInformation(
                    "Injected {Count} identity entries for session {SessionId} (primary={IsPrimary})",
                    identityEntries.Count, sessionId, isPrimary);
            }
        }

        // Knowledge graph expansion
        if (graphTriples is { Count: > 0 })
        {
            var newTriples = graphTriples
                .Take(_graphOptions.MaxExpandedTriples)
                .ToList();

            if (newTriples.Count > 0)
            {
                var lines = newTriples.Select(t =>
                    $"- {t.Subject} --{t.Predicate}--> {t.Object} (confidence={t.Confidence:F2})");
                var graphContext =
                    "Related knowledge graph connections:\n" +
                    string.Join("\n", lines);
                chatMessages.Add(new ChatMessage(ChatRole.System, graphContext).Tag(ContextCategory.KnowledgeGraph));

                var userMatchCount = matchedEntities?.Count ?? 0;
                var memorySources = memorySeedSources is null
                    ? "[]"
                    : "[" + string.Join(", ", memorySeedSources.Select(s =>
                        $"{{MemoryId={s.MemoryId}, Seeds=[{string.Join(",", s.SeedEntityIds)}], Triples=[{string.Join(",", s.TripleIds)}]}}")) + "]";
                logger.LogInformation(
                    "Injected {Count} knowledge graph triples for {EntityCount} matched entities in session {SessionId} " +
                    "(UserSeedTripleCount={UserSeedTripleCount}, MemorySeedTripleCount={MemorySeedTripleCount}, " +
                    "MutualTripleCount={MutualTripleCount}, MemorySeedSources={MemorySeedSources})",
                    newTriples.Count, userMatchCount, sessionId,
                    userSeedTripleCount, memorySeedTripleCount, mutualTripleCount, memorySources);

                Activity.Current?.AddEvent(new ActivityEvent("kg_expansion_complete",
                    tags: new ActivityTagsCollection
                    {
                        { "injected_count", newTriples.Count },
                        { "user_seed_entity_count", userMatchCount },
                        { "memory_seed_source_count", memorySeedSources?.Count ?? 0 },
                        { "user_seed_triple_count", userSeedTripleCount },
                        { "memory_seed_triple_count", memorySeedTripleCount },
                        { "mutual_triple_count", mutualTripleCount }
                    }));
            }
        }

        // Skill index (once per session)
        if (_hostOptions.EnableSkillInjection && shouldInjectSkillIndex && skillList.Count > 0)
        {
            var indexText =
                "Available skills (use get_skill to load full instructions; " +
                "bracketed tags like [Wisp, Python] list resource types saved on the skill):\n" +
                string.Join("\n", skillList.Select(s =>
                {
                    var summary = string.IsNullOrWhiteSpace(s.Summary)
                        ? "(summary pending)"
                        : s.Summary;
                    var resourceTag = SkillTools.FormatResourceTag(s.Manifest);
                    return $"- {s.Name}{resourceTag}: {summary}";
                }));
            chatMessages.Add(new ChatMessage(ChatRole.System, indexText).Tag(ContextCategory.SkillIndex));
            logger.LogInformation("Injected skill index ({Count} skills) for session {SessionId}",
                skillList.Count, sessionId);
        }

        // Per-turn skill recall: one full body (the decision model's pick, or rank-1), the rest
        // summary-only.
        // Why: production tool-call logs show ~1% of tool calls are get_skill while every
        // non-short turn pushes ~5 full bodies — most are unread. Rank-1 is usually the
        // genuinely-relevant skill; ranks 2+ are noise the agent can pull on demand.
        if (_hostOptions.EnableSkillInjection)
        {
            var newSkills = recalledSkills
                .Where(s => skillRecallTracker.TryMarkAsRecalled(sessionId, s.Name))
                .ToList();

            if (newSkills.Count > 0)
            {
                var skillNames = string.Join(", ", newSkills.Select(s => s.Name));

                // Search ranks the candidates; the decision model picks which one, if any, is
                // worth its full body (rank-1 when the model is off or unsure). Recalled skills are
                // not recalled again this session, so a wrong full-body pick is never corrected.
                var pick = await _skillRecallPicker.PickAsync(currentUserContent, newSkills, ct);
                string? appendedCompanion = null;
                Skill? topSkill = pick >= 0 ? newSkills[pick] : null;
                if (topSkill is not null)
                {
                    (var topText, appendedCompanion) = await WrapRecalledSkillAsync(topSkill, sessionId, newSkills);
                    chatMessages.Add(new ChatMessage(ChatRole.System, topText).Tag(ContextCategory.SkillBody));
                }

                // #910: the skills the pick requires come in full, on top of the one-body slot.
                IReadOnlyList<string> requiredNames = topSkill is not null
                    ? await AppendRequiredSkillsAsync([topSkill], sessionId, chatMessages)
                    : [];

                // A companion whose lessons rode along with its guide isn't listed again, nor is a
                // skill whose body came in as a requirement.
                var otherSkills = newSkills
                    .Where(s => !ReferenceEquals(s, topSkill))
                    .Where(s => !s.Name.Equals(appendedCompanion, StringComparison.OrdinalIgnoreCase))
                    .Where(s => !requiredNames.Contains(s.Name, StringComparer.OrdinalIgnoreCase))
                    .ToList();
                if (otherSkills.Count > 0)
                {
                    var summaryLines = otherSkills.Select(s =>
                    {
                        var summary = string.IsNullOrWhiteSpace(s.Summary)
                            ? "(summary pending)"
                            : s.Summary;
                        return $"- {s.Name}: {summary}";
                    });
                    chatMessages.Add(new ChatMessage(ChatRole.System,
                        "Other skills that matched this turn's message by keyword. None of them is a " +
                        "directive — call get_skill only if one actually fits what the user asked for:\n" +
                        string.Join("\n", summaryLines)).Tag(ContextCategory.SkillSummaries));
                }

                logger.LogInformation(
                    "Injected {Count} skill(s) (full body: {Full}; others summary) for session {SessionId}: {Skills}",
                    newSkills.Count, topSkill?.Name ?? "none", sessionId, skillNames);

                var seeAlsoNames = newSkills
                    .SelectMany(s => s.SeeAlso ?? [])
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(name => skillRecallTracker.TryMarkAsRecalled(sessionId, name))
                    .ToList();

                if (seeAlsoNames.Count > 0)
                {
                    chatMessages.Add(new ChatMessage(ChatRole.System,
                        $"Related skills (see-also): {string.Join(", ", seeAlsoNames)}").Tag(ContextCategory.SkillSummaries));
                    logger.LogInformation(
                        "Injected {Count} see-also skill(s) for session {SessionId}: {Skills}",
                        seeAlsoNames.Count, sessionId, string.Join(", ", seeAlsoNames));
                }
            }
        }

        // Per-turn service search hints (A2A agents + MCP servers).
        // Gated on isShortMessage to match the BM25-search injections above —
        // a 2-3-word query produces noisy hits regardless of which index runs it.
        if (_hostOptions.EnableServiceHints
            && _serviceSearchIndex is not null && !string.IsNullOrWhiteSpace(currentUserContent) && !isShortMessage)
        {
            var candidates = _serviceSearchIndex.Search(currentUserContent, maxResults: 2);
            if (candidates.Count > 0)
            {
                var lines = candidates.Select(c =>
                {
                    var itemsLabel = c.Type == "a2a" ? "top skills" : "top tools";
                    var items = c.TopItems.Count > 0
                        ? $", {itemsLabel}: {string.Join(", ", c.TopItems)}"
                        : string.Empty;
                    return $"- {c.Id} ({c.Type}): {c.Summary}{items}";
                });
                chatMessages.Add(new ChatMessage(ChatRole.System,
                    "Potentially relevant services for this request (call search_known_services for full search):\n" +
                    string.Join("\n", lines)).Tag(ContextCategory.ServiceHints));
                logger.LogInformation(
                    "Injected {Count} service hint(s) for session {SessionId}",
                    candidates.Count, sessionId);
            }
        }

        // Working memory inventory — own namespace
        if (workingEntries.Count > 0)
        {
            var lines = BuildWorkingMemoryInventoryLines(workingEntries, DateTimeOffset.UtcNow);
            var workingMemoryContext =
                "Working memory (scratch space — use search_working_memory or get_from_working_memory to retrieve):\n" +
                string.Join("\n", lines);
            chatMessages.Add(new ChatMessage(ChatRole.System, workingMemoryContext).Tag(ContextCategory.WorkingMemory));
            logger.LogInformation("Injected {Count} working memory entries into context", workingEntries.Count);
        }

        // Patrol findings
        if (isUserSession && patrolEntries.Count > 0)
        {
            var now = DateTimeOffset.UtcNow;
            var lines = patrolEntries.Select(e =>
            {
                var remaining = e.ExpiresAt - now;
                var remainingStr = remaining.TotalMinutes >= 1
                    ? $"{(int)remaining.TotalMinutes}m{remaining.Seconds:D2}s"
                    : $"{Math.Max(0, remaining.Seconds)}s";
                var meta = new System.Text.StringBuilder($"- {e.Key}: expires in {remainingStr}");
                if (e.Category is not null) meta.Append($", category: {e.Category}");
                if (e.Tags is { Count: > 0 }) meta.Append($", tags: {string.Join(", ", e.Tags)}");
                meta.Append($", {WorkingMemoryProvenance.Describe(e, now)}");
                return meta.ToString();
            });
            var patrolContext =
                "Patrol findings in working memory (keys listed below):\n" +
                string.Join("\n", lines) + "\n\n" +
                "- To read a finding: call get_from_working_memory with the full key.\n" +
                "- To dismiss a resolved finding: call delete_from_working_memory with the full key. " +
                "Do this when the user confirms something is resolved or not a real issue — dismissed entries stop being re-surfaced.\n" +
                "- The patrol updates its own checklist each run based on what it learns. " +
                "If you want the patrol to check or report something differently, ask in this session " +
                "and the change can be made — patrol updates take effect on the next scheduled run.";
            chatMessages.Add(new ChatMessage(ChatRole.System, patrolContext).Tag(ContextCategory.PatrolInventory));
            logger.LogInformation("Injected {Count} patrol working memory entries into context", patrolEntries.Count);
        }

        // Shared working memory — cross-session handoff namespace. Visible to every context
        // (user sessions, patrols, subagents). Skipped when the caller's own namespace is
        // already "shared" to avoid double-listing.
        if (sharedEntries.Count > 0 &&
            !wmNamespace.Equals("shared", StringComparison.OrdinalIgnoreCase))
        {
            var now = DateTimeOffset.UtcNow;
            var lines = sharedEntries.Select(e =>
            {
                var remaining = e.ExpiresAt - now;
                var remainingStr = remaining.TotalMinutes >= 1
                    ? $"{(int)remaining.TotalMinutes}m{remaining.Seconds:D2}s"
                    : $"{Math.Max(0, remaining.Seconds)}s";
                var meta = new System.Text.StringBuilder($"- {e.Key}: expires in {remainingStr}");
                if (e.Category is not null) meta.Append($", category: {e.Category}");
                if (e.Tags is { Count: > 0 }) meta.Append($", tags: {string.Join(", ", e.Tags)}");
                meta.Append($", {WorkingMemoryProvenance.Describe(e, now)}");
                meta.Append(WorkingMemoryProvenance.SnapshotMarker(e, now, _workingMemoryOptions));
                return meta.ToString();
            });
            var hasPatrolSnapshots = sharedEntries.Any(e =>
                WorkingMemoryProvenance.IsSnapshotKey(e.Key, _workingMemoryOptions));
            var sharedContext =
                "Shared working memory (cross-session handoff — any session, patrol, or subagent can write here):\n" +
                string.Join("\n", lines) + "\n\n" +
                "- Use get_from_working_memory with the full key (e.g. 'shared/drafts/tina-vslive') to read an entry.\n" +
                "- To write here, pass a full path key beginning with 'shared/' to save_to_working_memory " +
                "(e.g. 'shared/drafts/...', 'shared/pending/...'). Choose self-describing keys — other sessions " +
                "discover entries by name, not content.\n" +
                "- Prefer this over your own namespace when the entry is meant for another session to pick up." +
                (hasPatrolSnapshots
                    ? "\n- Entries flagged as snapshots (e.g. shared/patrol/*) are point-in-time copies, not live state. For current " +
                      "todos, calendar, or mail, call the live tool and answer from it."
                    : "");
            chatMessages.Add(new ChatMessage(ChatRole.System, sharedContext).Tag(ContextCategory.SharedWorkingMemory));
            logger.LogInformation("Injected {Count} shared working memory entries into context", sharedEntries.Count);
        }

        // Subagent research index chunks
        if (isUserSession && subagentEntries.Count > 0)
        {
            var indexEntries = subagentEntries.Where(e => e.Key.EndsWith("-index")).ToList();
            var nonIndexCount = subagentEntries.Count - indexEntries.Count;

            if (indexEntries.Count > 0)
            {
                // Always include the most recent index
                var mostRecent = indexEntries.OrderByDescending(e => e.StoredAt).First();
                var selected = new List<WorkingMemoryEntry> { mostRecent };

                // BM25-rank the rest against the current user message to find one more relevant match
                if (indexEntries.Count > 1 && !string.IsNullOrWhiteSpace(currentUserContent))
                {
                    var candidates = indexEntries.Where(e => e.Key != mostRecent.Key).ToList();

                    // Load content for BM25 ranking
                    var contentMap = new Dictionary<string, string>();
                    foreach (var entry in candidates)
                    {
                        var content = await workingMemory.GetAsync(entry.Key);
                        if (!string.IsNullOrWhiteSpace(content))
                            contentMap[entry.Key] = content;
                    }

                    if (contentMap.Count > 0)
                    {
                        var ranked = Bm25Ranker.RankWithScores(
                            candidates.Where(e => contentMap.ContainsKey(e.Key)).ToList(),
                            e => contentMap[e.Key],
                            currentUserContent);

                        if (ranked.Count > 0)
                            selected.Add(ranked[0].Item);
                    }
                }

                var now = DateTimeOffset.UtcNow;
                var lines = selected.Distinct().Select(e =>
                {
                    var remaining = e.ExpiresAt - now;
                    var remainingStr = remaining.TotalMinutes >= 1
                        ? $"{(int)remaining.TotalMinutes}m{remaining.Seconds:D2}s"
                        : $"{Math.Max(0, remaining.Seconds)}s";
                    var meta = new System.Text.StringBuilder($"- {e.Key}: expires in {remainingStr}");
                    if (e.Category is not null) meta.Append($", category: {e.Category}");
                    if (e.Tags is { Count: > 0 }) meta.Append($", tags: {string.Join(", ", e.Tags)}");
                    return meta.ToString();
                });
                var otherCount = indexEntries.Count - selected.Distinct().Count();
                var otherNote = otherCount > 0
                    ? $"\n({otherCount} other subagent index(es) available — use search_working_memory to find them)"
                    : string.Empty;
                var subagentContext =
                    $"Subagent research in working memory ({nonIndexCount} content chunk(s) available):\n" +
                    "The following document outlines are from prior subagent research. " +
                    "Retrieve an outline with get_from_working_memory to see section headings and chunk keys, " +
                    "then load specific chunks as needed. Check these BEFORE doing a new web search for the same topic.\n" +
                    string.Join("\n", lines) + otherNote;
                chatMessages.Add(new ChatMessage(ChatRole.System, subagentContext).Tag(ContextCategory.SubagentResearch));
                logger.LogInformation("Injected {Count} subagent index entries into context (of {Total} total, {ContentCount} content chunks available)",
                    selected.Distinct().Count(), indexEntries.Count, nonIndexCount);
            }
        }

        // #418: saved results matching the request, so "the comparison you did earlier" is answered
        // from the saved copy rather than redone after conversation history expired.
        if (isUserSession && savedResponseStore is not null && !string.IsNullOrWhiteSpace(currentUserContent))
        {
            try
            {
                var matches = SavedResultsContext.SelectMatches(await savedResponseStore.ListAsync(), currentUserContent);
                var savedContext = SavedResultsContext.Render(matches);
                if (savedContext is not null)
                {
                    chatMessages.Add(new ChatMessage(ChatRole.System, savedContext).Tag(ContextCategory.SavedResults));
                    logger.LogInformation("Injected {Count} matching saved result(s) for session {SessionId}: {Ids}",
                        matches.Count, sessionId, string.Join(", ", matches.Select(m => m.Id)));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not read saved results for session {SessionId}", sessionId);
            }
        }

        // #665: what this conversation has produced so far (files, uploads, subagent result keys),
        // so "the doc" or "the deck" resolves to a concrete path rather than a guess.
        if (isUserSession && sessionWorkRegistry is not null)
        {
            var workContext = SessionWorkContext.RenderForPrimary(sessionWorkRegistry.GetSnapshot(sessionId));
            if (workContext is not null)
            {
                chatMessages.Add(new ChatMessage(ChatRole.System, workContext).Tag(ContextCategory.WorkProducts));
                logger.LogInformation("Injected session work products ({Chars} chars) for session {SessionId}",
                    workContext.Length, sessionId);
            }
        }

        Activity.Current?.AddEvent(new ActivityEvent("context_built",
            tags: new ActivityTagsCollection
            {
                { "message_count", chatMessages.Count },
                { "estimated_tokens", chatMessages.Sum(m => (m.Text?.Length ?? 0) / 4 + 1) }
            }));

        return chatMessages;
    }

    /// <summary>
    /// Phase 2 read-side falsification gate. For each entry under
    /// <c>claim/capability/*</c> with a <see cref="VerifyShape"/>, runs the verifier
    /// and (a) drops + evicts entries whose predicate succeeds, (b) keeps entries
    /// whose predicate fails, (c) keeps entries whose verifier was uncertain and
    /// records an annotation in <paramref name="uncertainAnnotations"/>. Non-claim
    /// entries pass through unchanged. Returns the kept-for-injection list.
    /// </summary>
    private async Task<IReadOnlyList<MemoryEntry>> FilterCapabilityClaimsAsync(
        IReadOnlyList<MemoryEntry> entries,
        IDictionary<string, string> uncertainAnnotations,
        CancellationToken ct)
    {
        if (capabilityClaimVerifier is null || entries.Count == 0)
            return entries;

        var keep = new List<MemoryEntry>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry.Verify is null || !CapabilityClaimCategories.IsCapabilityClaim(entry.Category))
            {
                keep.Add(entry);
                continue;
            }

            VerifyResult result;
            try
            {
                result = await capabilityClaimVerifier.VerifyAsync(entry.Verify, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Capability claim verifier threw for entry {Id} ({Category}); injecting with uncertainty annotation",
                    entry.Id, entry.Category);
                uncertainAnnotations[entry.Id] = "verifier-error";
                keep.Add(entry);
                continue;
            }

            switch (result.Outcome)
            {
                case VerifyOutcome.PredicateSucceeded:
                    logger.LogInformation(
                        "Capability claim {Id} ({Category}) falsified by verifier — evicting from long-term memory",
                        entry.Id, entry.Category);
                    try
                    {
                        // Archive rather than delete: the verifier decides on one probe run at
                        // context-build time, and a probe can fail for reasons that have nothing
                        // to do with the claim being wrong.
                        await longTermMemory.ArchiveAsync(entry.Id, "falsified by capability verifier", ct);
                    }
                    catch (Exception delEx)
                    {
                        logger.LogWarning(delEx, "Failed to evict falsified claim {Id}", entry.Id);
                    }
                    // Skip — do not inject.
                    break;

                case VerifyOutcome.PredicateFailed:
                    keep.Add(entry);
                    break;

                case VerifyOutcome.Uncertain:
                default:
                    uncertainAnnotations[entry.Id] = result.Detail ?? "uncertain";
                    keep.Add(entry);
                    break;
            }
        }

        return keep;
    }

    /// <summary>
    /// The lines of the own-namespace working-memory inventory: one per entry, except that the
    /// pieces of one chunked page or result (<c>-chunk{n}</c> keys plus an <c>-index</c>, see
    /// <see cref="HybridCacheWorkingMemory.ChunkGroup"/>) share a single line naming the index
    /// and the chunk count. A namespace can hold hundreds of chunks (#803); listing each would
    /// put thousands of tokens into every turn, and the index already lists the chunk keys.
    /// </summary>
    internal static List<string> BuildWorkingMemoryInventoryLines(
        IReadOnlyList<WorkingMemoryEntry> entries, DateTimeOffset now)
    {
        var lines = new List<string>();
        foreach (var group in entries.GroupBy(e => HybridCacheWorkingMemory.ChunkGroup(e.Key), StringComparer.OrdinalIgnoreCase))
        {
            // A plain key that happens to share a chunk group's base name stays on its own line.
            foreach (var plain in group.Where(e => e.Key.Equals(group.Key, StringComparison.OrdinalIgnoreCase)))
                lines.Add(InventoryLine(plain.Key, plain.ExpiresAt, plain.Category, plain.Tags, now));

            var members = group.Where(e => !e.Key.Equals(group.Key, StringComparison.OrdinalIgnoreCase)).ToList();
            if (members.Count == 0)
                continue;
            if (members.Count == 1)
            {
                var only = members[0];
                lines.Add(InventoryLine(only.Key, only.ExpiresAt, only.Category, only.Tags, now));
                continue;
            }

            var index = members.FirstOrDefault(e => e.Key.EndsWith("-index", StringComparison.OrdinalIgnoreCase));
            var chunks = members.Count - (index is null ? 0 : 1);
            var label = index is not null
                ? $"{index.Key} (outline of {chunks} chunk(s) {group.Key}-chunk0…)"
                : $"{group.Key}-chunk0… ({chunks} chunk(s), no outline)";
            var first = index ?? members[0];
            lines.Add(InventoryLine(label, members.Min(e => e.ExpiresAt), first.Category, first.Tags, now));
        }
        return lines;
    }

    private static string InventoryLine(string label, DateTimeOffset expiresAt, string? category,
        IReadOnlyList<string>? tags, DateTimeOffset now)
    {
        var remaining = expiresAt - now;
        var remainingStr = remaining.TotalMinutes >= 1
            ? $"{(int)remaining.TotalMinutes}m{remaining.Seconds:D2}s"
            : $"{Math.Max(0, remaining.Seconds)}s";
        var meta = new System.Text.StringBuilder($"- {label}: expires in {remainingStr}");
        if (category is not null) meta.Append($", category: {category}");
        if (tags is { Count: > 0 }) meta.Append($", tags: {string.Join(", ", tags)}");
        return meta.ToString();
    }

    /// <summary>
    /// The line that tells the model a history turn is a copy of a reply from another session
    /// (<see cref="ConversationTurn.ImportedFrom"/>), which the user saw in the client they are
    /// writing from, and what work produced it. Not stored: the turn's content stays as shown.
    /// </summary>
    internal static string ImportedTurnPrefix(ConversationTurn turn)
    {
        var from = turn.ImportedFrom!;
        var who = ReplyOriginFormatter.DescribeSource(turn.Source?.Kind, turn.Source?.TaskId);
        if (turn.Origin is { } origin)
        {
            var summary = string.IsNullOrWhiteSpace(origin.PromptSummary) ? "(no prompt)" : origin.PromptSummary;
            return $"[Shown to the user earlier, from another conversation: {who}, for {origin.Channel} session " +
                $"\"{origin.SessionId ?? from.SessionId}\": \"{summary}\"]";
        }
        return $"[Shown to the user earlier, from another conversation: {who}, in session \"{from.SessionId}\"]";
    }

    // ", source=inferred" etc., so the model can tell a fact the user stated from its own guess.
    private static string SourceAnnotation(MemoryEntry entry) =>
        MemoryProvenance.Get(entry.Metadata) is { } source ? $", source={source}" : string.Empty;

    private static string ClaimAnnotation(IReadOnlyDictionary<string, string> uncertain, string id) =>
        uncertain.TryGetValue(id, out var detail)
            ? $" [verifier-uncertain: {detail}]"
            : string.Empty;

    /// <summary>
    /// Amendment 1 step 4: opportunistic falsification of working-memory entries
    /// tagged <see cref="ObservationLanguageDetector.ObservationTag"/>. For each
    /// entry whose content matches capability-claim language and names one or
    /// more <c>server/tool</c> references, looks for a successful tool call to
    /// the same pair in <see cref="IToolCallLog"/> that occurred AFTER the
    /// observation was written. A newer success contradicts the observation,
    /// so the entry is evicted from working memory and excluded from injection.
    ///
    /// "Successful" is determined from <see cref="ToolCallEvent.Succeeded"/>.
    /// The recency window is bounded by the earliest observation timestamp, so
    /// a single log query covers all observations under consideration.
    /// </summary>
    private async Task<IReadOnlyList<WorkingMemoryEntry>> FilterStaleObservationsAsync(
        IReadOnlyList<WorkingMemoryEntry> entries, CancellationToken ct)
    {
        if (toolCallLog is null || entries.Count == 0) return entries;

        // First pass: collect observation entries that could be falsified.
        var candidates = new List<(WorkingMemoryEntry Entry, IReadOnlyList<(string Server, string Tool)> Refs)>();
        foreach (var entry in entries)
        {
            if (!IsObservation(entry)) continue;
            if (!ObservationLanguageDetector.LooksLikeCapabilityClaim(entry.Value)) continue;
            var refs = ObservationLanguageDetector.TryExtractToolReferences(entry.Value);
            if (refs.Count == 0) continue;
            candidates.Add((entry, refs));
        }

        if (candidates.Count == 0) return entries;

        // Query the tool-call log once, since the earliest observation timestamp,
        // and let per-observation filtering narrow it down. Bound the result count
        // so a chatty session doesn't blow context.
        var earliest = candidates.Min(c => c.Entry.StoredAt);
        IReadOnlyList<ToolCallEvent> recentCalls;
        try
        {
            recentCalls = await toolCallLog.QueryRecentAsync(earliest, maxResults: 500, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "FilterStaleObservations: tool-call log query failed; skipping observation eviction");
            return entries;
        }

        var successes = recentCalls.Where(c => c.Succeeded).ToList();
        if (successes.Count == 0) return entries;

        // Eviction pass: keep everything that wasn't falsified.
        var toEvict = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (entry, refs) in candidates)
        {
            // The call that wrote (or otherwise touched) this entry's own key
            // cannot be evidence contradicting the entry — that's the
            // self-eviction loop where a worker saves "blocked: nothing" to
            // shared/patrol/... and then the very same SaveToWorkingMemory call
            // is treated as a contradicting "successful tool call" on the
            // (shared, patrol) pseudo-reference. Filter those out before the
            // contradiction search.
            var matched = successes.FirstOrDefault(s =>
                s.Timestamp > entry.StoredAt
                && !CallTouchesEntryKey(s, entry.Key)
                && CallMatchesAnyRef(s, refs));
            if (matched is null) continue;

            try
            {
                await workingMemory.DeleteAsync(entry.Key);
                toEvict.Add(entry.Key);
                logger.LogInformation(
                    "Evicted stale observation {Key} (stored {StoredAt:u}): contradicted by successful call {ToolName} (args={ArgsSummary}) at {SuccessAt:u}",
                    entry.Key, entry.StoredAt, matched.ToolName, matched.ArgumentsSummary ?? "(no args)",
                    matched.Timestamp);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "FilterStaleObservations: failed to evict {Key}; will pass through to injection",
                    entry.Key);
            }
        }

        return toEvict.Count == 0
            ? entries
            : entries.Where(e => !toEvict.Contains(e.Key)).ToList();
    }

    private static bool IsObservation(WorkingMemoryEntry entry) =>
        entry.Tags is not null
        && entry.Tags.Any(t => string.Equals(t, ObservationLanguageDetector.ObservationTag, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A successful tool call matches a (server, tool) reference only when:
    /// <list type="bullet">
    ///   <item>It is an <c>mcp_invoke_tool</c> call (the only call shape that
    ///         actually invokes an MCP server tool), and</item>
    ///   <item>The args summary contains the structured form
    ///         <c>server_name=&lt;Server&gt;</c> AND
    ///         <c>tool_name=&lt;Tool&gt;</c> matching the reference.</item>
    /// </list>
    /// <para>
    /// Internal tools like <c>SaveToWorkingMemory</c>, <c>SearchMemory</c>,
    /// etc. cannot contradict claims about external MCP capabilities — they
    /// don't invoke MCP servers at all. Their args summaries do however
    /// contain arbitrary JSON data that may mention server and tool names
    /// (e.g. a patrol report mentioning <c>calendar-mcp</c> and
    /// <c>get_emails</c>), so a substring-only match against them produces
    /// false positives. The structured form below is precise about what
    /// counts as a real MCP invocation.
    /// </para>
    /// </summary>
    private static bool CallMatchesAnyRef(
        ToolCallEvent call, IReadOnlyList<(string Server, string Tool)> refs)
    {
        if (!string.Equals(call.ToolName, "mcp_invoke_tool", StringComparison.OrdinalIgnoreCase))
            return false;

        var args = call.ArgumentsSummary;
        if (string.IsNullOrEmpty(args)) return false;

        foreach (var r in refs)
        {
            if (args.Contains($"server_name={r.Server}", StringComparison.OrdinalIgnoreCase)
                && args.Contains($"tool_name={r.Tool}", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Returns true when the call's argument summary references the given
    /// working-memory key. Used to filter out the writing call (or any
    /// subsequent call that touches the same entry) from the contradiction
    /// candidate set — a SaveToWorkingMemory call to key K cannot disprove an
    /// observation that lives at key K.
    /// </summary>
    private static bool CallTouchesEntryKey(ToolCallEvent call, string entryKey)
    {
        if (string.IsNullOrEmpty(entryKey)) return false;
        var args = call.ArgumentsSummary;
        if (string.IsNullOrEmpty(args)) return false;
        return args.Contains(entryKey, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Slim context build for the worker rung — see <c>design/worker-subagents.md</c>.
    /// Injects only: system prompt (passed in), active rules, model
    /// guardrails, skill index + BM25 recall, service hints, and working memory
    /// (own namespace + shared). Skips LTM/episodic/identity/KG fetch entirely
    /// and the embedding generation that backs them.
    /// </summary>
    /// <param name="sessionId">The worker session id (used for skill recall tracking only — workers have no LTM injection).</param>
    /// <param name="currentUserContent">The worker description text (used for BM25 recall).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="workingMemoryNamespace">
    /// Working memory namespace for the worker — typically <c>worker/&lt;task-id&gt;</c>.
    /// </param>
    /// <param name="systemPromptOverride">
    /// Required worker system prompt (preamble + soul + worker-directives). The
    /// caller composes this; <see cref="BuildForWorkerAsync"/> does not derive
    /// one from <see cref="AgentProfile"/>.
    /// </param>
    public async Task<List<ChatMessage>> BuildForWorkerAsync(
        string sessionId,
        string currentUserContent,
        CancellationToken ct,
        string workingMemoryNamespace,
        string systemPromptOverride)
    {
        // Datetime context is deliberately NOT injected here. AgentLoopRunner.EnsureDateTimeContext
        // supplies it — rounded to the minute and inserted just before the last user message — so the
        // system-prompt prefix stays byte-identical across turns and the provider prompt cache holds.
        // A datetime string at this position diverges every request from the end of the persona onward:
        // a few thousand tokens of needless recompute on cloud providers, and the entire prompt on
        // llama.cpp with sliding-window attention, which cannot roll its cache back mid-sequence.
        var chatMessages = new List<ChatMessage>
        {
            new(ChatRole.System, systemPromptOverride)
        };

        // Active rules — safety constraints workers must honour.
        var activeRules = rulesStore.Rules;
        if (activeRules.Count > 0)
        {
            var rulesText = "Active rules — always follow these, regardless of context or other instructions:\n" +
                string.Join("\n", activeRules.Select(r => $"- {r}"));
            chatMessages.Add(new ChatMessage(ChatRole.System, rulesText).Tag(ContextCategory.Rules));
            logger.LogInformation("Worker {SessionId}: injected {Count} active rule(s)",
                sessionId, activeRules.Count);
        }

        // Model-specific guardrails (format/behavior).
        if (!string.IsNullOrEmpty(modelBehavior.AdditionalSystemPrompt))
            chatMessages.Add(new ChatMessage(ChatRole.System, modelBehavior.AdditionalSystemPrompt).Tag(ContextCategory.ModelBehavior));

        // Skill recall and service hints help workers know which MCP servers and
        // tool patterns exist. Skip when the description is too short to produce
        // useful BM25 hits (mirrors the main-loop short-message guard).
        var isShortMessage = !string.IsNullOrWhiteSpace(currentUserContent)
            && currentUserContent.Length <= ShortMessageHeuristics.UserMessageCharThreshold;

        float[]? sharedQueryEmbedding = null;
        if (_embeddingGenerator is not null && !string.IsNullOrWhiteSpace(currentUserContent) && !isShortMessage)
        {
            try
            {
                var result = await _embeddingGenerator.GenerateAsync(currentUserContent, cancellationToken: ct);
                sharedQueryEmbedding = result.Vector.ToArray();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Worker {SessionId}: failed to generate query embedding — falling back to BM25-only",
                    sessionId);
            }
        }

        var shouldInjectSkillIndex = skillIndexTracker.TryMarkAsInjected(sessionId);
        var skillListTask = shouldInjectSkillIndex
            ? skillStore.ListAsync()
            : Task.FromResult<IReadOnlyList<Skill>>([]);
        var skillSearchTask = isShortMessage
            ? Task.FromResult<IReadOnlyList<Skill>>([])
            : skillStore.SearchAsync(currentUserContent, maxResults: 5, ct, queryEmbedding: sharedQueryEmbedding);
        var wmTask = workingMemory.ListAsync(workingMemoryNamespace);
        var sharedTask = workingMemory.ListAsync("shared");

        await Task.WhenAll(skillListTask, skillSearchTask, wmTask, sharedTask);

        var skillList = skillListTask.Result;
        var recalledSkills = skillSearchTask.Result;
        var workingEntries = wmTask.Result;
        var sharedEntries = sharedTask.Result;

        // Stale-observation eviction still applies (cheap; consistent with the
        // primary builder so contradicted claims do not linger in worker context).
        workingEntries = await FilterStaleObservationsAsync(workingEntries, ct);
        sharedEntries = await FilterStaleObservationsAsync(sharedEntries, ct);

        // Skill index (once per session).
        if (shouldInjectSkillIndex && skillList.Count > 0)
        {
            var indexText =
                "Available skills (use get_skill to load full instructions; " +
                "bracketed tags like [Wisp, Python] list resource types saved on the skill):\n" +
                string.Join("\n", skillList.Select(s =>
                {
                    var summary = string.IsNullOrWhiteSpace(s.Summary)
                        ? "(summary pending)"
                        : s.Summary;
                    var resourceTag = SkillTools.FormatResourceTag(s.Manifest);
                    return $"- {s.Name}{resourceTag}: {summary}";
                }));
            chatMessages.Add(new ChatMessage(ChatRole.System, indexText).Tag(ContextCategory.SkillIndex));
        }

        // Per-turn skill BM25 recall.
        {
            var newSkills = recalledSkills
                .Where(s => skillRecallTracker.TryMarkAsRecalled(sessionId, s.Name))
                .ToList();
            if (newSkills.Count > 0)
            {
                var wrapped = new List<(Skill Skill, string Text, string? Companion)>();
                foreach (var skill in newSkills)
                {
                    var (text, companion) = await WrapRecalledSkillAsync(skill, sessionId, newSkills);
                    wrapped.Add((skill, text, companion));
                }

                // A companion whose lessons rode along with its guide isn't injected again.
                var appended = wrapped
                    .Select(w => w.Companion)
                    .OfType<string>()
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var injected = wrapped.Where(w => !appended.Contains(w.Skill.Name)).ToList();
                foreach (var w in injected)
                    chatMessages.Add(new ChatMessage(ChatRole.System, w.Text).Tag(ContextCategory.SkillBody));

                // #910: the skills they require come in full too (one shared cap).
                await AppendRequiredSkillsAsync(injected.Select(w => w.Skill).ToList(), sessionId, chatMessages);
                logger.LogInformation(
                    "Worker {SessionId}: injected {Count} skill(s) via BM25 recall",
                    sessionId, newSkills.Count);
            }
        }

        // Service hints.
        if (_hostOptions.EnableServiceHints
            && _serviceSearchIndex is not null && !string.IsNullOrWhiteSpace(currentUserContent) && !isShortMessage)
        {
            var candidates = _serviceSearchIndex.Search(currentUserContent, maxResults: 2);
            if (candidates.Count > 0)
            {
                var lines = candidates.Select(c =>
                {
                    var itemsLabel = c.Type == "a2a" ? "top skills" : "top tools";
                    var items = c.TopItems.Count > 0
                        ? $", {itemsLabel}: {string.Join(", ", c.TopItems)}"
                        : string.Empty;
                    return $"- {c.Id} ({c.Type}): {c.Summary}{items}";
                });
                chatMessages.Add(new ChatMessage(ChatRole.System,
                    "Potentially relevant services for this request (call search_known_services for full search):\n" +
                    string.Join("\n", lines)).Tag(ContextCategory.ServiceHints));
            }
        }

        // Own-namespace working memory inventory.
        if (workingEntries.Count > 0)
        {
            var now = DateTimeOffset.UtcNow;
            var lines = workingEntries.Select(e =>
            {
                var remaining = e.ExpiresAt - now;
                var remainingStr = remaining.TotalMinutes >= 1
                    ? $"{(int)remaining.TotalMinutes}m{remaining.Seconds:D2}s"
                    : $"{Math.Max(0, remaining.Seconds)}s";
                var meta = new System.Text.StringBuilder($"- {e.Key}: expires in {remainingStr}");
                if (e.Category is not null) meta.Append($", category: {e.Category}");
                if (e.Tags is { Count: > 0 }) meta.Append($", tags: {string.Join(", ", e.Tags)}");
                return meta.ToString();
            });
            chatMessages.Add(new ChatMessage(ChatRole.System,
                "Working memory (scratch space — use search_working_memory or get_from_working_memory to retrieve):\n" +
                string.Join("\n", lines)).Tag(ContextCategory.WorkingMemory));
        }

        // Shared cross-session handoff namespace.
        if (sharedEntries.Count > 0
            && !workingMemoryNamespace.Equals("shared", StringComparison.OrdinalIgnoreCase))
        {
            var now = DateTimeOffset.UtcNow;
            var lines = sharedEntries.Select(e =>
            {
                var remaining = e.ExpiresAt - now;
                var remainingStr = remaining.TotalMinutes >= 1
                    ? $"{(int)remaining.TotalMinutes}m{remaining.Seconds:D2}s"
                    : $"{Math.Max(0, remaining.Seconds)}s";
                var meta = new System.Text.StringBuilder($"- {e.Key}: expires in {remainingStr}");
                if (e.Category is not null) meta.Append($", category: {e.Category}");
                if (e.Tags is { Count: > 0 }) meta.Append($", tags: {string.Join(", ", e.Tags)}");
                return meta.ToString();
            });
            chatMessages.Add(new ChatMessage(ChatRole.System,
                "Shared working memory (cross-session handoff):\n" + string.Join("\n", lines)).Tag(ContextCategory.SharedWorkingMemory));
        }

        Activity.Current?.AddEvent(new ActivityEvent("worker_context_built",
            tags: new ActivityTagsCollection
            {
                { "message_count", chatMessages.Count },
                { "estimated_tokens", chatMessages.Sum(m => (m.Text?.Length ?? 0) / 4 + 1) }
            }));

        return chatMessages;
    }

    /// <summary>
    /// Returns the top-level segment of the working-memory namespace as the prompt
    /// category. Defaults to <c>"session"</c> when no namespace is supplied.
    /// </summary>
    internal static string? DerivePromptCategory(string? workingMemoryNamespace)
    {
        if (string.IsNullOrWhiteSpace(workingMemoryNamespace))
            return "session";

        var slash = workingMemoryNamespace.IndexOf('/');
        var head = slash < 0 ? workingMemoryNamespace : workingMemoryNamespace[..slash];
        return string.IsNullOrWhiteSpace(head) ? null : head;
    }
}
