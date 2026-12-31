namespace RockBot.Ui.Services;

/// <summary>
/// Which conversation the chat page opens, as the plain client's start does (src/RockBot.Host/ui/app.js at 3d02433, since retired):
/// the side topic this tab has open, so a reload stays in it; else Main; else the thread this browser
/// last had open, while the Host's list still carries it as a user thread; else the newest user thread; else a new conversation. Pure helper — the page brings the thread list and the
/// remembered id (chat.js, keyed per signed-in user like the transcript cache and the saved responses).
/// </summary>
public static class ThreadChoice
{
    /// <summary>The thread to open: this tab's own (<paramref name="tab"/>), then <paramref name="main"/>,
    /// then the remembered one, each while the Host lists it as a user thread — a
    /// schedule's or an operations session is not the reader's conversation to reopen — else the newest
    /// user thread, the Host listing most recently active first and LastActivity deciding, equal times
    /// keeping the list's order — else null, a new conversation.</summary>
    public static string? Choose(IReadOnlyList<ThreadInfo> threads, string? remembered, string? main = null, string? tab = null)
    {
        foreach (var id in new[] { tab, main, remembered })
        {
            if (!string.IsNullOrWhiteSpace(id) && threads.Any(t => t.Id == id && t.Kind == "user"))
                return id;
        }
        return threads
            .Where(t => t.Kind == "user")
            .OrderByDescending(t => t.LastActivity)
            .FirstOrDefault()?.Id;
    }

    /// <summary>The id a new conversation's thread carries, in the form the page's new-conversation
    /// button gives it (and the Host's new-thread endpoint makes): web-YYYY-MM-DD-hex.</summary>
    public static string NewThreadId() =>
        $"web-{DateTime.UtcNow:yyyy-MM-dd}-{Convert.ToHexStringLower(Guid.NewGuid().ToByteArray(), 0, 4)}";
}