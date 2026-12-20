namespace RockBot.Ui.Services;

/// <summary>One message of a thread's cached transcript: what the transcript showed, with its
/// role and time — the working detail (tool cards, notices) is not cached, and the cache is the
/// browser's, never the Host's.</summary>
public sealed record CachedMessage(string Role, string Text, DateTimeOffset At);

/// <summary>One thread's cached transcript: the last messages this browser showed for it, newest
/// last, as the Host's history lists them.</summary>
public sealed record CachedThread(string ThreadId, IReadOnlyList<CachedMessage> Messages);

/// <summary>
/// The transcript cache (UI.5b): the last rendered history of each thread, kept in this browser's
/// storage so a page open or a thread switch shows it at once, until the Host's history replaces
/// it. Pure trimming helpers — the page reads and writes the storage (chat.js); the cache is
/// cleared on sign-out.
/// </summary>
public static class TranscriptCache
{
    /// <summary>The most messages one thread's cache holds: the last of them, the newest.</summary>
    public const int MaxMessagesPerThread = 200;

    /// <summary>The most threads the cache holds: the newest of them — the ones remembered
    /// last.</summary>
    public const int MaxThreads = 20;

    /// <summary>Remembers a thread's messages, newest thread first (a thread remembered again
    /// moves to the front), trimmed to the caps: the last <see cref="MaxMessagesPerThread"/>
    /// messages of the thread and the newest <see cref="MaxThreads"/> threads.</summary>
    public static IReadOnlyList<CachedThread> Remember(IReadOnlyList<CachedThread> threads, string threadId, IReadOnlyList<CachedMessage> messages)
    {
        var remembered = new CachedThread(threadId, TrimMessages(messages));
        var others = new List<CachedThread>(threads.Count);
        foreach (var thread in threads)
        {
            if (thread.ThreadId != threadId)
                others.Add(thread);
        }
        others.Insert(0, remembered);
        return Trim(others);
    }

    /// <summary>The cache as it stands, trimmed: the last <see cref="MaxMessagesPerThread"/>
    /// messages of each thread and the newest <see cref="MaxThreads"/> threads. Threads the
    /// storage carries out of order keep their order; the caps only cut.</summary>
    public static IReadOnlyList<CachedThread> Trim(IReadOnlyList<CachedThread> threads)
    {
        var trimmed = new List<CachedThread>(Math.Min(threads.Count, MaxThreads));
        foreach (var thread in threads)
        {
            if (trimmed.Count == MaxThreads)
                break;
            trimmed.Add(thread.Messages.Count > MaxMessagesPerThread
                ? thread with { Messages = [.. thread.Messages.TakeLast(MaxMessagesPerThread)] }
                : thread);
        }
        return trimmed;
    }

    private static IReadOnlyList<CachedMessage> TrimMessages(IReadOnlyList<CachedMessage> messages) =>
        messages.Count > MaxMessagesPerThread ? [.. messages.TakeLast(MaxMessagesPerThread)] : messages;
}