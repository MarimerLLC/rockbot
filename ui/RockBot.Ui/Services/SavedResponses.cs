namespace RockBot.Ui.Services;

/// <summary>One response the user saved from an agent reply bubble (UI.5b): the text as it stood,
/// an optional label, the thread it was saved in, and when. Saved responses live in this
/// browser's storage (chat.js), not at the Host — they are this browser's copies.</summary>
public sealed record SavedResponse(string Id, string Label, string Text, string ThreadId, DateTimeOffset SavedAt);

/// <summary>
/// The list operations behind the Saved responses panel (UI.5b): adding keeps the newest first
/// and the cap, removing drops one, and the panel's line for an entry is its label or — when it
/// carries none — the response's first line. Pure helpers; the page reads and writes the storage.
/// </summary>
public static class SavedResponses
{
    /// <summary>The most responses the list holds: the newest of them. An add past the cap drops
    /// the oldest.</summary>
    public const int Max = 200;

    /// <summary>The delete button's asking-again line, as the Schedules panel's cancel confirm is
    /// (app.js's confirmCancel): two clicks, not the browser's confirm.</summary>
    public const string DeleteConfirm = "Delete? Click again";

    /// <summary>How long the delete button waits before it asks again after being armed.</summary>
    public static readonly TimeSpan ConfirmTime = TimeSpan.FromSeconds(4);

    /// <summary>Remembers a saved response, newest first; the oldest go past the cap.</summary>
    public static IReadOnlyList<SavedResponse> Add(IReadOnlyList<SavedResponse> items, SavedResponse item)
    {
        var list = new List<SavedResponse>(items.Count + 1) { item };
        list.AddRange(items);
        return list.Count > Max ? list[..Max] : list;
    }

    /// <summary>Removes a saved response; one that isn't there changes nothing.</summary>
    public static IReadOnlyList<SavedResponse> Remove(IReadOnlyList<SavedResponse> items, string id) =>
        [.. items.Where(item => item.Id != id)];

    /// <summary>The panel's line for an entry: its label, or the first line of its text when it
    /// carries no label.</summary>
    public static string DisplayLabel(SavedResponse item)
    {
        if (!string.IsNullOrWhiteSpace(item.Label))
            return item.Label.Trim();
        foreach (var line in item.Text.Split('\n'))
        {
            if (line.Trim() is { Length: > 0 } first)
                return first.Trim();
        }
        return "Saved response";
    }
}