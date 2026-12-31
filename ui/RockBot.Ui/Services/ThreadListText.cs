using System.Globalization;

namespace RockBot.Ui.Services;

/// <summary>
/// How the conversation picker groups and labels threads, as the plain client's renderThreads()
/// does it (src/RockBot.Host/ui/app.js at 3d02433, since retired): threads grouped by kind — Chats, Schedules, Other
/// agents, Operations — and each option reading its name, its model, its last activity and
/// whether it is working. Pure helper — the page brings the thread list and the browser's zone.
/// </summary>
public static class ThreadListText
{
    /// <summary>The group user threads ride in (app.js's "Chats"), and where the picker puts the
    /// open thread the list doesn't know yet — a new conversation.</summary>
    public const string ChatsLabel = "Chats";

    /// <summary>The group the Main conversation has to itself, first.</summary>
    public const string MainLabel = "Main";

    // The kinds the picker knows a label for, in the order the plain client's sidebar shows
    // them; a kind outside this list gets a group of its own, last.
    private static readonly (string Kind, string Label)[] Known =
    [
        ("user", ChatsLabel),
        ("schedule", "Schedules"),
        ("a2a", "Other agents"),
        ("operations", "Operations"),
    ];

    /// <summary>The threads as groups: Main, then the order above, empty groups left out; a group's
    /// threads keep the list's order. A kind the picker doesn't know goes in a last group of
    /// its own, labelled with the kind itself, in the order the list first shows them.</summary>
    public static IReadOnlyList<(string Label, IReadOnlyList<ThreadInfo> Threads)> Group(IEnumerable<ThreadInfo> threads, string? main = null)
    {
        var all = threads.ToArray();
        var groups = new List<(string Label, IReadOnlyList<ThreadInfo> Threads)>();
        if (all.FirstOrDefault(t => t.Id == main) is { } mainThread)
        {
            groups.Add((MainLabel, [mainThread]));
            all = [.. all.Where(t => t.Id != main)];
        }
        foreach (var (kind, label) in Known)
        {
            var members = all.Where(t => t.Kind == kind).ToArray();
            if (members.Length > 0)
                groups.Add((label, members));
        }
        foreach (var kind in all.Select(t => t.Kind).Distinct(StringComparer.Ordinal)
                     .Where(kind => !Known.Any(known => known.Kind == kind)))
            groups.Add((string.IsNullOrWhiteSpace(kind) ? "Other" : kind, [.. all.Where(t => t.Kind == kind)]));
        return groups;
    }

    /// <summary>One thread's option text (app.js's thread line): its name, its model — left out
    /// when it has none — its last activity in the browser's zone, and "working" while it runs.
    /// The kind is the group's, not the option's.</summary>
    public static string Label(ThreadInfo thread, TimeZoneInfo zone)
    {
        var parts = new List<string> { DisplayName(thread) };
        if (!string.IsNullOrEmpty(thread.Model))
            parts.Add(thread.Model);
        parts.Add(TimeZoneInfo.ConvertTime(thread.LastActivity, zone).ToString("MMM d, h:mm tt", CultureInfo.InvariantCulture));
        if (thread.Running)
            parts.Add("working");
        return string.Join(" · ", parts);
    }

    /// <summary>A thread's name: its title when it has one, else its id.</summary>
    public static string DisplayName(ThreadInfo thread) =>
        string.IsNullOrWhiteSpace(thread.Title) ? thread.Id : thread.Title;
}