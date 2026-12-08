using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RockBot.Host;

namespace RockBot.Memory;

/// <summary>
/// LLM-callable tools for managing long-term agent memory.
/// Methods are discovered by <c>AIFunctionFactory.Create</c> and exposed to the LLM.
/// Registered as a singleton so <see cref="AIFunction"/> instances are built once.
/// </summary>
public sealed class MemoryTools
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Extraction-specific instructions appended after the shared memory-rules.md content.
    /// Covers only what is unique to the save/enrich scenario.
    /// </summary>
    private const string ExtractionSpecificPrompt = """
        You are a memory extraction assistant. Your job is to take a piece of information
        and expand it into one or more well-structured, easily searchable memory entries,
        following the memory rules above.

        Additional rules for extraction:
        - Split compound facts into separate entries — one distinct fact per entry.
        - Caller-supplied category and tags are hints — use them as a starting point
          but improve or override them as needed.

        For each entry, assign an importance score (0.0 to 1.0) reflecting how critical
        the information is for the agent's long-term effectiveness:
          0.2–0.3: Minor detail, mentioned in passing
          0.4–0.5: Routine fact, useful but not critical
          0.6–0.7: Significant decision, preference, or recurring topic
          0.8–0.9: Core project decision or deeply important context
          0.95:    Maximum — foundational to the user's identity or primary work

        Return ONLY a valid JSON array of objects. No markdown, no explanation, no
        code fences — just the raw JSON array. Each object must have these fields:
          "content"    : string
          "category"   : string or null
          "tags"       : array of strings
          "importance" : number (0.0 to 1.0)
          "metadata"   : object (optional) — string-to-string map. May include the
                         well-known subject-time keys "subjectTime",
                         "subjectTimeStart", "subjectTimeEnd" when confident about
                         when the thing the fact is about actually happened
                         (see the "Subject-time vs. agent-time" section in the
                         memory rules above). Omit this field entirely when no
                         well-known metadata applies.

        If the content contains nothing worth saving as a durable memory, return: []
        """;

    /// <summary>
    /// Registered name of the save tool. A constant because code outside this class
    /// matches <see cref="Microsoft.Extensions.AI.FunctionCallContent"/> against it —
    /// <c>AgentLoopRunner.SavedMemoryThisTurn</c> backs the memory-summary guard (#383).
    /// A rename that missed that site would silently disable the guard, so the two are
    /// bound at compile time rather than by convention.
    /// </summary>
    public const string SaveMemoryToolName = "save_memory";

    /// <summary>
    /// What a successful <c>save_memory</c> returns. The entries are filed in the background, but
    /// that is the normal path, not a pending state: the old "Memory save queued." made the agent
    /// tell the user every save was unconfirmed (#934).
    /// </summary>
    public const string SavedResult =
        "Memory saved. It is filed into searchable entries in the background, the normal way saving " +
        "works: treat it as stored, and don't tell the user it is queued or unconfirmed.";

    /// <summary>
    /// Registered name of the search tool. A constant for the same reason as
    /// <see cref="SaveMemoryToolName"/> — <c>InboundA2AToolSet</c> selects this tool by
    /// name to expose read-only recall to inbound A2A tasks.
    /// </summary>
    public const string SearchMemoryToolName = "search_memory";

    /// <summary>Registered name of the in-place tag edit tool.</summary>
    public const string EditMemoryTagsToolName = "edit_memory_tags";

    /// <summary>
    /// Tags that carry meaning for the framework rather than for search, so the tag edit tool
    /// will not add or remove them. <c>correction</c> makes a feedback entry win contradictions
    /// as a user correction; <c>kind=observation</c> marks an entry for observation eviction.
    /// Letting the model toggle either would let it re-rank its own inferences as user facts,
    /// or rescue an observation from its scheduled re-check.
    /// </summary>
    private static readonly string[] SystemManagedTags =
    [
        FeedbackMemoryCategories.UserCorrectionTag,
        ObservationLanguageDetector.ObservationTag,
    ];

    private readonly ILongTermMemory _memory;
    private readonly ILlmClient _llmClient;
    private readonly IMemoryContradictionDetector? _contradictionDetector;
    private readonly IMemoryDeduplicator? _deduplicator;
    private readonly ILogger<MemoryTools> _logger;
    private readonly IList<AITool> _tools;
    private readonly string _extractionSystemPrompt;

    public MemoryTools(
        ILongTermMemory memory,
        ILlmClient llmClient,
        IOptions<AgentProfileOptions> profileOptions,
        ILogger<MemoryTools> logger,
        IMemoryContradictionDetector? contradictionDetector = null,
        IMemoryDeduplicator? deduplicator = null)
    {
        _memory = memory;
        _llmClient = llmClient;
        _contradictionDetector = contradictionDetector;
        _deduplicator = deduplicator;
        _logger = logger;

        // Load shared memory rules and prepend to the extraction prompt
        var rulesPath = ResolvePath("memory-rules.md", profileOptions.Value.BasePath);
        var memoryRules = File.Exists(rulesPath) ? File.ReadAllText(rulesPath) : string.Empty;
        _extractionSystemPrompt = string.IsNullOrEmpty(memoryRules)
            ? ExtractionSpecificPrompt
            : memoryRules + "\n\n---\n\n" + ExtractionSpecificPrompt;

        // Tool names are pinned to snake_case rather than inherited from the method
        // names: every prompt and directive in the repo refers to them that way, and
        // pointing the model at a name it cannot call is what produced issue #493.
        // Build AIFunction instances once at construction (singleton)
        _tools =
        [
            AIFunctionFactory.Create(SaveMemory,
                new AIFunctionFactoryOptions { Name = SaveMemoryToolName }),
            AIFunctionFactory.Create(SearchMemory,
                new AIFunctionFactoryOptions { Name = SearchMemoryToolName }),
            AIFunctionFactory.Create(EditMemory,
                new AIFunctionFactoryOptions { Name = "edit_memory" }),
            AIFunctionFactory.Create(EditMemoryTags,
                new AIFunctionFactoryOptions { Name = EditMemoryTagsToolName }),
            AIFunctionFactory.Create(DeleteMemory,
                new AIFunctionFactoryOptions { Name = "delete_memory" }),
            AIFunctionFactory.Create(UpdateMemoryImportance,
                new AIFunctionFactoryOptions { Name = "update_memory_importance" })
        ];
    }

    private static string ResolvePath(string path, string basePath)
    {
        if (Path.IsPathRooted(path)) return path;
        var baseDir = Path.IsPathRooted(basePath)
            ? basePath
            : Path.Combine(AppContext.BaseDirectory, basePath);
        return Path.Combine(baseDir, path);
    }

    /// <summary>
    /// Returns the <see cref="AIFunction"/> instances for use in <see cref="ChatOptions.Tools"/>.
    /// </summary>
    public IList<AITool> Tools => _tools;

    [Description("DURABLE store — saved facts survive restarts and are recalled in future sessions. " +
                 "Use it for user preferences, learned patterns, and decisions worth remembering days " +
                 "from now; for this-conversation payloads with a minutes-long TTL use " +
                 "save_to_working_memory instead. " +
                 "Save an important fact, user preference, or learned pattern to long-term memory. " +
                 "Returns immediately — the actual enrichment happens in the background, which is the " +
                 "normal way saving works: a successful call means the memory is saved, so report it as " +
                 "saved without saying it is queued, pending or unconfirmed. " +
                 "The system will automatically expand the content into focused, keyword-rich entries. " +
                 "Pass a natural-language description; no pre-structuring needed. " +
                 "Reserved categories — 'feedback/...' (feedback rules and corrections) and " +
                 "'claim/capability/...' (capability claims) — bypass expansion and persist " +
                 "the content verbatim under the supplied category for the contradiction detector.")]
    public Task<string> SaveMemory(
        [Description("The content to remember — can be a natural-language sentence or a compound fact")] string content,
        [Description("Optional category hint (e.g. 'user-preferences/pets')")] string? category = null,
        [Description("Optional comma-separated tags hint")] string? tags = null,
        [Description("Where the fact came from: 'user' (the user said or confirmed it), 'tool:<name>' " +
                     "(read from that tool's result, e.g. 'tool:web_browse'), or 'inferred' (your own " +
                     "conclusion, e.g. from search snippets or a page you could not fully read).")] string? source = null)
    {
        _logger.LogInformation("Tool call: SaveMemory (queuing background task) content={Content}, category={Category}, source={Source}",
            content, category, source);

        var normalizedSource = MemoryProvenance.Normalize(source);
        var sourceHint = source is not null && normalizedSource is null
            ? $" Source '{source}' was not recognised and was dropped; use user, tool:<name> or inferred."
            : string.Empty;

        // Phase 2 soft gate — capability-claim language is flagged as an observation
        // (write proceeds; the appended observation tag rides through to the persisted entry).
        var (augmentedTags, hint) = ApplyObservationSoftGate(content, tags);

        // Phase 3: scoped categories (feedback/* and claim/capability/*) are contracts,
        // not hints. The default LLM extraction pass freely rewrites the category, which
        // would defeat the contradiction detector's narrow-scope rule. Save scoped writes
        // direct so the category and content survive verbatim.
        if (IsScopedCategory(category))
        {
            _ = Task.Run(() => SaveScopedDirectAsync(content, category!, augmentedTags, normalizedSource));
            return Task.FromResult($"{SavedResult}{hint}{sourceHint}");
        }

        _ = Task.Run(() => SaveMemoryBackgroundAsync(content, category, augmentedTags, normalizedSource));

        return Task.FromResult($"{SavedResult}{hint}{sourceHint}");
    }

    private static bool IsScopedCategory(string? category) =>
        FeedbackMemoryCategories.IsFeedbackMemory(category)
        || CapabilityClaimCategories.IsCapabilityClaim(category);

    /// <summary>
    /// Direct save path for scoped categories — bypasses LLM extraction so the caller's
    /// category and tags are preserved exactly. The contradiction detector still runs.
    /// </summary>
    private async Task SaveScopedDirectAsync(string content, string category, string? tags, string? source)
    {
        try
        {
            var entry = new MemoryEntry(
                Id: Guid.NewGuid().ToString("N")[..12],
                Content: content,
                Category: category,
                Tags: ParseTagsList(tags) ?? [],
                CreatedAt: DateTimeOffset.UtcNow,
                Metadata: MemoryProvenance.With(null, source));

            var resolved = await ApplyContradictionResolutionAsync(entry);
            await _memory.SaveAsync(resolved);

            _logger.LogInformation(
                "MemoryTools: scoped direct save {Id} ({Category}, superseded={Superseded}): {Content}",
                resolved.Id, resolved.Category, resolved.SupersededBy ?? "no", resolved.Content);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MemoryTools: scoped direct save failed for content: {Content}", content);
        }
    }

    private static (string? Tags, string Hint) ApplyObservationSoftGate(string content, string? tags)
    {
        var existing = ParseTagsList(tags);
        var (gated, hint) = ObservationLanguageDetector.ApplySoftGate(content, existing);
        if (gated is null || gated.Count == 0)
            return (tags, hint);

        // Re-serialise to the comma-separated string the background path expects.
        return (string.Join(",", gated), hint);
    }

    private static IReadOnlyList<string>? ParseTagsList(string? tags) =>
        string.IsNullOrWhiteSpace(tags)
            ? null
            : tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    [Description($"{RecallTools.DurableHeadline} — DURABLE cross-session knowledge: facts, preferences, " +
                 "and patterns saved with save_memory, which survive restarts. " +
                 "Use query for keyword search and category to scope to a knowledge area " +
                 "(prefix match, so 'project-context' also matches 'project-context/rockbot'). " +
                 "Omit query to browse: results are the most recently reinforced entries in scope, " +
                 "followed by the full category taxonomy so you can discover what categories exist " +
                 "before narrowing. " +
                 "Set mode='regex' when you know the literal token (file path, id, version, exact phrase); " +
                 "otherwise leave mode='hybrid' (default) for semantic/keyword search. " +
                 "This searches what you CONCLUDED and chose to keep, not what was said. " +
                 $"Sibling recall tool — {RecallTools.TryWorking}.")]
    public async Task<string> SearchMemory(
        [Description("Optional keyword (hybrid mode) or .NET regex pattern (regex mode) to search for. Omit to browse and see the category taxonomy.")] string? query = null,
        [Description("Optional category prefix to filter by (e.g. 'user-preferences'). Matches the category and its children.")] string? category = null,
        [Description("Search backend: 'hybrid' (default, BM25 + optional vector) or 'regex' (case-insensitive .NET regex against memory path name and content)")] string? mode = null)
    {
        _logger.LogInformation("Tool call: SearchMemory(query={Query}, category={Category}, mode={Mode})", query, category, mode);

        if (!TryParseMode(mode, out var parsedMode))
            return $"Unknown search mode '{mode}'. Use 'hybrid' or 'regex'.";

        var trimmedQuery = string.IsNullOrWhiteSpace(query) ? null : query.Trim();

        var criteria = new MemorySearchCriteria(
            Query: trimmedQuery,
            Category: string.IsNullOrWhiteSpace(category) ? null : category.Trim(),
            Mode: parsedMode);

        IReadOnlyList<MemoryEntry> results;
        try
        {
            results = await _memory.SearchAsync(criteria);
        }
        catch (MemorySearchException ex)
        {
            _logger.LogInformation("SearchMemory rejected by backend: {Message}", ex.Message);
            // The search did not run: report it in RockBot's error envelope so the loop counts a
            // failed call (and a regex timeout as a timeout, #762) rather than a successful one.
            return $"Error: {ex.Message}";
        }

        _logger.LogInformation("SearchMemory returned {Count} results", results.Count);

        // A query-less call is a browse, which is what the folded-in list_categories tool served.
        // Append the taxonomy so `search_memory()` with no arguments still answers "how is
        // knowledge organised here?" — including when the category filter matched nothing.
        var taxonomy = trimmedQuery is null ? await BuildCategorySummaryAsync() : null;

        if (results.Count == 0)
        {
            // A query-less browse that comes back empty is "this store is empty", not a failed
            // lookup, and the taxonomy already tells the model what exists — pointing it at the
            // sibling store there would be noise. A *query* that matches nothing is the
            // mis-routed case worth recovering from.
            var none = "No memories found matching the search criteria.";
            if (trimmedQuery is not null)
                none += $" {RecallTools.LookElsewhere(RecallTools.DurableMemory)}";

            return taxonomy is null ? none : $"{none}\n\n{taxonomy}";
        }

        var sb = new StringBuilder();
        sb.AppendLine($"Found {results.Count} memory entries:");
        sb.AppendLine();

        foreach (var entry in results)
        {
            var age = FormatAge(entry);
            var dates = FormatDates(entry);
            var subject = FormatSubjectTime(entry.Metadata);
            var source = MemoryProvenance.Get(entry.Metadata) is { } s ? $", source={s}" : "";
            sb.AppendLine($"- [{entry.Id}] ({entry.Category ?? "uncategorized"}, importance={entry.ImportanceScore:F2}, {age}, {dates}{source}){subject}: {entry.Content}");
            if (entry.Tags.Count > 0)
                sb.AppendLine($"  Tags: {string.Join(", ", entry.Tags)}");
        }

        if (taxonomy is not null)
        {
            sb.AppendLine();
            sb.AppendLine(taxonomy);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Renders the full category taxonomy appended to query-less <see cref="SearchMemory"/> calls.
    /// This is the surface the standalone <c>list_categories</c> tool used to provide; it is the
    /// whole taxonomy, not just the categories present in the current result page, so the model can
    /// still discover categories it did not match. Returns <c>null</c> when no categories exist.
    /// </summary>
    private async Task<string?> BuildCategorySummaryAsync()
    {
        IReadOnlyList<string> categories;
        try
        {
            categories = await _memory.ListCategoriesAsync();
        }
        catch (Exception ex)
        {
            // The taxonomy is a convenience facet — never fail the search over it.
            _logger.LogWarning(ex, "SearchMemory: failed to load category taxonomy");
            return null;
        }

        if (categories.Count == 0)
            return null;

        var sb = new StringBuilder();
        sb.Append("Memory categories (").Append(categories.Count).AppendLine("):");
        foreach (var cat in categories)
            sb.Append("- ").AppendLine(cat);

        return sb.ToString().TrimEnd();
    }

    private static bool TryParseMode(string? mode, out MemorySearchMode parsed)
    {
        if (string.IsNullOrWhiteSpace(mode))
        {
            parsed = MemorySearchMode.Hybrid;
            return true;
        }

        if (Enum.TryParse(mode.Trim(), ignoreCase: true, out parsed))
            return true;

        parsed = MemorySearchMode.Hybrid;
        return false;
    }

    private static string FormatAge(MemoryEntry e)
    {
        var now = DateTimeOffset.UtcNow;
        var firstDays = (int)(now - e.CreatedAt).TotalDays;
        var lastDays = (int)(now - e.LastSeenAt).TotalDays;

        if (e.ReinforcementCount <= 1)
        {
            return firstDays switch
            {
                0 => "first seen today",
                1 => "first seen 1 day ago",
                _ => $"first seen {firstDays} days ago"
            };
        }

        var firstStr = firstDays < 30 ? $"{firstDays}d ago" : e.CreatedAt.ToString("yyyy-MM");
        var lastStr = lastDays < 1 ? "today" : e.LastSeenAt.ToString("yyyy-MM-dd");
        return $"seen {e.ReinforcementCount}× from {firstStr} to {lastStr}";
    }

    /// <summary>
    /// Absolute created/updated dates, so a recalled plan or status note can be weighed by
    /// when it was written rather than read as current (issue #668).
    /// </summary>
    internal static string FormatDates(MemoryEntry e)
    {
        var created = $"created {e.CreatedAt.UtcDateTime:yyyy-MM-dd}";
        return e.UpdatedAt is { } updated && updated != default
            ? $"{created}, updated {updated.UtcDateTime:yyyy-MM-dd}"
            : created;
    }

    private static string FormatSubjectTime(IReadOnlyDictionary<string, string>? meta)
    {
        if (meta is null) return string.Empty;
        if (meta.TryGetValue("subjectTime", out var t) && !string.IsNullOrWhiteSpace(t))
            return $" (subject: {t})";
        meta.TryGetValue("subjectTimeStart", out var s);
        meta.TryGetValue("subjectTimeEnd", out var e);
        if (!string.IsNullOrWhiteSpace(s) || !string.IsNullOrWhiteSpace(e))
            return $" (subject: {s ?? "?"}..{e ?? "?"})";
        return string.Empty;
    }

    [Description("Correct part of an existing memory entry in place, leaving the rest of it and all of its " +
                 "history untouched. Find the ID first by calling SearchMemory — IDs appear in brackets, " +
                 "e.g. [abc123]. Use this rather than delete_memory + save_memory whenever a fact is mostly " +
                 "right: deleting and re-saving mints a new entry that has been seen once, discarding how long " +
                 "the fact has been known and how many times it was reinforced. " +
                 "old_string must match the entry's content exactly; if it appears more than once the edit is " +
                 "refused, so include more surrounding text or set replace_all.")]
    public async Task<string> EditMemory(
        [Description("The ID of the memory entry to edit (from SearchMemory results, shown in brackets)")] string id,
        [Description("Exact text to find inside the entry's content — copy it verbatim from the search result")] string old_string,
        [Description("Replacement text. Pass an empty string to delete the matched text.")] string new_string,
        [Description("Replace every occurrence instead of refusing an ambiguous match. Default false.")] bool replace_all = false)
    {
        _logger.LogInformation("Tool call: EditMemory(id={Id}, replaceAll={ReplaceAll})", id, replace_all);

        var result = await _memory.EditAsync(id, old_string ?? string.Empty, new_string ?? string.Empty, replace_all);

        if (!result.IsSuccess)
        {
            _logger.LogInformation("EditMemory refused for {Id}: {Error}", id, result.Error);
            return $"Edit failed on memory entry '{id}': {result.Error}";
        }

        var plural = result.ReplacementCount == 1 ? "occurrence" : "occurrences";
        return $"Edited memory entry '{id}' — replaced {result.ReplacementCount} {plural} " +
               $"({result.OldLength} → {result.NewLength} characters). " +
               "Its id, age, and reinforcement history are unchanged.";
    }

    [Description("Add or remove tags on an existing memory entry in place, keeping its id, content, category, " +
                 "age, and reinforcement history. Tags are part of what search matches on, so when a correction " +
                 "(e.g. via edit_memory) makes a tag wrong, fix the tag too — otherwise the entry keeps matching " +
                 "searches for the thing it no longer says. Find the ID first by calling SearchMemory — IDs appear " +
                 "in brackets, e.g. [abc123], and current tags are listed under each result. " +
                 "Name only the tags to change; you do not need to restate the existing list. " +
                 "Use this rather than delete_memory + save_memory, which resets the entry's history.")]
    public async Task<string> EditMemoryTags(
        [Description("The ID of the memory entry to edit (from SearchMemory results, shown in brackets)")] string id,
        [Description("Optional comma-separated tags to add, e.g. 'claude-haiku-5-5,routing'")] string? add = null,
        [Description("Optional comma-separated tags to remove (case-insensitive), e.g. 'claude-sonnet-5-5'")] string? remove = null)
    {
        _logger.LogInformation("Tool call: EditMemoryTags(id={Id}, add={Add}, remove={Remove})", id, add, remove);

        var addList = ParseTagsList(add) ?? [];
        var removeList = ParseTagsList(remove) ?? [];

        var reserved = addList.Concat(removeList)
            .Where(t => SystemManagedTags.Contains(t, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (reserved.Count > 0)
        {
            return $"Tag edit failed on memory entry '{id}': {FormatTagList(reserved)} " +
                   (reserved.Count == 1 ? "is a system-managed tag" : "are system-managed tags") +
                   " and cannot be added or removed with this tool. Nothing was changed.";
        }

        var result = await _memory.EditTagsAsync(id, addList, removeList);

        if (!result.IsSuccess)
        {
            _logger.LogInformation("EditMemoryTags refused for {Id}: {Error}", id, result.Error);
            return $"Tag edit failed on memory entry '{id}': {result.Error}";
        }

        var sb = new StringBuilder();
        if (result.IsNoOp)
            sb.Append($"No change to tags on memory entry '{id}': {FormatTagList(result.Before)}.");
        else
            sb.Append($"Updated tags on memory entry '{id}': {FormatTagList(result.Before)} → {FormatTagList(result.After)}.");

        if (result.Added.Count > 0)
            sb.Append($" Added: {string.Join(", ", result.Added)}.");
        if (result.Removed.Count > 0)
            sb.Append($" Removed: {string.Join(", ", result.Removed)}.");
        if (result.AlreadyPresent.Count > 0)
            sb.Append($" Already present: {string.Join(", ", result.AlreadyPresent)}.");
        if (result.NotPresent.Count > 0)
            sb.Append($" Not present, so not removed: {string.Join(", ", result.NotPresent)}.");

        if (!result.IsNoOp)
            sb.Append(" Its id, content, age, and reinforcement history are unchanged.");

        return sb.ToString();
    }

    private static string FormatTagList(IReadOnlyList<string> tags) =>
        tags.Count == 0 ? "[]" : $"[{string.Join(", ", tags)}]";

    [Description("Delete a memory entry by its ID. Use this to remove facts that are wrong, outdated, or " +
                 "superseded in full. Find the ID first by calling SearchMemory — IDs appear in brackets, " +
                 "e.g. [abc123]. " +
                 "This removes it from recall; the entry is archived, not destroyed. " +
                 "To correct part of a fact, use EditMemory instead — deleting and re-saving destroys the " +
                 "entry's age and reinforcement history.")]
    public async Task<string> DeleteMemory(
        [Description("The ID of the memory entry to delete (from SearchMemory results)")] string id)
    {
        _logger.LogInformation("Tool call: DeleteMemory(id={Id})", id);

        var existing = await _memory.GetAsync(id);
        if (existing is null)
        {
            _logger.LogWarning("DeleteMemory: entry {Id} not found", id);
            return $"No memory entry found with id '{id}'. Use SearchMemory to find the correct ID.";
        }

        // Archive rather than delete. The model reaches this tool on its own judgement about a
        // fact it cannot re-derive, and it is wrong often enough that the cost of being wrong
        // should be lost recall until someone notices, not the fact itself. Hard deletion is
        // left to the retention purge, which runs on a delay long enough to catch it.
        await _memory.ArchiveAsync(id, "deleted by agent tool");

        _logger.LogInformation("Archived memory entry {Id} ({Category}) via DeleteMemory: {Content}",
            id, existing.Category ?? "(none)", existing.Content);

        return $"Archived memory entry '{id}' (recoverable by an operator until the retention purge): " +
               $"\"{existing.Content}\"";
    }

    [Description("Adjust the importance score of an existing memory entry. Use this when user feedback " +
                 "or new context reveals a memory is more or less important than originally scored. " +
                 "Find the ID first by calling SearchMemory — IDs appear in brackets, e.g. [abc123].")]
    public async Task<string> UpdateMemoryImportance(
        [Description("The ID of the memory entry to update (from SearchMemory results)")] string id,
        [Description("New importance score from 0.0 (trivial) to 1.0 (critical)")] float importance)
    {
        _logger.LogInformation("Tool call: UpdateMemoryImportance(id={Id}, importance={Importance})", id, importance);

        var existing = await _memory.GetAsync(id);
        if (existing is null)
        {
            _logger.LogWarning("UpdateMemoryImportance: entry {Id} not found", id);
            return $"No memory entry found with id '{id}'. Use SearchMemory to find the correct ID.";
        }

        var clamped = Math.Clamp(importance, 0f, 1f);
        var updated = existing with
        {
            ImportanceScore = clamped,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        await _memory.SaveAsync(updated);

        _logger.LogInformation("Updated importance for {Id} from {Old:F2} to {New:F2}: {Content}",
            id, existing.ImportanceScore, clamped, existing.Content);

        return $"Updated importance for '{id}' from {existing.ImportanceScore:F2} to {clamped:F2}: \"{existing.Content}\"";
    }

    /// <summary>
    /// Background worker for <see cref="SaveMemory"/>. Calls the LLM to enrich
    /// the raw content into well-structured entries, then persists them.
    /// </summary>
    private async Task SaveMemoryBackgroundAsync(string content, string? category, string? tags, string? source)
    {
        try
        {
            // The caller's source applies to every entry the extraction produces.
            var entries = await ExpandToMemoryEntriesAsync(content, category, tags);
            if (source is not null)
                entries = entries.Select(e => e with { Metadata = MemoryProvenance.With(e.Metadata, source) }).ToList();
            var tally = new MemorySaveTally();

            foreach (var entry in entries)
            {
                var resolved = await ApplyContradictionResolutionAsync(entry);

                // The single largest source of duplicate entries in a live corpus: the same fact
                // restated across sessions, extracted afresh each time, and saved as a new entry
                // for consolidation to merge back together later. Reinforcing what is already
                // there is both cheaper and truer — the reinforcement count finally means what
                // it says.
                if (_deduplicator is not null)
                {
                    var outcome = await _deduplicator.SaveOrReinforceAsync(resolved);
                    tally.Record(outcome);

                    if (outcome.Action == MemorySaveAction.Created)
                        _logger.LogInformation("Background save: {Id} ({Category}): {Content}",
                            resolved.Id, resolved.Category ?? "(none)", resolved.Content);
                    else
                        _logger.LogInformation("Background save {Action} existing entry {Id}: {Content}",
                            outcome.Action.ToString().ToLowerInvariant(), outcome.Id, resolved.Content);
                }
                else
                {
                    await _memory.SaveAsync(resolved);
                    tally.Record(new MemorySaveOutcome(MemorySaveAction.Created, resolved.Id));
                    _logger.LogInformation("Background save: {Id} ({Category}): {Content}",
                        resolved.Id, resolved.Category ?? "(none)", resolved.Content);
                }
            }

            _logger.LogInformation(
                "Background SaveMemory complete: {Saved} saved, {Reinforced} reinforced, {Extended} extended for content '{Content}'",
                tally.Saved, tally.Reinforced, tally.Extended, content);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Background SaveMemory failed for content: {Content}", content);
        }
    }

    /// <summary>
    /// Phase 3 self-repair: when the incoming entry sits under <c>feedback/*</c>, ask the
    /// contradiction detector to resolve any conflicts with existing entries. Saves outside
    /// that subtree skip the detector entirely, satisfying the design's narrow-scope rule
    /// (no impact on saves outside <c>claim/capability/*</c> and <c>feedback/*</c>).
    /// </summary>
    private async Task<MemoryEntry> ApplyContradictionResolutionAsync(MemoryEntry entry)
    {
        if (_contradictionDetector is null) return entry;
        if (!FeedbackMemoryCategories.IsFeedbackMemory(entry.Category)) return entry;

        var resolution = await _contradictionDetector.ResolveAsync(entry, CancellationToken.None);
        if (!resolution.HasContradiction) return entry;

        if (resolution.IncomingSupersededBy is not null)
        {
            _logger.LogInformation(
                "MemoryTools: incoming feedback {Id} marked superseded by user-correction {ExistingId}",
                entry.Id, resolution.IncomingSupersededBy);
            return entry with { SupersededBy = resolution.IncomingSupersededBy };
        }

        foreach (var loserId in resolution.ExistingIdsToSupersede)
        {
            var existing = await _memory.GetAsync(loserId);
            if (existing is null || existing.SupersededBy is not null) continue;
            await _memory.SaveAsync(existing with
            {
                SupersededBy = entry.Id,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            _logger.LogInformation(
                "MemoryTools: marked {ExistingId} superseded by {WinnerId}",
                loserId, entry.Id);
        }

        return entry;
    }

    /// <summary>
    /// Calls the LLM to expand <paramref name="content"/> into one or more focused,
    /// keyword-rich <see cref="MemoryEntry"/> records. Falls back to a single direct
    /// save if the LLM call fails or returns unparseable output.
    /// </summary>
    private async Task<List<MemoryEntry>> ExpandToMemoryEntriesAsync(
        string content, string? category, string? tags)
    {
        var userMessage = new StringBuilder();
        userMessage.Append("Content: ").AppendLine(content);
        userMessage.Append("Hints — category: ").Append(category ?? "(none)");
        userMessage.Append(", tags: ").AppendLine(tags ?? "(none)");

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, _extractionSystemPrompt),
            new(ChatRole.User, userMessage.ToString())
        };

        // Explicit options: no tools (avoids recursive SaveMemory calls)
        var options = new ChatOptions();

        try
        {
            // Detached background work: SaveMemory queues this via Task.Run with no
            // caller-supplied ct, so the LLM call has no cancellation source. A future
            // refactor could plumb IHostApplicationLifetime.ApplicationStopping for
            // graceful shutdown of in-flight extraction; for now the work is tied to
            // the agent process lifetime.
            var response = await _llmClient.GetResponseAsync(messages, options, CancellationToken.None);
            var raw = response.Text?.Trim() ?? string.Empty;
            var json = ExtractJsonArray(raw);

            _logger.LogDebug("Memory extraction LLM response (raw {RawLen} chars, json {JsonLen} chars): {Json}",
                raw.Length, json.Length, json);

            var dtos = JsonSerializer.Deserialize<List<MemoryEntryDto>>(json, JsonOptions);
            if (dtos is { Count: > 0 })
            {
                return dtos
                    .Where(d => !string.IsNullOrWhiteSpace(d.Content))
                    .Select(d => new MemoryEntry(
                        Id: Guid.NewGuid().ToString("N")[..12],
                        Content: d.Content.Trim(),
                        Category: string.IsNullOrWhiteSpace(d.Category) ? null : d.Category.Trim(),
                        Tags: d.Tags ?? [],
                        CreatedAt: DateTimeOffset.UtcNow,
                        Metadata: SanitizeMetadata(d.Metadata),
                        ImportanceScore: Math.Clamp(d.Importance ?? 0.5f, 0f, 1f)))
                    .ToList();
            }

            if (json == "[]")
            {
                _logger.LogInformation("Memory extraction: LLM returned empty array for content");
                return [];
            }

            _logger.LogWarning("Memory extraction returned empty or null list; falling back");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Memory extraction LLM call failed; falling back to direct save");
        }

        // Fallback: save the raw content as-is
        var tagList = string.IsNullOrWhiteSpace(tags)
            ? (IReadOnlyList<string>)[]
            : tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return
        [
            new MemoryEntry(
                Id: Guid.NewGuid().ToString("N")[..12],
                Content: content,
                Category: string.IsNullOrWhiteSpace(category) ? null : category.Trim(),
                Tags: tagList,
                CreatedAt: DateTimeOffset.UtcNow)
        ];
    }

    /// <summary>
    /// Extracts the outermost JSON array from <paramref name="text"/>, tolerating:
    /// <list type="bullet">
    ///   <item>Markdown code fences (```json … ```)</item>
    ///   <item>DeepSeek-style thinking blocks (&lt;think&gt;…&lt;/think&gt;) before the JSON</item>
    ///   <item>Prose preamble or trailing commentary outside the array brackets</item>
    /// </list>
    /// Returns an empty string if no array is found.
    /// </summary>
    private static string ExtractJsonArray(string text)
    {
        // Strip <think>...</think> blocks first (DeepSeek reasoning preamble)
        var thinkStart = text.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        var thinkEnd = text.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        if (thinkStart >= 0 && thinkEnd > thinkStart)
            text = text[(thinkEnd + "</think>".Length)..].TrimStart();

        // Find the outermost [ ... ] span
        var arrayStart = text.IndexOf('[');
        var arrayEnd = text.LastIndexOf(']');
        if (arrayStart >= 0 && arrayEnd > arrayStart)
            return text[arrayStart..(arrayEnd + 1)];

        return string.Empty;
    }

    /// <summary>
    /// Drops keys with null or whitespace-only values from a metadata dictionary,
    /// and returns null if the result is empty. Protects against the extraction LLM
    /// returning empty-string subject-time keys when it should have omitted them.
    /// </summary>
    private static IReadOnlyDictionary<string, string>? SanitizeMetadata(IReadOnlyDictionary<string, string>? meta)
    {
        if (meta is null || meta.Count == 0) return null;
        var clean = meta
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
            .ToDictionary(kv => kv.Key, kv => kv.Value.Trim());
        return clean.Count == 0 ? null : clean;
    }

    private sealed record MemoryEntryDto(
        string Content,
        string? Category,
        IReadOnlyList<string>? Tags,
        float? Importance = null,
        IReadOnlyDictionary<string, string>? Metadata = null);
}
