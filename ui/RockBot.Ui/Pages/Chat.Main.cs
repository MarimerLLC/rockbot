using Microsoft.JSInterop;
using RockBot.Ui.Services;

namespace RockBot.Ui.Pages;

/// <summary>The one Main chat: its timeline, older messages, and what other devices do in the open
/// conversation.</summary>
public partial class Chat
{
    private readonly Timeline _timeline = new();
    private bool _loadingOlder;

    // This tab's own conversation (sessionStorage): a reload stays in a side topic, a new tab opens Main.
    private string? _tabThread;

    // The Host's news of the open conversation, until the debounce looks at it; how many messages each
    // run has taken; and the run this page streams, which it needs no news of.
    private readonly List<ThreadNews> _news = [];
    private readonly Dictionary<string, int> _runInputs = new(StringComparer.Ordinal);
    private string? _ownRun;
    private CancellationTokenSource? _newsReload;
    private bool _feedDropped;

    private bool MainOpen => _threadId.Length > 0 && _threadId == _threads?.Main;

    /// <summary>Main exists and another conversation is open: the bar with the way back shows.</summary>
    private bool InSideTopic => _threadId.Length > 0 && _threads?.Main is { } main && main != _threadId;

    private bool CanSetMain => !_uploading && _threads?.Threads.Any(t => t.Id == _threadId && t.Kind == "user") == true;

    private bool CanShowOlder => _items is not null && !_refreshing && _timeline.ThreadId == _threadId && _timeline.HasOlder;

    /// <summary>The open conversation became Main, or stopped being it, on another device: the
    /// transcript on screen has to gain or lose the feed items.</summary>
    private bool TimelineStale =>
        _items is not null && !_refreshing && MainOpen != (_timeline.IsMain && _timeline.ThreadId == _threadId);

    private DateTimeOffset? MainSince(string threadId) =>
        threadId == _threads?.Main ? _threads.Threads.FirstOrDefault(t => t.Id == threadId)?.Created : null;

    private Task<TimelinePage> LoadNewestAsync(string threadId, CancellationToken token = default) =>
        _timeline.FetchAsync(Host, threadId, MainSince(threadId), ct: token);

    // The card's badge says what kind of session it is; the name is enough here.
    private string FeedSource(string sessionId) =>
        _threads?.Threads.FirstOrDefault(t => t.Id == sessionId) is { } thread ? ThreadListText.DisplayName(thread) : sessionId;

    private Task BackToMainAsync() => SelectThreadAsync(_threads?.Main);

    /// <summary>Makes the open conversation Main, or an ordinary one again. Its history stays as it is.</summary>
    private async Task SetMainAsync(bool main)
    {
        await CloseMoreAsync();
        _threadActionError = null;
        try
        {
            await Host.SetMainAsync(_threadId, main);
        }
        catch (Exception ex) when (ex is HostRefusedException || IsHostFailure(ex))
        {
            _threadActionError = ex.Message;
            return;
        }
        await RefreshAsync();
        await RememberOpenThreadAsync();
    }

    private async Task ShowOlderAsync()
    {
        if (_loadingOlder || !CanShowOlder)
            return;
        var threadId = _threadId;
        var start = _timeline.Start;
        _loadingOlder = true;
        try
        {
            var page = await _timeline.FetchAsync(Host, threadId, MainSince(threadId), older: true);
            if (threadId != _threadId || _timeline.ThreadId != threadId || _timeline.Start != start || _items is null)
                return; // the reader moved on, or a reload changed what this page would go before
            await JS.InvokeVoidAsync("chatHelpers.keepPlace", ".chat-messages");
            // Into the same list: a run in progress writes to it.
            _items.InsertRange(0, _timeline.ShowOlder(page));
        }
        catch (Exception ex) when (IsHostFailure(ex))
        {
            _threadActionError = $"Can't load older messages: {ex.Message}";
        }
        finally
        {
            _loadingOlder = false;
        }
    }

    /// <summary>Shows in Main what the feed brought since the last look. Not while a run streams here:
    /// a card must not split the reply that is being written.</summary>
    private void FoldFeed()
    {
        if (_running || _items is null || !MainOpen || _timeline.ThreadId != _threadId)
            return;
        foreach (var notification in Feed.Notifications.Reverse())
        {
            if (_timeline.Take(notification) is { } item)
                Timeline.Insert(_items, item);
        }
    }

    /// <summary>What is on screen counts as read: everything with the feed panel or Main open, else the
    /// open conversation's own.</summary>
    private async Task MarkShownReadAsync()
    {
        if (_activityOpen)
            await MarkReadAsync();
        else if (!(MainOpen && _running) && await PageVisibleAsync())
            await MarkReadAsync(MainOpen ? null : _threadId);
    }

    /// <summary>A run took a message or ended in one of the user's conversations, here or on another
    /// device: the list follows, and the open conversation when it isn't this page's own run.</summary>
    private void OnThreadNews(ThreadNews news) => _ = InvokeAsync(() =>
    {
        if (_disposed)
            return;
        RefreshThreadListSoon();
        if (news.ThreadId != _threadId)
            return;
        _news.Add(news);
        if (news.Kind == "input")
            _runInputs[news.RunId] = _runInputs.GetValueOrDefault(news.RunId) + 1;
        Stop(_newsReload);
        _ = ReloadForNewsAsync((_newsReload = new CancellationTokenSource()).Token);
    });

    private async Task ReloadForNewsAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(FeedDebounceMs, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        // This page shows its own run as it goes, and a reload would drop its tool cards. A second
        // message in it came from somewhere else.
        var others = _news.Any(n => n.ThreadId == _threadId
            && (n.RunId != _ownRun || (n.Kind == "input" && _runInputs.GetValueOrDefault(n.RunId) > 1)));
        _news.Clear();
        if (others)
            ReloadOpenThreadSoon();
    }

    /// <summary>The news sent while the feed's stream was down is lost: once it is back, look.</summary>
    private void CatchUpAfterDrop()
    {
        if (Feed.State == FeedState.Reconnecting)
        {
            _feedDropped = true;
        }
        else if (_feedDropped && Feed.State == FeedState.Connected)
        {
            _feedDropped = false;
            RefreshThreadListSoon();
            if (_threadId.Length > 0)
                ReloadOpenThreadSoon();
        }
    }
}
