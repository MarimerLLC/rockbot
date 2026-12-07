using RockBot.Skills;

namespace RockBot.Host;

/// <summary>
/// Framing for a skill body loaded because another skill requires it (#910): the shared rules
/// for a kind of work, linked from the guide of the tools that do it.
/// </summary>
/// <remarks>
/// Unlike <see cref="SkillRecallFraming"/>, this is not a keyword guess: the link was set on
/// purpose (<c>set_skill_requires</c>), so the body is presented as standing rules to follow,
/// not as reference material to ignore when it doesn't fit. The text starts with the plain
/// <c>"Skill: {name}\n"</c> line, so skill-body aging
/// (<see cref="AgentLoopRunner.TryExtractLoadedSkillName"/>) tracks and unloads it like any
/// other injected body.
/// </remarks>
public static class RequiredSkillFraming
{
    /// <summary>The note placed between the name line and the body.</summary>
    internal static string Note(string requiredBy) =>
        $"[Required skill — loaded because {requiredBy} requires it. These are the standing rules for " +
        "this kind of work: follow them wherever they apply, alongside the task you were given.]";

    /// <summary>
    /// Starts the note line of a body pinned for the whole run (a scheduled task's own skills):
    /// skill-body aging leaves it in place.
    /// </summary>
    internal const string PinnedTag = "[pinned] ";

    /// <summary>True when <paramref name="text"/> is a skill body pinned for the whole run.</summary>
    internal static bool IsPinned(string? text) =>
        text is not null && text.StartsWith("Skill: ", StringComparison.Ordinal)
        && text.IndexOf('\n') is var newline and >= 0
        && text.AsSpan(newline + 1).StartsWith(PinnedTag, StringComparison.Ordinal);

    /// <summary>The system-message text for <paramref name="required"/>.</summary>
    public static string Wrap(SkillRequires.Required required, bool pinned = false) =>
        Wrap(required.Skill, $"'{required.RequiredBy}'", pinned);

    /// <summary>
    /// The system-message text for <paramref name="skill"/>, loaded because
    /// <paramref name="requiredBy"/> (a phrase, e.g. <c>the scheduled task 'x'</c>) requires it.
    /// A <paramref name="pinned"/> body stays loaded for the whole run.
    /// </summary>
    public static string Wrap(Skill skill, string requiredBy, bool pinned = false)
    {
        var note = pinned ? PinnedTag + Note(requiredBy) : Note(requiredBy);
        var body = $"Skill: {skill.Name}\n{note}\n\n{SkillRequires.BodyOf(skill)}";
        var manifestBlock = SkillTools.FormatManifestBlock(skill.Name, skill.Manifest);
        if (manifestBlock.Length > 0)
            body += "\n" + manifestBlock;
        return body;
    }
}
