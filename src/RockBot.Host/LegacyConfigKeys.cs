using Microsoft.Extensions.Configuration;

namespace RockBot.Host;

/// <summary>
/// Configuration keys renamed when scheduled tasks became schedules (#922). For one release an old
/// key still works: <see cref="Resolve"/> gives its value to the new key when the new key has none,
/// and reports each key it carried over so the host can log a warning. A follow-up issue removes this.
/// </summary>
/// <remarks>
/// A deliberate, temporary exception to "no custom config mechanisms": every value still comes from
/// the standard sources (appsettings, environment, user secrets, Kubernetes); this only reads them
/// under a renamed key, through a standard in-memory source, for one release.
/// </remarks>
public static class LegacyConfigKeys
{
    /// <summary>
    /// Old key → new key. A <c>*</c> segment matches any one segment and carries over to the new key
    /// (<c>ModelBehaviors:Models:deepseek:ScheduledTaskResultMode</c> →
    /// <c>ModelBehaviors:Models:deepseek:ScheduleResultMode</c>).
    /// </summary>
    public static readonly IReadOnlyList<(string OldKey, string NewKey)> Renames =
    [
        ("ModelBehaviors:Models:*:ScheduledTaskResultMode", "ModelBehaviors:Models:*:ScheduleResultMode"),
        ("Dream:ScheduledTaskEfficiencyEnabled", "Dream:ScheduleEfficiencyEnabled"),
        ("Dream:ScheduledTaskEfficiencyDirectivePath", "Dream:ScheduleEfficiencyDirectivePath"),
        ("ScheduledTaskCost:*", "ScheduleCost:*"),
        ("SavedResponses:MaxScheduledRunsPerTask", "SavedResponses:MaxRunsPerSchedule"),
    ];

    /// <summary>
    /// The values to add, as an in-memory source, for each new key whose old key
    /// <paramref name="configuration"/> sets and whose new key it doesn't, with one warning per key.
    /// Call it once every other source has been added and before any section is bound.
    /// </summary>
    public static (IReadOnlyDictionary<string, string?> Values, IReadOnlyList<string> Warnings) Resolve(IConfiguration configuration)
    {
        var copied = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();

        foreach (var (key, value) in configuration.AsEnumerable())
        {
            if (value is null)
                continue;

            foreach (var (oldKey, newKey) in Renames)
            {
                if (MapKey(key, oldKey, newKey) is not { } mapped
                    || configuration[mapped] is not null
                    || copied.ContainsKey(mapped))
                    continue;

                copied[mapped] = value;
                warnings.Add(
                    $"Configuration key '{key}' has the name it had before schedules were renamed (#922); " +
                    $"it is read as '{mapped}' for one release. Rename it to '{mapped}'.");
            }
        }

        return (copied, warnings);
    }

    /// <summary>
    /// The new key for <paramref name="key"/> when it matches <paramref name="oldPattern"/>, with each
    /// <c>*</c> filled from the segment it matched; otherwise null.
    /// </summary>
    internal static string? MapKey(string key, string oldPattern, string newPattern)
    {
        var segments = key.Split(ConfigurationPath.KeyDelimiter);
        var pattern = oldPattern.Split(ConfigurationPath.KeyDelimiter);
        if (segments.Length != pattern.Length)
            return null;

        var captured = new Queue<string>();
        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == "*")
                captured.Enqueue(segments[i]);
            else if (!string.Equals(pattern[i], segments[i], StringComparison.OrdinalIgnoreCase))
                return null;
        }

        return string.Join(ConfigurationPath.KeyDelimiter,
            newPattern.Split(ConfigurationPath.KeyDelimiter).Select(s => s == "*" ? captured.Dequeue() : s));
    }
}
