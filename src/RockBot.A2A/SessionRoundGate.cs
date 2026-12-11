namespace RockBot.A2A;

/// <summary>
/// Lets one InputRequired round run at a time per session (#914). Agent calls from one session
/// can be in flight together (a wisp's <c>for_each</c> or <c>parallel</c> group); when two of
/// those agents ask for input, each round adds a synthetic user turn and an assistant turn to
/// the session's conversation. Run together, the turns would interleave and each round's agent
/// loop would see the other's question. Rounds for different sessions don't wait on each other.
/// An entry lives only while a round holds or waits for it.
/// </summary>
internal sealed class SessionRoundGate
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>
    /// Waits until no other round holds <paramref name="sessionId"/>; dispose the result to let the
    /// next one in. When the round has to wait — the immediate acquire failed —
    /// <paramref name="onQueued"/> is invoked once, synchronously, just before the async wait
    /// starts, so the caller can tell a queued round from one that entered at once.
    /// </summary>
    public async Task<IDisposable> EnterAsync(string sessionId, CancellationToken ct, Action? onQueued = null)
    {
        Entry entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(sessionId, out entry!))
                _entries[sessionId] = entry = new Entry();
            entry.Users++;
        }

        try
        {
            // #948: fail an already-cancelled round at the door, before the fast path lets it in.
            ct.ThrowIfCancellationRequested();
            if (!entry.Semaphore.Wait(0))
            {
                onQueued?.Invoke();
                await entry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
            }
        }
        catch
        {
            Leave(sessionId, entry);
            throw;
        }

        return new Releaser(this, sessionId, entry);
    }

    /// <summary>Sessions with a round running or waiting. For tests.</summary>
    internal int ActiveSessions
    {
        get { lock (_entries) return _entries.Count; }
    }

    private void Leave(string sessionId, Entry entry)
    {
        lock (_entries)
        {
            if (--entry.Users > 0)
                return;
            _entries.Remove(sessionId);
            entry.Semaphore.Dispose();
        }
    }

    private sealed class Entry
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }

    private sealed class Releaser(SessionRoundGate gate, string sessionId, Entry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            entry.Semaphore.Release();
            gate.Leave(sessionId, entry);
        }
    }
}
