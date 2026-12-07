namespace RockBot.Host;

/// <summary>
/// Keeps <see cref="ScheduledTask.Skills"/> pointing at real skills (#910): when a skill is renamed
/// or merged, its tasks follow it; when it is deleted, the link is removed.
/// </summary>
public static class ScheduledTaskSkills
{
    /// <summary>
    /// Points every task skill link to <paramref name="oldName"/> at <paramref name="newName"/>, or
    /// removes it when <paramref name="newName"/> is null. Returns the names of the tasks changed.
    /// </summary>
    public static async Task<IReadOnlyList<string>> RewriteReferencesAsync(
        IScheduledTaskStore store, string oldName, string? newName)
    {
        var changed = new List<string>();
        foreach (var task in await store.ListAsync())
        {
            if (task.Skills is not { Count: > 0 } skills
                || !skills.Contains(oldName, StringComparer.OrdinalIgnoreCase))
                continue;

            var updated = SkillRequires.Clean(skills
                .Select(n => n.Equals(oldName, StringComparison.OrdinalIgnoreCase) ? newName : n)
                .OfType<string>());
            if (await store.UpdateSkillsAsync(task.Name, updated))
                changed.Add(task.Name);
        }
        return changed;
    }
}
