using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using RockBot.Host;
using RockBot.Tools;

namespace RockBot.Skills;

/// <summary>
/// LLM-callable tools for managing agent skills — named markdown procedure documents
/// the agent can create, consult, and refine over time.
///
/// Instantiated per-session so the session ID is baked in at construction time,
/// enabling fire-and-forget skill invocation tracking.
/// Background LLM calls generate summaries for newly saved skills, mirroring the memory
/// enrichment pattern in <see cref="MemoryTools"/>.
/// </summary>
public sealed class SkillTools
{
    private const string SummarySystemPrompt =
        """
        You are summarizing an agent skill document.
        Write a single concise sentence of 15 words or fewer that describes what this skill
        does and when to use it. Return only the sentence — no quotes, no punctuation at the end.
        """;

    private readonly ISkillStore _skillStore;
    private readonly ILlmClient _llmClient;
    private readonly ILogger _logger;
    private readonly string? _sessionId;
    private readonly ISkillUsageStore? _usageStore;
    private readonly ISkillResourceUsageStore? _resourceUsageStore;
    private readonly IMcpSkillSurface? _mcpSkillSurface;
    private readonly IMcpToolDirectory? _mcpToolDirectory;
    private readonly IScheduledTaskStore? _scheduledTaskStore;

    public SkillTools(
        ISkillStore skillStore,
        ILlmClient llmClient,
        ILogger logger,
        string? sessionId = null,
        ISkillUsageStore? usageStore = null,
        bool enablePromote = false,
        ISkillResourceUsageStore? resourceUsageStore = null,
        IMcpSkillSurface? mcpSkillSurface = null,
        IMcpToolDirectory? mcpToolDirectory = null,
        IScheduledTaskStore? scheduledTaskStore = null)
    {
        _scheduledTaskStore = scheduledTaskStore;
        _skillStore = skillStore;
        _llmClient = llmClient;
        _logger = logger;
        _sessionId = sessionId;
        _usageStore = usageStore;
        _resourceUsageStore = resourceUsageStore;
        _mcpSkillSurface = mcpSkillSurface;
        _mcpToolDirectory = mcpToolDirectory;

        // Tool names are pinned to snake_case rather than inherited from the method
        // names: every prompt and directive in the repo refers to them that way, and
        // pointing the model at a name it cannot call is what produced issue #493.
        var tools = new List<AITool>
        {
            AIFunctionFactory.Create(GetSkill,
                new AIFunctionFactoryOptions { Name = "get_skill" }),
            AIFunctionFactory.Create(GetSkillResource,
                new AIFunctionFactoryOptions { Name = "get_skill_resource" }),
            AIFunctionFactory.Create(RemoveSkillResource,
                new AIFunctionFactoryOptions { Name = "remove_skill_resource" }),
            AIFunctionFactory.Create(ListSkills,
                new AIFunctionFactoryOptions { Name = "list_skills" }),
            AIFunctionFactory.Create(SaveSkill,
                new AIFunctionFactoryOptions { Name = "save_skill" }),
            AIFunctionFactory.Create(EditSkill,
                new AIFunctionFactoryOptions { Name = "edit_skill" }),
            AIFunctionFactory.Create(DeleteSkill,
                new AIFunctionFactoryOptions { Name = "delete_skill" }),
            AIFunctionFactory.Create(SetSkillRequires,
                new AIFunctionFactoryOptions { Name = "set_skill_requires" }),
        };

        // Promotion is for the runs that author wisps and scripts: the primary agent,
        // scheduled tasks and subagents. The handlers that only present a result
        // (A2A, subagent results, approvals) leave it off.
        if (enablePromote)
            tools.Add(AIFunctionFactory.Create(PromoteSkillAsset,
                new AIFunctionFactoryOptions { Name = "promote_skill_asset" }));

        Tools = tools;
    }

    public IList<AITool> Tools { get; }

    [Description("Load the full instructions for a named skill so you can follow them. " +
                 "Call this when the skill index shows a skill relevant to the user's request. " +
                 "Returns the skill content and the list of sub-resources (if any) that can be " +
                 "fetched individually with get_skill_resource.")]
    public async Task<string> GetSkill(
        [Description("The skill name as shown in the index (e.g. 'plan-meeting')")] string name)
    {
        _logger.LogInformation("Tool call: GetSkill(name={Name})", name);

        var skill = await _skillStore.GetAsync(name);
        if (skill is null)
            return $"Skill '{name}' not found. Call list_skills to see available skills.";

        await _skillStore.SaveAsync(skill with { LastUsedAt = DateTimeOffset.UtcNow });

        // Fire-and-forget usage tracking — no latency impact
        if (_usageStore is not null && _sessionId is not null)
        {
            _ = _usageStore.AppendAsync(new SkillInvocationEvent(
                Id: Guid.NewGuid().ToString("N")[..12],
                SkillName: name,
                SessionId: _sessionId,
                Timestamp: DateTimeOffset.UtcNow));
        }

        var response = skill.Content;
        // #910: the required skills' bodies are loaded into context alongside this result.
        if (SkillRequires.Clean(skill.Requires) is { Count: > 0 } requires)
            response += $"\n---\nRequires (loaded with this skill): {string.Join(", ", requires)}";
        var manifestBlock = FormatManifestBlock(name, skill.Manifest);
        if (manifestBlock.Length > 0)
            response += "\n" + manifestBlock;

        // A tool guide carries the lessons its companion skill has gathered (#699).
        if (skill.CodeOwned
            && await CodeOwnedSkills.LessonsBlockAsync(_skillStore, skill.Name, markUsed: true) is { } lessons)
            response += "\n\n" + lessons;

        return response;
    }

    /// <summary>
    /// Renders the "Resources" block listing attached assets for a skill, in the same
    /// format <see cref="GetSkill"/> appends to its response. Returns empty when the
    /// manifest is null or empty. Used by the auto-inject paths (BM25 rank-1 push) so
    /// the agent sees attached wisps/scripts without a get_skill round-trip.
    /// </summary>
    public static string FormatManifestBlock(string skillName, IReadOnlyList<SkillResource>? manifest)
    {
        if (manifest is null || manifest.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.AppendLine($"**Resources** (fetch with `get_skill_resource(\"{skillName}\", \"<filename>\")`):");
        foreach (var entry in manifest)
            sb.AppendLine($"- `{entry.Filename}` ({entry.Type}): {entry.Description}");
        if (manifest.Any(e => e.Type == SkillResourceType.Wisp))
            sb.AppendLine($"Run a Wisp resource without fetching it: `spawn_wisps` with `{{ \"wisp\": \"{skillName}/<filename>\", \"inputs\": {{ ... }} }}`.");
        return sb.ToString().TrimEnd();
    }

    [Description("Fetch a single sub-resource file from a skill's resource folder. " +
                 "Use the manifest shown by get_skill to decide which resource to load.")]
    public async Task<string> GetSkillResource(
        [Description("The skill name (e.g. 'plan-meeting')")] string skillName,
        [Description("The filename of the resource to fetch (e.g. 'script.py', 'schema.json')")] string filename)
    {
        _logger.LogInformation("Tool call: GetSkillResource(skillName={Name}, filename={Filename})", skillName, filename);

        var skill = await _skillStore.GetAsync(skillName);
        if (skill is null)
            return $"Skill '{skillName}' not found. Call list_skills to see available skills.";

        var content = await _skillStore.GetResourceAsync(skillName, filename);
        if (content is null)
            return $"Resource '{filename}' not found in skill '{skillName}'. " +
                   "Call get_skill to see the list of available resources.";

        // Fire-and-forget checkout recording — soft validation signal for the
        // provisional validation pass (a full success/failure signal exists for
        // wisp resources via DefinitionHash cross-reference; checkouts are the
        // fallback for non-wisp resources like Python and JsonSchema).
        if (_resourceUsageStore is not null && _sessionId is not null)
        {
            _ = _resourceUsageStore.RecordCheckoutAsync(
                skillName, filename, _sessionId, DateTimeOffset.UtcNow);
        }

        return content;
    }

    [Description("Remove one sub-resource file (a wisp, script, schema) from a skill, leaving the skill's " +
                 "markdown and its other resources untouched. Use it to drop a resource that is wrong or " +
                 "no longer needed. If a scheduled task uses the resource as its gate wisp, the resource is " +
                 "still removed and the result warns you to clear or move that gate with set_task_gate.")]
    public async Task<string> RemoveSkillResource(
        [Description("The skill name (e.g. 'plan-meeting')")] string skillName,
        [Description("The filename of the resource to remove, as get_skill lists it (e.g. 'fanout.json')")] string filename)
    {
        _logger.LogInformation("Tool call: RemoveSkillResource(skillName={Name}, filename={Filename})", skillName, filename);

        var skill = await _skillStore.GetAsync(skillName);
        if (skill is null)
            return $"Skill '{skillName}' not found. Call list_skills to see available skills.";
        if (CodeOwnedSkills.IsCodeOwned(skill))
            return CodeOwnedSkills.RefusalMessage(skillName);

        var manifest = skill.Manifest ?? [];
        var entry = manifest.FirstOrDefault(r => r.Filename.Equals(filename, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
            return $"Resource '{filename}' not found in skill '{skill.Name}'. " +
                   (manifest.Count > 0
                       ? $"Its resources are: {string.Join(", ", manifest.Select(r => r.Filename))}."
                       : "It has no resources.");

        var gateWarning = await GateWarningAsync(skill.Name, [entry.Filename]);

        if (!await _skillStore.RemoveResourceAsync(skill.Name, entry.Filename))
            return $"Resource '{entry.Filename}' could not be removed from skill '{skill.Name}'. " +
                   "Call get_skill to see its current resources.";

        var remaining = manifest.Where(r => !ReferenceEquals(r, entry)).Select(r => r.Filename).ToList();
        var result = $"Removed resource '{entry.Filename}' from skill '{skill.Name}'. " +
                     (remaining.Count > 0
                         ? $"Remaining resources: {string.Join(", ", remaining)}."
                         : "The skill has no resources left.");

        var mentions = await FindMentionsAsync(skill.Name, [entry.Filename]);
        if (mentions.Count > 0)
            result += $"\nStill mentioned in: {string.Join(", ", mentions)}; update them so they no longer " +
                      $"point at '{skill.Name}/{entry.Filename}'.";
        if (gateWarning is not null)
            result += "\n" + gateWarning;
        return result;
    }

    [Description("List all available skills with their one-line summaries. " +
                 "Use this to discover what skills exist or to refresh the index mid-session.")]
    public async Task<string> ListSkills()
    {
        _logger.LogInformation("Tool call: ListSkills()");

        var skills = await _skillStore.ListAsync();
        return FormatIndex(skills);
    }

    [Description("Create or update a skill with markdown instructions for completing a specific type of task. " +
                 "Write the content as markdown: include a heading, a 'When to use' section, and numbered steps. " +
                 "Attach structured artifacts (scripts, schemas, etc.) as resources rather than embedding them in markdown. " +
                 "A summary will be generated automatically and added to the skill index. " +
                 "Returns the updated skill index.")]
    public async Task<string> SaveSkill(
        [Description("Skill name — lowercase, hyphens allowed, forward slash for subcategories " +
                     "(e.g. 'plan-meeting', 'research/summarize')")] string name,
        [Description("Full skill content in markdown format")] string content,
        [Description("Optional sub-resource files to save alongside the skill. " +
                     "Each resource must supply filename, type, description, and content. " +
                     "Omit it to keep the skill's current resources. An empty list removes them all. " +
                     "A list replaces all previously saved resources for this skill. " +
                     "To drop just one resource, use remove_skill_resource.")] IReadOnlyList<SkillResourceInput>? resources = null)
    {
        _logger.LogInformation("Tool call: SaveSkill(name={Name}, resourceCount={Count})", name, resources?.Count ?? 0);

        var now = DateTimeOffset.UtcNow;
        var existing = await _skillStore.GetAsync(name);
        if (CodeOwnedSkills.IsCodeOwned(existing))
            return CodeOwnedSkills.RefusalMessage(name);

        // #918: an explicit list (empty included) drops every current resource it doesn't name.
        // If one of those is a scheduled task's gate wisp, the result warns about it.
        var dropped = resources is not null && existing?.Manifest is { Count: > 0 } current
            ? current
                .Where(r => !resources.Any(i => i.Filename.Equals(r.Filename, StringComparison.OrdinalIgnoreCase)))
                .Select(r => r.Filename)
                .ToList()
            : [];
        var gateWarning = dropped.Count > 0 ? await GateWarningAsync(existing!.Name, dropped) : null;

        // An empty list clears the resources (#918). The store's 2-arg SaveAsync treats an empty
        // list like null and keeps the manifest, so save the body with it kept, then remove each one.
        var clearResources = resources is { Count: 0 };

        // When resources is null (or empty, see above) the caller is only updating the
        // markdown/metadata; preserve the existing manifest so resource files on disk stay in sync.
        // When resources is a non-empty list the 2-arg SaveAsync rebuilds the manifest.
        var preservedManifest = resources is null or { Count: 0 } ? existing?.Manifest : null;

        // New content for an mcp/{server} skill is written against the server as it is now.
        var capture = CaptureMcpBaseline(name);

        // Save immediately with empty summary; LLM generates it in the background.
        // Links to and from other skills (see-also, #910 requires) are not part of the body and
        // survive a rewrite of it.
        var skill = new Skill(name, "", content, existing?.CreatedAt ?? now, now, LastUsedAt: now,
            SeeAlso: existing?.SeeAlso, Manifest: preservedManifest, SurfaceBaseline: capture?.Baseline,
            Requires: existing?.Requires);
        await _skillStore.SaveAsync(skill, clearResources ? null : resources);

        var removedNote = string.Empty;
        if (clearResources && preservedManifest is { Count: > 0 })
        {
            var removed = 0;
            foreach (var entry in preservedManifest)
            {
                if (await _skillStore.RemoveResourceAsync(name, entry.Filename))
                    removed++;
            }
            removedNote = $" Removed all {removed} resource{(removed == 1 ? "" : "s")}.";
            var mentions = await FindMentionsAsync(name, preservedManifest.Select(r => r.Filename).ToList());
            if (mentions.Count > 0)
                removedNote += $" They are still mentioned in: {string.Join(", ", mentions)}; update them.";
        }

        _ = Task.Run(() => GenerateSummaryAsync(name, content));

        var index = await _skillStore.ListAsync();
        var gateNote = gateWarning is null ? string.Empty : "\n" + gateWarning;
        return $"Skill '{name}' saved.{removedNote} Summary is being generated.{BaselineNote(capture)}{gateNote}\n\n{FormatIndex(index)}";
    }

    /// <summary>
    /// A warning naming the scheduled tasks whose gate wisp is one of <paramref name="filenames"/> on
    /// <paramref name="skillName"/>, or null when none is (or no task store is wired). A task fails open
    /// when its gate wisp is missing, so removing one makes that task run a full LLM turn on every fire
    /// until its gate is cleared or moved (#918). Read before the removal; the removal still happens.
    /// </summary>
    private async Task<string?> GateWarningAsync(string skillName, IReadOnlyCollection<string> filenames)
    {
        if (_scheduledTaskStore is null)
            return null;

        var gated = (await _scheduledTaskStore.ListAsync())
            .Where(t => t.Gate is { } g
                        && g.Skill.Equals(skillName, StringComparison.OrdinalIgnoreCase)
                        && filenames.Contains(g.Resource, StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (gated.Count == 0)
            return null;

        var uses = string.Join(", ", gated.Select(t => $"task '{t.Name}' (gate {t.Gate!.Target})"));
        var one = gated.Count == 1;
        return $"Warning: {uses} {(one ? "has" : "have")} lost {(one ? "its" : "their")} gate wisp. " +
               $"Until you clear or move {(one ? "that gate" : "those gates")} with set_task_gate, " +
               $"{(one ? "the task runs its" : "each task runs its")} full LLM turn on every fire.";
    }

    /// <summary>
    /// Skills and scheduled tasks whose text names <c>{skillName}/{filename}</c> for any of
    /// <paramref name="filenames"/>, as "skill x" / "task y". Gates are not text and are checked by
    /// <see cref="GateWarningAsync"/>.
    /// </summary>
    private async Task<IReadOnlyList<string>> FindMentionsAsync(string skillName, IReadOnlyCollection<string> filenames)
    {
        var paths = filenames.Select(f => $"{skillName}/{f}").ToList();
        bool Mentions(string? text) =>
            text is not null && paths.Any(p => text.Contains(p, StringComparison.OrdinalIgnoreCase));

        var found = (await _skillStore.ListAsync())
            .Where(s => Mentions(s.Content))
            .Select(s => $"skill {s.Name}")
            .ToList();
        if (_scheduledTaskStore is not null)
            found.AddRange((await _scheduledTaskStore.ListAsync())
                .Where(t => Mentions(t.Description) || Mentions(t.Directive))
                .Select(t => $"task {t.Name}"));
        return found;
    }

    [Description("Change part of an existing skill's markdown without rewriting the whole document. " +
                 "This is the right tool for the usual case — adding a pitfall you just hit, correcting a step, " +
                 "updating an example. save_skill replaces the entire body, so anything you do not reproduce " +
                 "verbatim is lost, and on a long procedure you will not reproduce it verbatim. " +
                 "Editing also keeps the existing summary instead of regenerating it. " +
                 "Call get_skill first and copy old_string from what it returns; it must match exactly, and if " +
                 "it appears more than once the edit is refused — include more surrounding text or set replace_all.")]
    public async Task<string> EditSkill(
        [Description("The skill name to edit (e.g. 'plan-meeting')")] string name,
        [Description("Exact text to find in the skill's markdown — copy it verbatim from get_skill")] string old_string,
        [Description("Replacement text. Pass an empty string to delete the matched text.")] string new_string,
        [Description("Replace every occurrence instead of refusing an ambiguous match. Default false.")] bool replace_all = false)
    {
        _logger.LogInformation("Tool call: EditSkill(name={Name}, replaceAll={ReplaceAll})", name, replace_all);

        if (CodeOwnedSkills.IsCodeOwned(await _skillStore.GetAsync(name)))
            return CodeOwnedSkills.RefusalMessage(name);

        var result = await _skillStore.EditContentAsync(
            name, old_string ?? string.Empty, new_string ?? string.Empty, replace_all);

        if (!result.IsSuccess)
            return $"Edit failed on skill '{name}': {result.Error}";

        var capture = CaptureMcpBaseline(name);
        if (capture is not null)
        {
            // The edited text was written against the server as it is now. A failed read clears
            // the old baseline rather than keeping one that no longer describes this text.
            var edited = await _skillStore.GetAsync(name);
            if (edited is not null && edited.SurfaceBaseline != capture.Baseline)
                await _skillStore.SaveAsync(edited with { SurfaceBaseline = capture.Baseline });
        }

        var plural = result.ReplacementCount == 1 ? "occurrence" : "occurrences";
        return $"Skill '{name}' edited — replaced {result.ReplacementCount} {plural} " +
               $"({result.OldLength} → {result.NewLength} characters). Summary and resources unchanged." +
               BaselineNote(capture);
    }

    /// <summary>
    /// Baseline for a content write to an <c>mcp/{server}</c> skill, or <c>null</c> when the
    /// skill isn't one or no MCP gateway is wired (nothing to record or report).
    /// </summary>
    private SkillBaselineCapture? CaptureMcpBaseline(string name)
    {
        if (_mcpSkillSurface is null || !McpSkillNames.TryGetServerName(name, out _))
            return null;

        try
        {
            return _mcpSkillSurface.CaptureBaseline(name);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Recording the MCP surface baseline for skill {Name} failed", name);
            return SkillBaselineCapture.NotRecorded("the MCP surface couldn't be read");
        }
    }

    private static string BaselineNote(SkillBaselineCapture? capture) =>
        capture is { Baseline: null, Reason: { } reason }
            ? $"\nNo MCP surface baseline recorded ({reason}); this skill's freshness will read as unknown " +
              "until it is saved or edited again while the server is reachable."
            : string.Empty;

    [Description("Save a working asset (wisp definition, script, schema) you just verified " +
                 "as a resource attached to the skill that guided you. Use this only after " +
                 "a tool-call sequence has actually executed successfully — never speculatively. " +
                 "The resource is marked provisional until validated by future runs. " +
                 "Promotion attaches to an existing skill — call save_skill first if no relevant " +
                 "skill exists yet.")]
    public async Task<string> PromoteSkillAsset(
        [Description("The skill that guided you to this working asset (must already exist).")] string skillName,
        [Description("Filename for the asset (e.g. 'fanout.json', 'compute.py'). Simple filename only — no path separators.")] string filename,
        [Description("The asset's type — Wisp for a wisp definition, Python for a script, JsonSchema for a schema, etc.")] SkillResourceType type,
        [Description("One-line description of what this asset does.")] string description,
        [Description("The exact body that just executed successfully — the wisp definition JSON, the script source, etc.")] string content,
        [Description("Optional advisory text describing how a future session would know this asset still works (e.g. 'returns per-account event arrays').")] string? verifyHint = null)
    {
        _logger.LogInformation(
            "Tool call: PromoteSkillAsset(skill={Skill}, filename={Filename}, type={Type})",
            skillName, filename, type);

        var existing = await _skillStore.GetAsync(skillName);
        if (existing is null)
            return $"Skill '{skillName}' not found. Promotion attaches to an existing skill; " +
                   "call save_skill first to create it, then promote the asset.";

        // Pre-build the manifest entry so Provisional, CreatedAt, VerifyHint, and
        // DefinitionHash are all set per the in-session-promotion contract.
        // A wisp records the MCP tools it calls as they are now, so a later change to one sends
        // it back for re-validation (#647).
        var fingerprints = type == SkillResourceType.Wisp
            ? WispToolFingerprints.Capture(content, _mcpToolDirectory)
            : null;
        var input = new SkillResourceInput(
            filename, type, description, content,
            Provisional: true,
            VerifyHint: verifyHint,
            ToolFingerprints: fingerprints);
        var entry = new SkillResource(
            filename, type, description,
            Provisional: true,
            CreatedAt: DateTimeOffset.UtcNow,
            VerifyHint: verifyHint,
            DefinitionHash: ComputeContentHash(content),
            ToolFingerprints: fingerprints);

        var attached = await _skillStore.AttachResourceAsync(skillName, input, entry);
        if (!attached)
            return $"Skill '{skillName}' not found.";

        return $"Asset '{filename}' attached to skill '{skillName}' as provisional {type}. " +
               "It will be validated by future successful runs and demoted if it stops working.";
    }

    [Description("Delete a skill by name. Returns the updated skill index.")]
    public async Task<string> DeleteSkill(
        [Description("The skill name to delete")] string name)
    {
        _logger.LogInformation("Tool call: DeleteSkill(name={Name})", name);

        var existing = await _skillStore.GetAsync(name);
        if (existing is null)
            return $"Skill '{name}' not found. Call list_skills to see available skills.";
        if (CodeOwnedSkills.IsCodeOwned(existing))
            return CodeOwnedSkills.RefusalMessage(name);

        await _skillStore.DeleteAsync(name);

        // #910: a link to a deleted skill would dangle; take it out and say where.
        var unlinked = await SkillRequires.RewriteReferencesAsync(_skillStore, existing.Name, newName: null);
        var unlinkedTasks = _scheduledTaskStore is not null
            ? await ScheduledTaskSkills.RewriteReferencesAsync(_scheduledTaskStore, existing.Name, newName: null)
            : [];
        var unlinkedNote = unlinked.Count + unlinkedTasks.Count > 0
            ? $" Removed it from the requires list of: {string.Join(", ", unlinked.Concat(unlinkedTasks.Select(t => $"task {t}")))}. " +
              "If its rules moved to another skill, link that one with set_skill_requires (or set_task_skills)."
            : string.Empty;

        var index = await _skillStore.ListAsync();
        return $"Skill '{name}' deleted.{unlinkedNote}\n\n{FormatIndex(index)}";
    }

    [Description("Set the skills a skill requires. Whenever this skill's full body is loaded — by recall, " +
                 "get_skill, or the first call to the tools it guides — the required skills' bodies are " +
                 "loaded with it. Use it to link a tool guide to the shared rules for that kind of work " +
                 "(e.g. 'mcp/adjutant' requires 'email-handling'), so those rules reach every task, patrol, " +
                 "subagent and conversation that uses the tools. Works on built-in tool guides too, since it " +
                 "changes links, not content. Replaces the whole list; pass an empty list to clear it.")]
    public async Task<string> SetSkillRequires(
        [Description("The skill that requires others (e.g. 'mcp/adjutant')")] string name,
        [Description("Names of existing skills to load with it (e.g. ['email-handling']). Empty clears the list.")] IReadOnlyList<string>? requires = null)
    {
        _logger.LogInformation("Tool call: SetSkillRequires(name={Name}, requires={Requires})",
            name, requires is null ? "" : string.Join(",", requires));

        var skill = await _skillStore.GetAsync(name);
        if (skill is null)
            return $"Skill '{name}' not found. Call list_skills to see available skills.";

        var names = SkillRequires.Clean(requires);
        if (names.Any(n => n.Equals(skill.Name, StringComparison.OrdinalIgnoreCase)))
            return $"A skill can't require itself. Leave '{skill.Name}' out of the list.";

        var resolved = new List<string>();
        var unknown = new List<string>();
        var all = await _skillStore.ListAsync();
        foreach (var n in names)
        {
            var target = all.FirstOrDefault(s => s.Name.Equals(n, StringComparison.OrdinalIgnoreCase));
            if (target is null)
                unknown.Add(n);
            else
                resolved.Add(target.Name);
        }
        if (unknown.Count > 0)
            return $"No skill named {string.Join(", ", unknown.Select(n => $"'{n}'"))}. Create it first " +
                   "(save_skill) or use the exact name from list_skills. Nothing was changed.";

        await _skillStore.SaveAsync(skill with { Requires = resolved.Count > 0 ? resolved : null });

        if (resolved.Count == 0)
            return $"Skill '{skill.Name}' no longer requires other skills.";

        // A cycle is harmless (expansion stops at a skill it has seen) but usually a mistake.
        var cycles = resolved
            .Where(r => all.First(s => s.Name.Equals(r, StringComparison.OrdinalIgnoreCase)).Requires?
                .Contains(skill.Name, StringComparer.OrdinalIgnoreCase) == true)
            .ToList();
        var cycleNote = cycles.Count > 0
            ? $" Note: {string.Join(", ", cycles)} also require{(cycles.Count == 1 ? "s" : "")} '{skill.Name}'; " +
              "each loads the other once, which is usually not what you want."
            : string.Empty;
        return $"Skill '{skill.Name}' now requires: {string.Join(", ", resolved)}. Their bodies load whenever " +
               $"'{skill.Name}' does (at most {SkillRequires.MaxSkillsPerTrigger} at a time, " +
               $"{SkillRequires.MaxDepth} links deep).{cycleNote}";
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Calls the LLM to generate a one-line summary for a newly saved skill,
    /// then updates the stored skill with that summary.
    /// </summary>
    private async Task GenerateSummaryAsync(string name, string content)
    {
        try
        {
            var messages = new List<ChatMessage>
            {
                new(ChatRole.System, SummarySystemPrompt),
                new(ChatRole.User, content)
            };

            // Detached background work: skill save queues this via Task.Run with no
            // caller-supplied ct, so the LLM call has no cancellation source. The
            // summary refresh is best-effort; if the agent shuts down mid-call the
            // task is orphaned. A future refactor could use ApplicationStopping.
            var response = await _llmClient.GetResponseAsync(
                messages, new ChatOptions(), CancellationToken.None);
            var summary = response.Text?.Trim() ?? string.Empty;

            if (string.IsNullOrWhiteSpace(summary))
            {
                _logger.LogWarning("Summary generation returned empty result for skill '{Name}'", name);
                return;
            }

            // Re-fetch to get the latest saved version, then update the summary
            var current = await _skillStore.GetAsync(name);
            if (current is null)
            {
                _logger.LogWarning("Skill '{Name}' was deleted before summary could be applied", name);
                return;
            }

            await _skillStore.SaveAsync(current with { Summary = summary, UpdatedAt = DateTimeOffset.UtcNow });

            _logger.LogInformation("Generated summary for skill '{Name}': {Summary}", name, summary);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Summary generation failed for skill '{Name}'", name);
        }
    }

    /// <summary>Formats the skill list as the index block shown to the LLM.</summary>
    public static string FormatIndex(IReadOnlyList<Skill> skills)
    {
        if (skills.Count == 0)
            return "No skills saved yet.";

        var now = DateTimeOffset.UtcNow;
        var sb = new StringBuilder();
        sb.AppendLine($"Available skills ({skills.Count}):");
        foreach (var s in skills)
        {
            var summary = string.IsNullOrWhiteSpace(s.Summary) ? "(summary pending)" : s.Summary;
            var ageDays = (int)(now - s.CreatedAt).TotalDays;
            var lastUsedPart = s.LastUsedAt.HasValue
                ? $"last used {(int)(now - s.LastUsedAt.Value).TotalDays}d ago"
                : "never used";
            var resourceTag = FormatResourceTag(s.Manifest);
            sb.AppendLine($"- {s.Name} ({ageDays}d old, {lastUsedPart}){resourceTag}: {summary}");
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Produces a compact <c>[Wisp, Python]</c>-style tag listing the distinct resource types
    /// attached to a skill, or an empty string if the skill has no resources. Lets the LLM see
    /// at a glance (from the skill index) which skills already carry a saved wisp, script, etc.
    /// A trailing <c>*</c> on a type marks that at least one entry of that type is provisional —
    /// captured in-session and not yet validated by repeated successful use.
    /// </summary>
    public static string FormatResourceTag(IReadOnlyList<SkillResource>? manifest)
    {
        if (manifest is null || manifest.Count == 0)
            return "";

        var types = manifest
            .GroupBy(r => r.Type)
            .Select(g => new { Type = g.Key.ToString(), HasProvisional = g.Any(r => r.Provisional) })
            .OrderBy(x => x.Type, StringComparer.Ordinal)
            .Select(x => x.HasProvisional ? x.Type + "*" : x.Type)
            .ToList();

        return $" [{string.Join(", ", types)}]";
    }

    /// <summary>
    /// SHA-256-hex16 of <paramref name="content"/> — same scheme as the wisp execution
    /// log's definition hash. Used by promotion so the validation pass can cross-reference
    /// resource bodies against recent wisp records.
    /// </summary>
    internal static string ComputeContentHash(string content)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexStringLower(bytes)[..16];
    }
}
