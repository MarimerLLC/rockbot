namespace RockBot.Ui.Services;

/// <summary>One page of a conversation as the Host gave it: its messages and, for Main, the feed items
/// of the same stretch of time, both oldest first. The page covers everything from <see cref="Start"/>
/// to where the next newer page starts.</summary>
public sealed record TimelinePage(
    string ThreadId, bool IsMain, IReadOnlyList<HistoryMessage> Messages, IReadOnlyList<Notification> Feed,
    DateTimeOffset Start, bool HasOlder);

/// <summary>
/// What the chat page has loaded of the open conversation: its newest messages, and the older ones the
/// reader asked for. In Main, what other sessions put in the feed (a briefing, a finished operation)
/// stands between the messages by its time. That is a display only: nothing here is sent to the agent,
/// which hears of the feed in its own way ("[Event: activity]").
/// </summary>
public sealed class Timeline
{
    public const int PageSize = 100;

    /// <summary>The most feed items one page shows. A stretch with more of them is cut there, and its
    /// older messages come with the next page, so no feed item is left out silently.</summary>
    public const int FeedPageSize = 200;

    // Kept by id, so that a reload shows the same entries: what the reader unfolded stays unfolded.
    private readonly SortedDictionary<long, Item> _messages = [];
    private readonly SortedDictionary<long, Item> _feed = [];

    public string? ThreadId { get; private set; }
    public bool IsMain { get; private set; }
    public bool HasOlder { get; private set; }

    /// <summary>The time the loaded part starts at.</summary>
    public DateTimeOffset Start { get; private set; }

    /// <summary>Reads the newest page of a conversation or, with <paramref name="older"/>, the page
    /// before what is loaded. Changes nothing: the caller decides, once it has the page, whether it is
    /// still wanted. <paramref name="mainSince"/> is when the conversation was made, if it is Main.</summary>
    public async Task<TimelinePage> FetchAsync(
        HostClient host, string threadId, DateTimeOffset? mainSince, bool older = false, CancellationToken ct = default)
    {
        long? before = older && _messages.Count > 0 ? _messages.Keys.First() : null;
        DateTimeOffset? end = older ? Start : null;
        var messages = await host.GetHistoryAsync(threadId, before, PageSize, ct);
        if (older)
            messages = [.. messages.Where(m => before is { } first ? m.Seq < first : m.At < end)];
        // A Host from before paging sends the whole history, which is more than a page or has nothing older.
        var hasOlder = messages.Count == PageSize;
        var start = hasOlder ? messages[0].At : mainSince ?? DateTimeOffset.MinValue;
        IReadOnlyList<Notification> feed = [];
        if (mainSince is not null)
        {
            feed = await host.GetNotificationsAsync(start, end, FeedPageSize, ct);
            if (feed.Count >= FeedPageSize)
            {
                hasOlder = true;
                start = feed[0].At;
                messages = [.. messages.Where(m => m.At >= start)];
            }
        }
        return new TimelinePage(threadId, mainSince is not null, messages, feed, start, hasOlder);
    }

    /// <summary>Takes the newest page in and returns the whole transcript. Older pages stay, unless this
    /// page doesn't reach back to them: then they go, rather than leave a gap nobody can see.</summary>
    public List<Item> Show(TimelinePage page)
    {
        var joins = !page.HasOlder
            || (page.Messages.Count > 0 && _messages.Count > 0 && page.Messages[0].Seq <= _messages.Keys.Last());
        if (page.ThreadId != ThreadId || page.IsMain != IsMain || !joins)
        {
            _messages.Clear();
            _feed.Clear();
            Start = DateTimeOffset.MaxValue;
        }
        ThreadId = page.ThreadId;
        IsMain = page.IsMain;
        Add(page);
        return Merge(_messages.Values, _feed.Values);
    }

    /// <summary>Takes an older page in and returns its entries, which go before the ones on screen.</summary>
    public List<Item> ShowOlder(TimelinePage page)
    {
        Add(page);
        return Merge(page.Messages.Select(m => _messages[m.Seq]),
            page.Feed.Where(n => _feed.ContainsKey(n.Id)).Select(n => _feed[n.Id]));
    }

    /// <summary>The entry for a feed item that has just arrived, or null when it has no place here: the
    /// conversation isn't Main, has it already, starts after it, or wrote it itself.</summary>
    public Item? Take(Notification notification) =>
        IsMain && notification.At >= Start && AddFeed(notification) ? _feed[notification.Id] : null;

    public bool Shows(long notificationId) => _feed.ContainsKey(notificationId);

    /// <summary>Puts a feed item where its time belongs: after the last entry that isn't newer.</summary>
    public static void Insert(List<Item> items, Item item)
    {
        var at = items.Count;
        while (at > 0 && items[at - 1].At > item.At)
            at--;
        items.Insert(at, item);
    }

    private void Add(TimelinePage page)
    {
        if (page.Start <= Start)
        {
            Start = page.Start;
            HasOlder = page.HasOlder;
        }
        foreach (var message in page.Messages)
            _messages.TryAdd(message.Seq, FromHistory(message));
        foreach (var notification in page.Feed)
            AddFeed(notification);
    }

    // Main's own replies to an event are in its history already.
    private bool AddFeed(Notification notification)
    {
        if (notification.SessionId == ThreadId || _feed.ContainsKey(notification.Id))
            return false;
        var item = new Item(ItemKind.Feed, notification.At) { Feed = notification };
        item.Text.Append(notification.Text);
        _feed.Add(notification.Id, item);
        return true;
    }

    private static List<Item> Merge(IEnumerable<Item> messages, IEnumerable<Item> feed)
    {
        var items = messages.ToList();
        foreach (var item in feed)
            Insert(items, item);
        return items;
    }

    private static Item FromHistory(HistoryMessage message)
    {
        // An event the session took isn't the user's words: shown folded, not as a bubble.
        if (message.Role == "user" && EventMessage.Parse(message.Text) is { } eventMessage)
            return new Item(ItemKind.Event, message.At) { Event = eventMessage };
        var item = new Item(message.Role == "user" ? ItemKind.User : ItemKind.Assistant, message.At);
        item.Text.Append(message.Text);
        return item;
    }
}
