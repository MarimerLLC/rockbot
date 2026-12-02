using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RockBot.Host;
using RockBot.Messaging;
using RockBot.UserProxy;

namespace RockBot.Agent.Notifications;

// User notifications (#896). UserNotificationService is the one place that publishes a
// UserNotification: the notify_user tool and the approval push service both call PublishAsync.
// Every notification passes dedupe, then (for the tool) the rate limit, then quiet hours, then
// routing, which picks the sinks and stamps them on the message as Targets. A notification that no
// sink takes — none available, quiet hours, every target failed, or no receipt in time — lands in a
// session as an ordinary reply instead, so it isn't lost. State is in memory: a restart forgets the
// dedupe window, the rate-limit bucket and the receipts still awaited.

/// <summary>What to notify the user about.</summary>
internal sealed record NotificationRequest
{
    public required string Title { get; init; }
    public required string Body { get; init; }

    /// <summary>One of <see cref="UserNotificationKinds"/>.</summary>
    public string Kind { get; init; } = UserNotificationKinds.Tool;

    /// <summary>One of <see cref="UserNotificationUrgency"/>.</summary>
    public string Urgency { get; init; } = UserNotificationUrgency.Normal;

    public string? Link { get; init; }
    public string? LinkLabel { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>The run's origin (<see cref="ActionGateScope.LogName"/>).</summary>
    public string RunOrigin { get; init; } = "unknown";

    /// <summary>Where it came from, in words.</summary>
    public string? Source { get; init; }

    /// <summary>The session the run served.</summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// True when the run serves a user conversation (<see cref="SessionId"/>), where a notification
    /// that isn't sent is saved. Otherwise it is saved in the scheduled session.
    /// </summary>
    public bool FromUserConversation { get; init; }
}

/// <summary>What became of a notification when it was published.</summary>
internal enum NotificationOutcome
{
    /// <summary>Published to <see cref="NotificationResult.Targets"/>.</summary>
    Sent,
    /// <summary>Not sent to any channel; saved in <see cref="NotificationResult.LandedSession"/>.</summary>
    LandedInSession,
    /// <summary>Over the rate limit; neither sent nor saved.</summary>
    RateLimited,
    /// <summary>The same notification went out at <see cref="NotificationResult.FirstSentAt"/>.</summary>
    Duplicate,
    /// <summary>No channel could take it and it isn't a kind that lands (an approval).</summary>
    NotSent,
}

/// <summary>Why a notification landed in a session instead of a channel.</summary>
internal enum LandingReason
{
    None,
    QuietHours,
    NoChannel,
}

internal sealed record NotificationResult(
    NotificationOutcome Outcome,
    IReadOnlyList<string> Targets,
    DateTimeOffset? FirstSentAt = null,
    string? LandedSession = null,
    LandingReason Reason = LandingReason.None,
    string? NotificationId = null);

/// <summary>Publishes notifications for the user. Implemented by <see cref="UserNotificationService"/>.</summary>
internal interface IUserNotificationPublisher
{
    Task<NotificationResult> PublishAsync(NotificationRequest request, CancellationToken ct);
}

/// <summary>A channel notifications can be routed to.</summary>
internal interface INotificationSink
{
    /// <summary>The name routes and <see cref="UserNotification.Targets"/> use.</summary>
    string Name { get; }

    /// <summary>True when the sink can deliver a notification of <paramref name="kind"/> now.</summary>
    bool CanDeliver(string kind);
}

/// <summary>Which sinks are available. In-process sinks register through DI.</summary>
internal interface INotificationSinkDirectory
{
    bool IsAvailable(string sink, string kind);
}

internal sealed class NotificationSinkDirectory(IEnumerable<INotificationSink> sinks) : INotificationSinkDirectory
{
    private readonly IReadOnlyList<INotificationSink> _sinks = [.. sinks];

    public bool IsAvailable(string sink, string kind) =>
        _sinks.Any(s => string.Equals(s.Name, sink, StringComparison.OrdinalIgnoreCase) && s.CanDeliver(kind));
}

/// <summary>
/// Publishes <see cref="UserNotification"/>s (#896) and settles them: waits for the targeted sinks'
/// receipts and lands a notification no sink delivered in a session.
/// </summary>
internal sealed partial class UserNotificationService(
    IMessagePublisher publisher,
    IMessageSubscriber subscriber,
    AgentIdentity agent,
    INotificationSinkDirectory sinks,
    AgentClock clock,
    IOptions<AgentHostOptions> options,
    ILogger<UserNotificationService> logger,
    IConversationMemory? conversationMemory = null,
    TimeProvider? time = null) : BackgroundService, IUserNotificationPublisher
{
    internal static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _recent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private double _tokens = double.NaN;
    private DateTimeOffset _refilledAt;

    private NotificationOptions Settings => options.Value.Notifications;

    private string NotificationTopic => $"{UserProxyTopics.Notification}.{agent.Name}";
    private string ReceiptTopic => $"{UserProxyTopics.NotificationReceipt}.{agent.Name}";

    /// <summary>A published notification waiting for its targets' receipts.</summary>
    private sealed class Pending(UserNotification notification, NotificationRequest request, DateTimeOffset deadline)
    {
        public UserNotification Notification { get; } = notification;
        public NotificationRequest Request { get; } = request;
        public DateTimeOffset Deadline { get; } = deadline;
        public HashSet<string> Failed { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<NotificationResult> PublishAsync(NotificationRequest request, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var isTool = request.Kind == UserNotificationKinds.Tool;
        var urgency = UserNotificationUrgency.Parse(request.Urgency) ?? UserNotificationUrgency.Normal;
        var id = "ntf-" + Guid.NewGuid().ToString("N")[..10];

        IReadOnlyList<string> targets;
        var quiet = false;
        lock (_gate)
        {
            // 1. Dedupe: the same title and text within the window, whatever the kind.
            var key = DedupeKey(request.Title, request.Body);
            var window = TimeSpan.FromMinutes(Math.Max(0, Settings.DedupeWindowMinutes));
            PruneRecent(now, window);
            if (window > TimeSpan.Zero && _recent.TryGetValue(key, out var first))
            {
                Audit(id, request, urgency, [], "duplicate", landed: false);
                return new NotificationResult(NotificationOutcome.Duplicate, [], FirstSentAt: first, NotificationId: id);
            }

            // 2. Rate limit: the model's notifications only.
            if (isTool && !TryTakeToken(now))
            {
                Audit(id, request, urgency, [], "rate-limited", landed: false);
                return new NotificationResult(NotificationOutcome.RateLimited, [], NotificationId: id);
            }

            if (window > TimeSpan.Zero)
                _recent[key] = now;

            // 3. Quiet hours: only a high-urgency notification reaches a channel.
            quiet = urgency != UserNotificationUrgency.High
                    && NotificationSettings.InQuietHours(options.Value, clock.Zone, now);

            // 4. Routing.
            targets = quiet ? [] : Route(request.Kind);
        }

        if (targets.Count == 0)
        {
            if (!isTool)
            {
                Audit(id, request, urgency, [], quiet ? "quiet-hours" : "no-channel", landed: false);
                return new NotificationResult(NotificationOutcome.NotSent, [], NotificationId: id);
            }
            var reason = quiet ? LandingReason.QuietHours : LandingReason.NoChannel;
            var session = await LandAsync(request, now, ct);
            Audit(id, request, urgency, [], quiet ? "quiet-hours" : "no-channel", landed: session is not null);
            return new NotificationResult(NotificationOutcome.LandedInSession, [], LandedSession: session, Reason: reason, NotificationId: id);
        }

        // 5. Publish, stamped with its targets.
        var notification = new UserNotification
        {
            NotificationId = id,
            Title = request.Title,
            Body = request.Body,
            Urgency = urgency,
            Link = request.Link,
            LinkLabel = request.LinkLabel,
            Tags = request.Tags,
            Kind = request.Kind,
            RunOrigin = request.RunOrigin,
            Source = request.Source,
            SessionId = request.SessionId,
            CreatedAt = now,
            Targets = targets,
        };
        var timeout = TimeSpan.FromSeconds(Settings.ReceiptTimeoutSeconds > 0 ? Settings.ReceiptTimeoutSeconds : 60);
        lock (_gate)
            _pending[id] = new Pending(notification, request, now + timeout);

        try
        {
            await publisher.PublishAsync(NotificationTopic, notification.ToEnvelope<UserNotification>(source: agent.Name), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            lock (_gate)
                _pending.Remove(id);
            logger.LogWarning(ex, "Could not publish notification {NotificationId}", id);
            if (!isTool)
            {
                Audit(id, request, urgency, targets, "publish-failed", landed: false);
                return new NotificationResult(NotificationOutcome.NotSent, [], NotificationId: id);
            }
            var session = await LandAsync(request, now, ct);
            Audit(id, request, urgency, targets, "publish-failed", landed: session is not null);
            return new NotificationResult(NotificationOutcome.LandedInSession, [], LandedSession: session,
                Reason: LandingReason.NoChannel, NotificationId: id);
        }

        return new NotificationResult(NotificationOutcome.Sent, targets, NotificationId: id);
    }

    /// <summary>Handles a sink's receipt: settles the notification once it is delivered or every target failed.</summary>
    internal async Task<MessageResult> HandleReceiptAsync(MessageEnvelope envelope, CancellationToken ct)
    {
        UserNotificationReceipt? receipt;
        try
        {
            receipt = envelope.GetPayload<UserNotificationReceipt>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read a notification receipt");
            return MessageResult.Ack;
        }
        if (receipt is null)
            return MessageResult.Ack;

        Pending? settled = null;
        var delivered = false;
        lock (_gate)
        {
            if (_pending.TryGetValue(receipt.NotificationId, out var pending))
            {
                if (receipt.Delivered)
                {
                    delivered = true;
                    settled = pending;
                    _pending.Remove(receipt.NotificationId);
                }
                else
                {
                    pending.Failed.Add(receipt.Sink);
                    if (pending.Notification.Targets.All(pending.Failed.Contains))
                    {
                        settled = pending;
                        _pending.Remove(receipt.NotificationId);
                    }
                }
            }
        }
        if (settled is null)
            return MessageResult.Ack;

        if (delivered)
            Audit(settled.Notification.NotificationId, settled.Request, settled.Notification.Urgency,
                settled.Notification.Targets, $"delivered by {receipt.Sink}", landed: false);
        else
            await FallBackAsync(settled, "every channel failed", ct);
        return MessageResult.Ack;
    }

    /// <summary>Lands every notification whose receipt didn't arrive in time.</summary>
    internal async Task SweepAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        List<Pending> due;
        lock (_gate)
        {
            due = _pending.Values.Where(p => p.Deadline <= now).ToList();
            foreach (var pending in due)
                _pending.Remove(pending.Notification.NotificationId);
        }
        foreach (var pending in due)
            await FallBackAsync(pending, "no receipt", ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var subscription = await subscriber.SubscribeAsync(
            ReceiptTopic, $"{agent.Name}.notify.receipts", HandleReceiptAsync, stoppingToken);

        var (start, end) = NotificationSettings.QuietHoursText(options.Value);
        if ((start is not null || end is not null) && NotificationSettings.QuietHours(options.Value) is null)
            logger.LogWarning("Notification quiet hours '{Start}'–'{End}' aren't two HH:mm times; ignoring them", start, end);

        using var timer = new PeriodicTimer(SweepInterval, _time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await SweepAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Notification receipt sweep failed");
            }
        }
    }

    private async Task FallBackAsync(Pending pending, string outcome, CancellationToken ct)
    {
        var n = pending.Notification;
        // An approval needs no copy: every frontend already lists the waiting action.
        if (n.Kind != UserNotificationKinds.Tool)
        {
            Audit(n.NotificationId, pending.Request, n.Urgency, n.Targets, outcome, landed: false);
            return;
        }
        var session = await LandAsync(pending.Request, _time.GetUtcNow(), ct);
        Audit(n.NotificationId, pending.Request, n.Urgency, n.Targets, outcome, landed: session is not null);
    }

    /// <summary>
    /// Saves the notification as a reply in the user's conversation when the run came from one,
    /// else in the scheduled session. Returns the session, or null when it couldn't be published.
    /// </summary>
    private async Task<string?> LandAsync(NotificationRequest request, DateTimeOffset now, CancellationToken ct)
    {
        var session = request.FromUserConversation && !string.IsNullOrWhiteSpace(request.SessionId)
            ? request.SessionId!
            : WellKnownSessions.Scheduled;
        var reply = new AgentReply
        {
            Content = LandedText(request),
            SessionId = session,
            AgentName = agent.Name,
            IsFinal = true,
            Source = WellKnownSessions.IsBroadcast(session) ? ReplySource.Scheduled : null,
            Origin = new ReplyOrigin(
                Channel: "notification",
                PromptSummary: request.Source ?? "notification",
                StartedAt: now,
                SessionId: session),
        };
        try
        {
            // #809: a broadcast session's reply is stored so a reloaded history still has it.
            reply = await conversationMemory.RecordBroadcastReplyAsync(reply, logger, ct);
            await publisher.PublishAsync($"{UserProxyTopics.UserResponse}.{agent.Name}",
                reply.ToEnvelope<AgentReply>(source: agent.Name), ct);
            return session;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not save a notification in session {SessionId}", session);
            return null;
        }
    }

    /// <summary>The reply a landed notification becomes.</summary>
    internal static string LandedText(NotificationRequest request)
    {
        var builder = new StringBuilder();
        builder.Append("🔔 **").Append(request.Title).Append("**\n\n").Append(request.Body);
        if (request.Link is { } link)
            builder.Append("\n\n").Append(link);
        if (request.Source is { } source)
            builder.Append("\n\n_From ").Append(source).Append("._");
        return builder.ToString();
    }

    private IReadOnlyList<string> Route(string kind)
    {
        var available = Settings.EffectiveRoute
            .Where(sink => sinks.IsAvailable(sink, kind))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return Settings.RoutesToAll ? available : available.Take(1).ToList();
    }

    /// <summary>A token bucket: <see cref="NotificationOptions.Burst"/> back to back, refilling at <see cref="NotificationOptions.MaxPerHour"/>.</summary>
    private bool TryTakeToken(DateTimeOffset now)
    {
        if (Settings.MaxPerHour <= 0)
            return true;
        var capacity = Math.Max(1, Settings.Burst);
        if (double.IsNaN(_tokens))
        {
            _tokens = capacity;
            _refilledAt = now;
        }
        var elapsedHours = Math.Max(0, (now - _refilledAt).TotalHours);
        _tokens = Math.Min(capacity, _tokens + elapsedHours * Settings.MaxPerHour);
        _refilledAt = now;
        if (_tokens < 1)
            return false;
        _tokens -= 1;
        return true;
    }

    private void PruneRecent(DateTimeOffset now, TimeSpan window)
    {
        if (_recent.Count == 0)
            return;
        foreach (var key in _recent.Where(kv => now - kv.Value >= window).Select(kv => kv.Key).ToList())
            _recent.Remove(key);
    }

    internal static string DedupeKey(string title, string body) =>
        Normalize(title) + "\n" + Normalize(body);

    private static string Normalize(string text) =>
        Whitespace().Replace(text.Trim(), " ").ToLowerInvariant();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    /// <summary>One values-free line per notification once it settles: never the title or text.</summary>
    private void Audit(string id, NotificationRequest request, string urgency, IReadOnlyList<string> sinks, string outcome, bool landed) =>
        logger.LogInformation(
            "Notification {NotificationId}: kind={Kind} origin={Origin} urgency={Urgency} sinks={Sinks} outcome={Outcome} landed={Landed}",
            id, request.Kind, request.RunOrigin, urgency, sinks.Count == 0 ? "none" : string.Join(",", sinks), outcome, landed);
}
