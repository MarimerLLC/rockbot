namespace RockBot.Ui.Services;

/// <summary>One response the user saved from an agent reply bubble (UI.5b): the text as it stood,
/// an optional label, the thread it was saved in, and when. The Host keeps them, so every browser
/// shows the same list.</summary>
public sealed record SavedResponse(string Id, string Label, string Text, string ThreadId, DateTimeOffset SavedAt);

/// <summary>
/// The list operations behind the Saved responses panel (UI.5b): moving the responses an earlier
/// version kept in this browser's storage to the Host, showing the ones still waiting beside the
/// Host's, and the panel's line for an entry — its label or, when it carries none, the response's
/// first line. Pure helpers; the page reads and writes the storage and talks to the Host.
/// </summary>
public static class SavedResponses
{
    /// <summary>The delete button's asking-again line, as the Schedules panel's cancel confirm is
    /// (app.js's confirmCancel): two clicks, not the browser's confirm.</summary>
    public const string DeleteConfirm = "Delete? Click again";

    /// <summary>How long the delete button waits before it asks again after being armed.</summary>
    public static readonly TimeSpan ConfirmTime = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Sends this browser's responses to the Host, oldest first, and returns the ones it does not
    /// have yet, with why. One the Host refuses doesn't hold up the rest; a Host that can't be
    /// reached ends the attempt. Sending one twice is harmless, so a later try can start over.
    /// </summary>
    public static async Task<(IReadOnlyList<SavedResponse> Waiting, string? Error)> UploadAsync(
        IReadOnlyList<SavedResponse> items, Func<SavedResponse, Task> send)
    {
        var waiting = items.ToList();
        string? error = null;
        foreach (var item in items.Reverse())
        {
            try
            {
                await send(item);
                waiting.Remove(item);
            }
            catch (HostRefusedException ex)
            {
                error = ex.Message;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                return (waiting, ex.Message);
            }
        }
        return (waiting, error);
    }

    /// <summary>The panel's warning while responses wait in this browser: sign-out clears them.</summary>
    public static string WaitingNote(int count) =>
        $"{count} saved in this browser {(count == 1 ? "has" : "have")} not reached RockBot yet. Signing out would delete {(count == 1 ? "it" : "them")}. Open this panel again to retry.";

    /// <summary>The Host's responses and the ones still waiting in this browser, newest first; one
    /// that is in both shows once.</summary>
    public static IReadOnlyList<SavedResponse> Merge(IReadOnlyList<SavedResponse> host, IReadOnlyList<SavedResponse> waiting) =>
        [.. host.Concat(waiting).DistinctBy(item => item.Id).OrderByDescending(item => item.SavedAt)];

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