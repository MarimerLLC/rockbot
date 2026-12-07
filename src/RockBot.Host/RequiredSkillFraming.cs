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

    /// <summary>The system-message text for <paramref name="required"/>.</summary>
    public static string Wrap(SkillRequires.Required required) =>
        Wrap(required.Skill, $"'{required.RequiredBy}'");

    /// <summary>
    /// The system-message text for <paramref name="skill"/>, loaded because
    /// <paramref name="requiredBy"/> (a phrase, e.g. <c>the scheduled task 'x'</c>) requires it.
    /// </summary>
    public static string Wrap(Skill skill, string requiredBy)
    {
        var body = $"Skill: {skill.Name}\n{Note(requiredBy)}\n\n{SkillRequires.BodyOf(skill)}";
        var manifestBlock = SkillTools.FormatManifestBlock(skill.Name, skill.Manifest);
        if (manifestBlock.Length > 0)
            body += "\n" + manifestBlock;
        return body;
    }
}
