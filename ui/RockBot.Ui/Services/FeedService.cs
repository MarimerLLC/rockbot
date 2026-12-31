using System.Net;

namespace RockBot.Ui.Services;

/// <summary>Where the feed loop is with the Host.</summary>
public enum FeedState
{
    /// <summary>The loop is opening (or re-opening) the feed stream.</summary>
    Reconnecting,

    /// <summary>The feed stream is open.</summary>
    Connected,

    /// <summary>The Host refused the feed (401/403); the loop stopped retrying.</summary>
    Refused,
}

/// <summary>
/// The feed of one Chat page's circuit: follows the Host's notifications while the page is open,
/// keeps them newest first (at most 300), and says when they arrive and when the read point
/// moves. The page — not the service — remembers in the browser's storage where the reader left
/// off (the last id seen and the last read, as the plain client's feedLast/feedRead do): the
/// loop runs off the circuit's thread, and the browser is only reachable from the circuit's.
/// One instance per circuit; the Chat page starts it, reacts to its events and disposes it with
/// itself. The loop never lets an exception reach the circuit: it retries after 5 s and stops on
/// dispose or on the Host's refusal (401/403).
/// </summary>
public sealed class FeedService : IDisposable
{
    private const int MaxNotifications = 300;

    /// <summary>The feed replays this much of the recent past when the page opens, so the panel
    /// isn't empty after a reload even when everything was read.</summary>
    private const int ResumeMargin = 50;

    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);

    private readonly HostClient _host;
    private readonly ILogger<FeedService> _logger;
    private readonly object _gate = new();
    private readonly List<Notification> _notifications = [];
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private long _lastSeen;
    private long _read;
    private readonly HashSet<long> _readInThread = []; // read past the read point, with older ones still unread

    public FeedService(HostClient host, ILogger<FeedService> logger)
    {
        _host = host;
        _logger = logger;
    }

    /// <summary>How many of the feed's notifications are newer than the read point.</summary>
    internal static int CountUnread(IReadOnlyList<Notification> notifications, long readId) =>
        notifications.Count(n => n.Id > readId);

    public FeedState State { get; private set; } = FeedState.Reconnecting;

    /// <summary>The feed so far, newest first.</summary>
    public IReadOnlyList<Notification> Notifications
    {
        get
        {
            lock (_gate)
                return [.. _notifications];
        }
    }

    /// <summary>The newest notification id this browser has seen (the loop's thread raises it).</summary>
    public long LastSeenId => Interlocked.Read(ref _lastSeen);

    /// <summary>The newest notification id the reader has read.</summary>
    public long ReadId => _read;

    public int UnreadCount
    {
        get
        {
            lock (_gate)
                return CountUnread(_notifications, _read) - _notifications.Count(n => n.Id > _read && _readInThread.Contains(n.Id));
        }
    }

    /// <summary>How often the feed's stream has connected.</summary>
    public int Connections { get; private set; }

    /// <summary>Raised from the loop's thread after a new notification arrived.</summary>
    public event Action<Notification>? OnNotification;

    /// <summary>Raised from the loop's thread with the news of a user's conversation.</summary>
    public event Action<ThreadNews>? OnThread;

    /// <summary>Raised from the loop's thread after the feed's state or read point changed.</summary>
    public event Action? OnChanged;

    /// <summary>Starts the follow loop from the place the page read out of the browser's storage.
    /// The Chat page calls this once, after its first render.</summary>
    public void Start(long lastSeenId, long readId)
    {
        if (_loop is not null)
            return;
        // What is remembered is the newer of the two; the replay starts fifty before the read
        // point, so unread notifications just before it replay and count too (the plain client's
        // start does the same).
        _lastSeen = Math.Max(lastSeenId, readId);
        _read = readId;
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => RunAsync(_cts.Token, Math.Max(0, readId - ResumeMargin)));
    }

    /// <summary>Reading everything the feed shows: true when the read point moved (the badge goes
    /// to zero), so the page knows to remember it in the browser. The Chat page calls this when
    /// the activity panel opens, and for what arrives while it is open.</summary>
    public bool MarkRead()
    {
        var lastSeen = Interlocked.Read(ref _lastSeen);
        if (_read >= lastSeen)
            return false;
        _read = lastSeen;
        RaiseChanged();
        return true;
    }

    /// <summary>Reading the notifications that <paramref name="shown"/> picks, because the conversation
    /// on screen shows them. The read point moves up to the oldest notification still unread; what was read past it
    /// is remembered here only. True when the read point moved.</summary>
    public bool MarkRead(Func<Notification, bool> shown)
    {
        bool moved;
        lock (_gate)
        {
            var added = 0;
            foreach (var n in _notifications.Where(n => n.Id > _read && shown(n)))
                if (_readInThread.Add(n.Id))
                    added++;
            if (added == 0)
                return false;
            var unread = _notifications.Where(n => n.Id > _read && !_readInThread.Contains(n.Id)).Select(n => n.Id).ToList();
            var read = unread.Count == 0
                ? _readInThread.Max()
                : _readInThread.Where(id => id < unread.Min()).DefaultIfEmpty(_read).Max();
            moved = read > _read;
            _read = Math.Max(_read, read);
            _readInThread.RemoveWhere(id => id <= _read);
        }
        RaiseChanged();
        return moved;
    }

    private async Task RunAsync(CancellationToken ct, long after)
    {
        while (!ct.IsCancellationRequested)
        {
            SetState(FeedState.Reconnecting);
            try
            {
                await foreach (var notification in _host.FollowNotificationsAsync(
                    after, ct, () => SetState(FeedState.Connected), news => OnThread?.Invoke(news)))
                {
                    Add(notification);
                    after = _lastSeen; // a re-connect resumes from what this page has seen
                }
                // The stream ended without an error (the Host restarted, a proxy timed out): reconnect.
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (HostRefusedException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                SetState(FeedState.Refused);
                return;
            }
            catch (Exception ex)
            {
                // Any other failure (the Host's 500, a dropped socket, a bad frame): reconnect.
                _logger.LogDebug(ex, "The feed's stream failed; reconnecting.");
            }

            try
            {
                await Task.Delay(ReconnectDelay, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void Add(Notification notification)
    {
        lock (_gate)
        {
            _lastSeen = Math.Max(_lastSeen, notification.Id);
            _notifications.Insert(0, notification);
            if (_notifications.Count > MaxNotifications)
                _notifications.RemoveAt(MaxNotifications);
        }
        try
        {
            OnNotification?.Invoke(notification);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "A feed handler failed.");
        }
    }

    private void SetState(FeedState state)
    {
        if (State == state)
            return;
        State = state;
        if (state == FeedState.Connected)
            Connections++;
        RaiseChanged();
    }

    private void RaiseChanged()
    {
        try
        {
            OnChanged?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "A feed handler failed.");
        }
    }

    public void Dispose() => _cts?.Cancel();
}
