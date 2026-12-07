using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RockBot.Messaging;
using RockBot.UserProxy;

namespace RockBot.Host;

// ── Task domain-rules check (#910) ─────────────────────────────────────────────
//
// A rule given during a scheduled task tends to be saved in that task's directive, where no other
// task, patrol, subagent or conversation sees it. This pass reads each recurring task's description,
// static directive file and stored directive, and asks the model which lines are rules about a kind
// of work (email, calendar, files) rather than about this task's timing, order or report. It tells
// the user which text, from which task, belongs in which skill, and lists requires links and task
// skills that name no skill. Like the autonomy-rule suggestions (#880) it only proposes: the user
// asks for a move, and nothing is changed here.
internal sealed partial class DreamService
{
    /// <summary>The reply channel the findings go out on.</summary>
    internal const string TaskDomainRulesChannel = "task-domain-rules";

    /// <summary>File under the profile path recording findings already posted.</summary>
    internal const string TaskDomainRulesOfferedFile = "task-domain-rules-offered.json";

    private const int TaskDomainRulesMaxSourceChars = 6_000;
    private const int TaskDomainRulesMaxFindings = 10;

    /// <summary>Most posted-finding ids remembered; the oldest are forgotten first.</summary>
    internal const int TaskDomainRulesMaxRemembered = 500;

    private string? _taskDomainRulesDirective;

    private bool TaskDomainRulesAvailable =>
        _options.TaskDomainRulesCheckEnabled && _scheduledTaskStore is not null && _skillStore is not null
        && _publisher is not null && _agentIdentity is not null;

    private void LoadTaskDomainRulesDirective()
    {
        if (!TaskDomainRulesAvailable)
            return;

        var path = ResolvePath(_options.TaskDomainRulesDirectivePath, _profileOptions.BasePath);
        _taskDomainRulesDirective = File.Exists(path) ? File.ReadAllText(path) : null;
        if (_taskDomainRulesDirective is null)
            _logger.LogDebug("DreamService: task domain-rules directive not found at {Path}; using built-in", path);
        else
            _logger.LogDebug("DreamService: loaded task domain-rules directive from {Path}", path);
    }

    /// <summary>One recurring task's text, as the pass reads it.</summary>
    internal sealed record TaskDomainRulesSource(string Task, string Description, string? StaticDirective, string? Directive)
    {
        /// <summary>True when <paramref name="text"/> occurs (whitespace-insensitively) in this task's text.</summary>
        public bool Contains(string text)
        {
            var needle = Normalize(text);
            return needle.Length > 0
                   && new[] { Description, StaticDirective, Directive }.Any(s => s is not null && Normalize(s).Contains(needle, StringComparison.OrdinalIgnoreCase));
        }

        private static string Normalize(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>A rule the model says belongs in a domain skill.</summary>
    internal sealed record TaskDomainRuleFinding(string Task, string Text, string TargetSkill, bool NewSkill, string? Reason)
    {
        /// <summary>Identity for "already posted": the task, the text and where it would go.</summary>
        public string Id => ContentFingerprint($"{Task.ToLowerInvariant()}|{Text.Trim()}|{TargetSkill.ToLowerInvariant()}");
    }

    /// <summary>
    /// Reads the recurring tasks, asks the model for domain rules sitting in them, checks each finding
    /// against the task's real text, and posts the new ones together with any broken skill links.
    /// Gated on the tasks' text and the skill names, so an unchanged agent costs no LLM call. The
    /// gate is recorded only once everything the model found has been posted, so a failed post or
    /// findings past the per-message cap are asked for again on the next cycle.
    /// </summary>
    internal async Task RunTaskDomainRulesPassAsync(CancellationToken ct)
    {
        if (!TaskDomainRulesAvailable)
            return;

        await RunPassAsync("task domain-rules", async () =>
        {
            var tasks = (await _scheduledTaskStore!.ListAsync())
                .Where(t => !t.RunOnce)
                .OrderBy(t => t.Name, StringComparer.Ordinal)
                .ToList();
            var skills = await _skillStore!.ListAsync();
            var now = _clock.Now;

            var state = await ReadTaskDomainRulesStateAsync(ct);
            var offered = new HashSet<string>(state.Offered, StringComparer.Ordinal);
            var findings = new List<TaskDomainRuleFinding>();
            string? fingerprintToRecord = null;

            if (tasks.Count > 0)
            {
                var sources = new List<TaskDomainRulesSource>();
                foreach (var task in tasks)
                    sources.Add(await ReadTaskDomainRulesSourceAsync(task, ct));

                var fingerprint = TaskDomainRulesFingerprint(sources, skills);
                var unchanged = _options.DreamPassChangeGateEnabled
                                && state.Fingerprint == fingerprint
                                && state.CheckedAt is { } checkedAt
                                && now - checkedAt < _options.DreamPassMaxSkipInterval;
                if (unchanged)
                {
                    _logger.LogInformation(
                        "DreamService: task domain-rules skipped — inputs unchanged since {LastRun:u}; no LLM call",
                        state.CheckedAt);
                }
                else
                {
                    var result = await InvokeDreamPassAsync<TaskDomainRulesResultDto>(
                        "task domain-rules",
                        _taskDomainRulesDirective ?? BuiltInTaskDomainRulesDirective,
                        BuildTaskDomainRulesUserMessage(sources, skills),
                        ct);

                    var fresh = ValidTaskDomainRuleFindings(result, sources, skills)
                        .Where(f => !offered.Contains(f.Id))
                        .ToList();
                    findings = fresh.Take(TaskDomainRulesMaxFindings).ToList();

                    // Settled only when the model answered and every finding fits this post.
                    if (result is not null && fresh.Count <= TaskDomainRulesMaxFindings)
                        fingerprintToRecord = fingerprint;
                }
            }

            // A broken link that was fixed is forgotten, so it is reported again if it breaks again.
            var brokenNow = BrokenSkillLinks(skills, tasks);
            var brokenIds = brokenNow.ToDictionary(b => ContentFingerprint("broken|" + b), b => b, StringComparer.Ordinal);
            var offeredBroken = state.OfferedBroken.Where(brokenIds.ContainsKey).ToList();
            var broken = brokenIds.Where(kv => !offeredBroken.Contains(kv.Key)).Select(kv => kv.Value).ToList();

            if (findings.Count > 0 || broken.Count > 0)
            {
                try
                {
                    var reply = new AgentReply
                    {
                        Source = ReplySource.Scheduled,
                        Content = BuildTaskDomainRulesMessage(findings, broken),
                        SessionId = WellKnownSessions.Scheduled,
                        AgentName = _agentIdentity!.Name,
                        IsFinal = true,
                        Origin = new ReplyOrigin(
                            Channel: TaskDomainRulesChannel,
                            PromptSummary: $"rules to move into skills ({findings.Count + broken.Count})",
                            StartedAt: now,
                            SessionId: WellKnownSessions.Scheduled),
                    };
                    reply = await _conversationMemory.RecordBroadcastReplyAsync(reply, _logger, ct);
                    await _publisher!.PublishAsync(
                        $"{UserProxyTopics.UserResponse}.{_agentIdentity.Name}",
                        reply.ToEnvelope<AgentReply>(source: _agentIdentity.Name),
                        ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Neither the findings nor the gate are recorded, so the next cycle asks again.
                    _logger.LogWarning(ex, "DreamService: could not publish the task domain-rules findings");
                    return;
                }

                state.Offered.AddRange(findings.Select(f => f.Id).Where(offered.Add));
                offeredBroken.AddRange(broken.Select(b => ContentFingerprint("broken|" + b)));
                _logger.LogInformation(
                    "DreamService: task domain-rules — posted {Findings} finding(s) and {Broken} broken link(s)",
                    findings.Count, broken.Count);
            }
            else
            {
                _logger.LogDebug("DreamService: task domain-rules — nothing new to report");
            }

            if (state.Offered.Count > TaskDomainRulesMaxRemembered)
                state.Offered.RemoveRange(0, state.Offered.Count - TaskDomainRulesMaxRemembered);
            state.OfferedBroken = offeredBroken;
            if (fingerprintToRecord is not null)
            {
                state.Fingerprint = fingerprintToRecord;
                state.CheckedAt = now;
            }
            await WriteTaskDomainRulesStateAsync(state, ct);
        });
    }

    private async Task<TaskDomainRulesSource> ReadTaskDomainRulesSourceAsync(ScheduledTask task, CancellationToken ct)
    {
        string? staticDirective = null;
        var path = Path.Combine(_profileOptions.BasePath, $"{task.Name}.md");
        if (File.Exists(path))
            staticDirective = await File.ReadAllTextAsync(path, ct);
        return new TaskDomainRulesSource(task.Name, task.Description, staticDirective, task.Directive);
    }

    /// <summary>The change-gate fingerprint: every task's text and the skill names.</summary>
    internal static string TaskDomainRulesFingerprint(
        IEnumerable<TaskDomainRulesSource> sources, IEnumerable<Skill> skills) =>
        CorpusFingerprint(sources
            .OrderBy(s => s.Task, StringComparer.Ordinal)
            .Select(s => $"{s.Task}|{ContentFingerprint(s.Description)}|{ContentFingerprint(s.StaticDirective)}|{ContentFingerprint(s.Directive)}")
            .Concat(skills.Select(s => "skill:" + s.Name).Order(StringComparer.Ordinal)));

    internal static string BuildTaskDomainRulesUserMessage(
        IReadOnlyList<TaskDomainRulesSource> sources, IReadOnlyList<Skill> skills)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Skills (name: summary):");
        foreach (var skill in skills.OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            var summary = string.IsNullOrWhiteSpace(skill.Summary) ? "(no summary)" : skill.Summary.Trim();
            var requires = skill.Requires is { Count: > 0 } ? $" [requires: {string.Join(", ", skill.Requires)}]" : "";
            sb.AppendLine(CultureInfo.InvariantCulture, $"- {skill.Name}: {summary}{requires}");
        }
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Recurring scheduled tasks: {sources.Count}");
        foreach (var source in sources)
        {
            sb.AppendLine();
            sb.AppendLine(CultureInfo.InvariantCulture, $"## Task: {source.Task}");
            AppendSection(sb, "Description", source.Description);
            AppendSection(sb, "Static directive file", source.StaticDirective);
            AppendSection(sb, "Stored directive", source.Directive);
        }
        return sb.ToString();

        static void AppendSection(StringBuilder sb, string label, string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return;
            var shown = text.Length > TaskDomainRulesMaxSourceChars
                ? text[..TaskDomainRulesMaxSourceChars] + "\n[... truncated ...]"
                : text;
            sb.AppendLine(CultureInfo.InvariantCulture, $"### {label}");
            sb.AppendLine(shown.Trim());
        }
    }

    /// <summary>
    /// The model's findings that name a real task, quote text that is really in it, and point at an
    /// existing skill (or say a new one is needed). Anything else is dropped as a guess.
    /// </summary>
    internal static IEnumerable<TaskDomainRuleFinding> ValidTaskDomainRuleFindings(
        TaskDomainRulesResultDto? result, IReadOnlyList<TaskDomainRulesSource> sources, IReadOnlyList<Skill> skills)
    {
        foreach (var dto in result?.Findings ?? [])
        {
            if (string.IsNullOrWhiteSpace(dto.Task) || string.IsNullOrWhiteSpace(dto.Text)
                || string.IsNullOrWhiteSpace(dto.TargetSkill))
                continue;

            var source = sources.FirstOrDefault(s => s.Task.Equals(dto.Task.Trim(), StringComparison.OrdinalIgnoreCase));
            if (source is null || !source.Contains(dto.Text))
                continue;

            var target = dto.TargetSkill.Trim();

            // A line that names its target skill ("apply the email-handling rules") points at the
            // rules instead of stating one: that is the task using the skill, not a rule to move.
            if (dto.Text.Contains(target, StringComparison.OrdinalIgnoreCase))
                continue;
            var existing = skills.FirstOrDefault(s => s.Name.Equals(target, StringComparison.OrdinalIgnoreCase));
            if (existing is null && dto.NewSkill != true)
                continue;

            yield return new TaskDomainRuleFinding(
                source.Task, dto.Text.Trim(), existing?.Name ?? target, existing is null, dto.Reason?.Trim());
        }
    }

    /// <summary>
    /// Requires links and task skills that name no stored skill, as display lines
    /// (<c>'mcp/adjutant' requires 'email-handling'</c>).
    /// </summary>
    internal static IReadOnlyList<string> BrokenSkillLinks(IReadOnlyList<Skill> skills, IReadOnlyList<ScheduledTask> tasks)
    {
        var names = new HashSet<string>(skills.Select(s => s.Name), StringComparer.OrdinalIgnoreCase);
        var broken = new List<string>();
        foreach (var skill in skills.OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            foreach (var name in SkillRequires.Clean(skill.Requires).Where(n => !names.Contains(n)))
                broken.Add($"skill '{skill.Name}' requires '{name}'");
        }
        foreach (var task in tasks.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            foreach (var name in SkillRequires.Clean(task.Skills).Where(n => !names.Contains(n)))
                broken.Add($"scheduled task '{task.Name}' loads '{name}'");
        }
        return broken;
    }

    /// <summary>The message the user sees. Says plainly that nothing was changed.</summary>
    internal static string BuildTaskDomainRulesMessage(
        IReadOnlyList<TaskDomainRuleFinding> findings, IReadOnlyList<string> broken)
    {
        var sb = new StringBuilder();
        if (findings.Count > 0)
        {
            sb.AppendLine(findings.Count == 1
                ? "**A rule in a scheduled task that belongs in a skill** — nothing has been changed."
                : $"**{findings.Count} rules in scheduled tasks that belong in skills** — nothing has been changed.");
            sb.AppendLine("Rules in a task's directive reach only that task. In the domain's skill they reach every task, patrol and conversation doing that work.");
            sb.AppendLine();
            foreach (var f in findings)
            {
                var target = f.NewSkill ? $"a new skill '{f.TargetSkill}'" : $"'{f.TargetSkill}'";
                sb.AppendLine($"- Task '{f.Task}' → {target}: \"{Shorten(f.Text, 300)}\"");
                if (!string.IsNullOrWhiteSpace(f.Reason))
                    sb.AppendLine($"  Why: {f.Reason}");
            }
            sb.AppendLine();
            sb.AppendLine("Say which to move and I'll add each rule to the skill, take it out of the task, and link the skill from the tools' guide so it loads with them.");
        }

        if (broken.Count > 0)
        {
            if (sb.Length > 0)
                sb.AppendLine();
            sb.AppendLine("**Skill links that point at no skill** — these rules are not being loaded:");
            foreach (var b in broken)
                sb.AppendLine($"- {b}");
            sb.AppendLine("Tell me which skill each should point at (set_skill_requires / set_task_skills), or to remove it.");
        }
        return sb.ToString().TrimEnd();

        static string Shorten(string text, int max)
        {
            var oneLine = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return oneLine.Length <= max ? oneLine : oneLine[..max] + "…";
        }
    }

    /// <summary>
    /// What the pass remembers between cycles (#910): the inputs it last settled on, the findings
    /// already posted (oldest first, capped), and the broken links posted that are still broken.
    /// </summary>
    internal sealed class TaskDomainRulesState
    {
        public string? Fingerprint { get; set; }
        public DateTimeOffset? CheckedAt { get; set; }
        public List<string> Offered { get; set; } = [];
        public List<string> OfferedBroken { get; set; } = [];
    }

    private static readonly JsonSerializerOptions TaskDomainRulesJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private async Task<TaskDomainRulesState> ReadTaskDomainRulesStateAsync(CancellationToken ct)
    {
        var path = Path.Combine(_profileOptions.BasePath, TaskDomainRulesOfferedFile);
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<TaskDomainRulesState>(await File.ReadAllTextAsync(path, ct), TaskDomainRulesJson)
                       ?? new TaskDomainRulesState();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "DreamService: could not read {Path}; treating every finding as new", path);
        }
        return new TaskDomainRulesState();
    }

    private async Task WriteTaskDomainRulesStateAsync(TaskDomainRulesState state, CancellationToken ct)
    {
        var path = Path.Combine(_profileOptions.BasePath, TaskDomainRulesOfferedFile);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(state, TaskDomainRulesJson), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "DreamService: could not write {Path}; findings may be posted again", path);
        }
    }

    internal sealed record TaskDomainRulesResultDto(List<TaskDomainRuleDto>? Findings);

    internal sealed record TaskDomainRuleDto(
        string? Task,
        string? Text,
        string? TargetSkill,
        bool? NewSkill,
        string? Reason);

    private const string BuiltInTaskDomainRulesDirective = """
        You review an agent's recurring scheduled tasks. Each task has a description (the prompt it
        fires with), maybe a static directive file, and maybe a stored directive the agent edits as it
        learns. Text in a task reaches only that task. Text in a skill reaches every task, patrol,
        subagent and conversation that does that kind of work, because a domain skill is loaded
        whenever the work's tools are used.

        Find rules about HOW TO HANDLE A KIND OF WORK that sit in a task: how to treat certain email,
        which senders matter, how to file or label things, calendar conventions, file naming, what
        never to do to a mailbox. Those belong in the domain's skill.

        Leave alone what is specific to the task: when it runs, which steps it takes in what order,
        what it checks this time, what it reports and to whom, its skip-lists and watermarks. Leave alone
        how the task runs itself too: subagent timeouts, what its subagents should save or report, how it
        batches tool calls, how it labels evidence. And leave alone any line that points at a skill's rules
        ("apply the email-handling rules"): that is the task using the skill, not a rule to move.

        For each rule found, return:
        - task: the task name exactly as given
        - text: the rule, copied VERBATIM from the task (one rule or one short bullet group; it must
          appear in the task's text exactly as you write it, apart from whitespace)
        - targetSkill: the existing skill it belongs in (exact name from the list), or a short
          kebab-case name for a new domain skill (e.g. 'email-handling')
        - newSkill: true only when no existing skill fits
        - reason: one sentence on why it is a domain rule and not task-specific

        Prefer an existing domain skill over a new one, and a domain skill (email-handling) over a tool
        guide (mcp/adjutant). Report each rule once even if several tasks repeat it; name the task where
        it reads best and say in reason that others repeat it. When in doubt, leave it out.

        Return JSON only:
        { "findings": [ { "task": "...", "text": "...", "targetSkill": "...", "newSkill": false, "reason": "..." } ] }
        Return { "findings": [] } when there is nothing to move.
        """;
}
