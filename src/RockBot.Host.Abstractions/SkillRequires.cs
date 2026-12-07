namespace RockBot.Host;

/// <summary>
/// Rules for <see cref="Skill.Requires"/> links (#910): which skills come in with a skill's body,
/// how far the links are followed, how big a required body may be, and how the links are kept
/// pointing at real skills when skills are renamed, merged or deleted.
/// </summary>
public static class SkillRequires
{
    /// <summary>How many links deep requirements are followed (a requires b requires c is depth 2).</summary>
    public const int MaxDepth = 2;

    /// <summary>Most required skills loaded by one trigger (one recalled body, one tool group).</summary>
    public const int MaxSkillsPerTrigger = 4;

    /// <summary>
    /// Longest required body injected in full. A longer one arrives as its summary and a pointer
    /// to <c>get_skill</c>.
    /// </summary>
    public const int InlineLimit = 6000;

    /// <summary>A required skill, and the skill whose link brought it in.</summary>
    public sealed record Required(Skill Skill, string RequiredBy);

    /// <summary>A required name that names no stored skill, and the skill that requires it.</summary>
    public sealed record Missing(string Name, string RequiredBy);

    /// <summary>What <see cref="ExpandAsync"/> found.</summary>
    public sealed record Expansion(IReadOnlyList<Required> Skills, IReadOnlyList<Missing> Missing)
    {
        /// <summary>Nothing required, nothing missing.</summary>
        public static readonly Expansion Empty = new([], []);
    }

    /// <summary>
    /// The skills <paramref name="roots"/> require, breadth first, up to <see cref="MaxDepth"/>
    /// links deep and at most <see cref="MaxSkillsPerTrigger"/> of them. A root, a name in
    /// <paramref name="alreadyLoaded"/> and a name seen before are not returned again (cycles end
    /// there), though an already-loaded skill's own requirements are still followed. Names that
    /// match no stored skill are returned in <see cref="Expansion.Missing"/>.
    /// </summary>
    public static async Task<Expansion> ExpandAsync(
        ISkillStore store,
        IEnumerable<Skill> roots,
        IReadOnlySet<string>? alreadyLoaded = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var frontier = new List<Skill>();
        foreach (var root in roots)
        {
            if (seen.Add(root.Name))
                frontier.Add(root);
        }

        var found = new List<Required>();
        var missing = new List<Missing>();
        for (var depth = 1; depth <= MaxDepth && frontier.Count > 0; depth++)
        {
            var next = new List<Skill>();
            foreach (var parent in frontier)
            {
                foreach (var name in Clean(parent.Requires))
                {
                    if (!seen.Add(name))
                        continue;

                    var skill = await store.GetAsync(name);
                    if (skill is null)
                    {
                        missing.Add(new Missing(name, parent.Name));
                        continue;
                    }

                    next.Add(skill);
                    if (alreadyLoaded?.Contains(skill.Name) == true)
                        continue;
                    if (found.Count >= MaxSkillsPerTrigger)
                        continue;
                    found.Add(new Required(skill, parent.Name));
                }
            }
            frontier = next;
        }

        return found.Count == 0 && missing.Count == 0 ? Expansion.Empty : new Expansion(found, missing);
    }

    /// <summary>
    /// The body text of a required skill: its content, or its summary and a <c>get_skill</c>
    /// pointer when the content is longer than <see cref="InlineLimit"/>.
    /// </summary>
    public static string BodyOf(Skill skill)
    {
        var content = skill.Content.Trim();
        if (content.Length <= InlineLimit)
            return content;

        var summary = string.IsNullOrWhiteSpace(skill.Summary)
            ? "(summary pending)"
            : skill.Summary.Trim();
        return summary + "\n\n" +
               $"This skill is too long to include here; load it with `get_skill(\"{skill.Name}\")` " +
               "before doing this kind of work.";
    }

    /// <summary>
    /// <paramref name="names"/> trimmed, without blanks and case-insensitive duplicates, in order.
    /// </summary>
    public static IReadOnlyList<string> Clean(IEnumerable<string>? names)
    {
        if (names is null)
            return [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var raw in names)
        {
            var name = raw?.Trim();
            if (!string.IsNullOrEmpty(name) && seen.Add(name))
                result.Add(name);
        }
        return result;
    }

    /// <summary>
    /// <paramref name="requires"/> with <paramref name="oldName"/> replaced by
    /// <paramref name="newName"/>, or removed when <paramref name="newName"/> is null; a link that
    /// would point at <paramref name="owner"/> itself is dropped. Returns null when nothing changed.
    /// </summary>
    public static IReadOnlyList<string>? Rewritten(
        IReadOnlyList<string>? requires, string owner, string oldName, string? newName)
    {
        if (requires is null || !requires.Contains(oldName, StringComparer.OrdinalIgnoreCase))
            return null;

        var replaced = requires.Select(n => n.Equals(oldName, StringComparison.OrdinalIgnoreCase) ? newName : n)
            .OfType<string>()
            .Where(n => !n.Equals(owner, StringComparison.OrdinalIgnoreCase));
        return Clean(replaced);
    }

    /// <summary>
    /// Points every stored link to <paramref name="oldName"/> at <paramref name="newName"/>, or
    /// removes it when <paramref name="newName"/> is null (the skill was deleted). Saves each
    /// skill that changed and returns their names. A list left empty is stored as null.
    /// </summary>
    public static async Task<IReadOnlyList<string>> RewriteReferencesAsync(
        ISkillStore store, string oldName, string? newName)
    {
        var changed = new List<string>();
        foreach (var skill in await store.ListAsync())
        {
            if (skill.Name.Equals(oldName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (Rewritten(skill.Requires, skill.Name, oldName, newName) is not { } updated)
                continue;

            await store.SaveAsync(skill with { Requires = updated.Count > 0 ? updated : null });
            changed.Add(skill.Name);
        }
        return changed;
    }

    /// <summary>The skills in <paramref name="skills"/> that require <paramref name="name"/>.</summary>
    public static IReadOnlyList<string> UsersOf(IEnumerable<Skill> skills, string name) =>
        skills.Where(s => !s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                          && (s.Requires?.Contains(name, StringComparer.OrdinalIgnoreCase) ?? false))
              .Select(s => s.Name)
              .ToList();

    /// <summary>
    /// The system note telling the model that <paramref name="missing"/> names no skill, so a
    /// broken link is never skipped silently.
    /// </summary>
    public static string MissingNote(IEnumerable<Missing> missing)
    {
        var lines = missing.Select(m =>
            $"- '{m.RequiredBy}' requires '{m.Name}', which does not exist.");
        return "Some required skills could not be loaded:\n" + string.Join("\n", lines) + "\n" +
               "Do not assume those rules. If the skill was renamed or merged, point the link at it with " +
               "set_skill_requires; otherwise tell the user the link is broken.";
    }
}
