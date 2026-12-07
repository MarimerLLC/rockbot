using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace RockBot.Host;

/// <summary>
/// The system messages for a scheduled task's explicit <see cref="ScheduledTask.Skills"/> (#910):
/// each named skill's body, the skills those require, and a note for any name that matches no
/// skill. Bodies already in the fire's context (recalled from the task description) are skipped.
/// </summary>
public static class TaskSkillInjection
{
    /// <summary>The messages to insert for <paramref name="task"/>; empty when it names no skills.</summary>
    public static async Task<IReadOnlyList<ChatMessage>> BuildAsync(
        ISkillStore store, ScheduledTask task, IEnumerable<ChatMessage> context, ILogger logger)
    {
        var names = SkillRequires.Clean(task.Skills);
        if (names.Count == 0)
            return [];

        try
        {
            var inContext = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var message in context)
            {
                if (AgentLoopRunner.TryExtractLoadedSkillName(message, out var loaded))
                    inContext.Add(loaded);
            }

            var messages = new List<ChatMessage>();
            var roots = new List<Skill>();
            var missing = new List<SkillRequires.Missing>();
            var requiredBy = $"the scheduled task '{task.Name}'";
            var now = DateTimeOffset.UtcNow;
            foreach (var name in names)
            {
                var skill = await store.GetAsync(name);
                if (skill is null)
                {
                    missing.Add(new SkillRequires.Missing(name, $"scheduled task {task.Name}"));
                    continue;
                }
                roots.Add(skill);
                if (!inContext.Add(skill.Name))
                    continue;
                // Pinned: the task needs them until its report is written, not just while tools run.
                messages.Add(new ChatMessage(ChatRole.System, RequiredSkillFraming.Wrap(skill, requiredBy, pinned: true))
                    .Tag(ContextCategory.SkillBody));
                await store.TouchLastUsedAsync(skill.Name, now);
            }

            var expansion = await SkillRequires.ExpandAsync(store, roots, inContext);
            foreach (var required in expansion.Skills)
            {
                messages.Add(new ChatMessage(ChatRole.System, RequiredSkillFraming.Wrap(required, pinned: true))
                    .Tag(ContextCategory.SkillBody));
                await store.TouchLastUsedAsync(required.Skill.Name, now);
            }
            missing.AddRange(expansion.Missing);

            if (missing.Count > 0)
            {
                messages.Add(new ChatMessage(ChatRole.System, SkillRequires.MissingNote(missing))
                    .Tag(ContextCategory.SkillSummaries));
                foreach (var m in missing)
                {
                    logger.LogWarning("{Owner} requires skill {Missing}, which does not exist",
                        m.RequiredBy, m.Name);
                }
            }

            var injectedNames = roots.Select(r => r.Name).Concat(expansion.Skills.Select(s => s.Skill.Name)).ToList();
            if (injectedNames.Count > 0)
                logger.LogInformation("Scheduled task '{Task}': injected skill(s) {Skills}",
                    task.Name, string.Join(", ", injectedNames));
            return messages;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Loading the skills of scheduled task '{Task}' failed", task.Name);
            return [];
        }
    }
}
