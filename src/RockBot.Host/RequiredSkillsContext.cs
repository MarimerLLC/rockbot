using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace RockBot.Host;

/// <summary>
/// Per-run state for tool-triggered skill injection (#910). The first time a run calls a tool a
/// guide skill covers (<see cref="ToolGuideResolver"/>), the skills that guide requires
/// (<see cref="Skill.Requires"/>) are loaded as system notes, once per run, unless their bodies are
/// already in context. Each further call to those tools keeps them loaded
/// (<see cref="RefreshNamesFor"/>); skill-body aging unloads them once the work moves on.
/// <para>
/// Bound in <see cref="AgentLoopRunner"/> for every run, so user turns, scheduled tasks, patrols,
/// subagents and workers all get it, and a nested run never shares its parent's state.
/// </para>
/// </summary>
internal static class RequiredSkillsContext
{
    /// <summary>Per-run state.</summary>
    internal sealed class State(ISkillStore store, ToolGuideResolver resolver, ILogger logger, string? sessionId = null)
    {
        private readonly object _gate = new();

        /// <summary>Skill bodies in context now (injected by recall, a note, or seen at run start).</summary>
        private readonly HashSet<string> _loaded = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Guides whose requirements this run already loaded.</summary>
        private readonly HashSet<string> _triggered = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Guide → the skills its requirements loaded, for refreshing their aging clock.</summary>
        private readonly Dictionary<string, List<string>> _requiredByGuide = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Broken links already reported to the model this run (<c>owner→name</c>).</summary>
        private readonly HashSet<string> _reportedMissing = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Notes waiting to be placed in the conversation.</summary>
        private readonly List<ChatMessage> _pending = [];

        /// <summary>
        /// Records the skill bodies already in <paramref name="messages"/> (recall at turn start,
        /// a notes spliced in from an earlier pass), so they aren't loaded twice.
        /// </summary>
        public void Seed(IEnumerable<ChatMessage> messages)
        {
            lock (_gate)
            {
                foreach (var message in messages)
                {
                    if (AgentLoopRunner.TryExtractLoadedSkillName(message, out var name))
                        _loaded.Add(name);
                }
            }
        }

        /// <summary>True when <paramref name="name"/>'s body is in context.</summary>
        public bool IsLoaded(string name)
        {
            lock (_gate)
                return _loaded.Contains(name);
        }

        /// <summary>
        /// Skill-body aging unloaded <paramref name="name"/>. Guides that required it may load it
        /// again if their tools are used later in the run.
        /// </summary>
        public void MarkUnloaded(string name)
        {
            lock (_gate)
            {
                if (!_loaded.Remove(name))
                    return;
                foreach (var (guide, required) in _requiredByGuide)
                {
                    if (!required.Contains(name, StringComparer.OrdinalIgnoreCase))
                        continue;
                    _triggered.Remove(guide);
                    // A sub-skill guide (mcp/{server}/{area}) is reached through its server's calls.
                    if (McpSkillNames.TryGetServerName(guide, out var server))
                        _triggered.Remove($"mcp/{server}");
                }
            }
        }

        /// <summary>
        /// The skills whose aging clock a call to <paramref name="toolName"/> refreshes: the guides
        /// covering it and the skills their requirements loaded. Synchronous: uses only what
        /// earlier triggers recorded.
        /// </summary>
        public IReadOnlyList<string> RefreshNamesFor(string toolName, IEnumerable<KeyValuePair<string, object?>>? arguments)
        {
            var resolved = resolver.Resolve(toolName, arguments);
            if (resolved.Guides.Count == 0)
                return [];

            var names = new List<string>();
            lock (_gate)
            {
                foreach (var (guide, required) in _requiredByGuide)
                {
                    if (!Covers(resolved, guide))
                        continue;
                    names.Add(guide);
                    names.AddRange(required);
                }
            }
            return names;
        }

        /// <summary>
        /// Observes a finished call (and the calls a batch tool made on its behalf): for each guide
        /// covering it that this run hasn't triggered yet, queues the required skills that aren't
        /// in context, and a note for any required name that matches no skill. Never throws.
        /// </summary>
        public async Task ObserveAsync(
            string toolName,
            IEnumerable<KeyValuePair<string, object?>>? arguments,
            IReadOnlyList<LoopToolCall>? nested = null)
        {
            try
            {
                await ObserveResolvedAsync(resolver.Resolve(toolName, arguments), toolName);
                if (nested is not null)
                {
                    foreach (var call in nested)
                        await ObserveResolvedAsync(resolver.Resolve(call.Name, call.Arguments), call.Name);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Loading the skills required by the guide for tool {Tool} failed", toolName);
            }
        }

        private async Task ObserveResolvedAsync(ToolGuideResolver.Resolved resolved, string toolName)
        {
            if (resolved.Guides.Count == 0)
                return;

            // Every later call to tools this run already triggered on: nothing to look up.
            lock (_gate)
            {
                if (resolved.Guides.All(_triggered.Contains))
                    return;
            }

            var guideNames = new List<string>(resolved.Guides);
            if (resolved.McpServer is { } server)
            {
                // mcp/{server}/{area} sub-skills guide the same server.
                var prefix = $"mcp/{server}/";
                guideNames.AddRange((await store.ListAsync())
                    .Where(s => s.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .Select(s => s.Name));
            }

            List<string> fresh;
            lock (_gate)
                fresh = guideNames.Where(g => !_triggered.Contains(g)).ToList();
            if (fresh.Count == 0)
                return;

            // Only a guide that requires something counts as triggered: one created or linked
            // (set_skill_requires) later in this run still loads its requirements on the next call.
            var guides = new List<Skill>();
            foreach (var name in fresh)
            {
                if (await store.GetAsync(name) is { } guide && SkillRequires.Clean(guide.Requires).Count > 0)
                    guides.Add(guide);
            }
            lock (_gate)
                guides = guides.Where(g => _triggered.Add(g.Name)).ToList();
            if (guides.Count == 0)
                return;

            HashSet<string> loaded;
            lock (_gate)
                loaded = new HashSet<string>(_loaded, StringComparer.OrdinalIgnoreCase);
            // A guide's own body never comes in through this path, so it isn't "already loaded".
            var expansion = await SkillRequires.ExpandAsync(store, guides, loaded);

            var notes = new List<ChatMessage>();
            var now = DateTimeOffset.UtcNow;
            lock (_gate)
            {
                foreach (var guide in guides)
                    _requiredByGuide.TryAdd(guide.Name, []);

                foreach (var required in expansion.Skills)
                {
                    if (!_loaded.Add(required.Skill.Name))
                        continue;
                    notes.Add(new ChatMessage(ChatRole.System, RequiredSkillFraming.Wrap(required))
                        .Tag(ContextCategory.SkillBody));
                    RecordRequired(guides, required.Skill.Name);
                }

                // Skills already in context still belong to these guides for aging refresh.
                foreach (var guide in guides)
                {
                    foreach (var name in SkillRequires.Clean(guide.Requires))
                    {
                        if (_loaded.Contains(name))
                            RecordRequired([guide], name);
                    }
                }

                var newlyMissing = expansion.Missing
                    .Where(m => _reportedMissing.Add($"{m.RequiredBy}→{m.Name}"))
                    .ToList();
                if (newlyMissing.Count > 0)
                    notes.Add(new ChatMessage(ChatRole.System, SkillRequires.MissingNote(newlyMissing))
                        .Tag(ContextCategory.SkillSummaries));
                foreach (var m in newlyMissing)
                {
                    logger.LogWarning(
                        "Skill {Owner} requires {Missing}, which does not exist (session {SessionId})",
                        m.RequiredBy, m.Name, sessionId);
                }

                _pending.AddRange(notes);
            }

            foreach (var required in expansion.Skills)
            {
                // Loading counts as use, so the dream prune keeps the shared rules.
                await store.TouchLastUsedAsync(required.Skill.Name, now);
            }

            if (expansion.Skills.Count > 0)
            {
                logger.LogInformation(
                    "Injected required skill(s) {Skills} for tool {Tool} via guide(s) {Guides} (session {SessionId})",
                    string.Join(", ", expansion.Skills.Select(s => s.Skill.Name)), toolName,
                    string.Join(", ", guides.Select(g => g.Name)), sessionId);
            }
        }

        private void RecordRequired(IEnumerable<Skill> guides, string name)
        {
            foreach (var guide in guides)
            {
                var list = _requiredByGuide[guide.Name];
                if (!list.Contains(name, StringComparer.OrdinalIgnoreCase))
                    list.Add(name);
            }
        }

        /// <summary>The notes queued since the last call, oldest first.</summary>
        public IReadOnlyList<ChatMessage> TakePending()
        {
            lock (_gate)
            {
                if (_pending.Count == 0)
                    return [];
                var taken = _pending.ToList();
                _pending.Clear();
                return taken;
            }
        }

        private static bool Covers(ToolGuideResolver.Resolved resolved, string guide) =>
            resolved.Guides.Contains(guide, StringComparer.OrdinalIgnoreCase)
            || (resolved.McpServer is { } server
                && guide.StartsWith($"mcp/{server}/", StringComparison.OrdinalIgnoreCase));
    }

    private static readonly AsyncLocal<State?> Current = new();

    /// <summary>The active run's state, or null outside a run.</summary>
    public static State? Value => Current.Value;

    /// <summary>Binds <paramref name="state"/> to the current async flow until disposed.</summary>
    public static IDisposable Set(State? state)
    {
        var previous = Current.Value;
        Current.Value = state;
        return new Scope(previous);
    }

    private sealed class Scope(State? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}
