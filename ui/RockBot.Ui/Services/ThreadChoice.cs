namespace RockBot.Ui.Services;

/// <summary>
/// Which conversation the chat page opens, as the plain client's start does (src/RockBot.Host/ui/app.js):
/// the thread this browser last had open, while the Host's list still carries it; else the newest user
/// thread; else a new conversation. Pure helper — the page brings the thread list and the remembered id
/// (chat.js, keyed per signed-in user like the transcript cache and the saved responses).
/// </summary>
public static class ThreadChoice
{
    /// <summary>The thread to open: the remembered one while the Host lists it, else the newest user
    /// thread — the Host lists most recently active first, and LastActivity decides, equal times keeping
    /// the list's order — else null, a new conversation.</summary>
    public static string? Choose(IReadOnlyList<ThreadInfo> threads, string? remembered)
    {
        if (!string.IsNullOrWhiteSpace(remembered) && threads.Any(t => t.Id == remembered))
            return remembered;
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