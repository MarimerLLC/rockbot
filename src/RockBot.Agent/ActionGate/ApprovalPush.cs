using System.Globalization;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RockBot.Agent.Notifications;
using RockBot.Host;
using RockBot.UserProxy;

namespace RockBot.Agent.ActionGate;

// Push notifications for calls waiting for approval (#881). A pending action from a run no user
// started (scheduled, patrol, A2A) reaches no one unless a frontend is open, and expires unseen.
// ApprovalPushService collects new pending actions, waits a short window so a burst becomes one
// message, and sends it as an approval notification through the user notification path (#896),
// which routes it to a channel (ntfy). The message carries the deterministic summary, where the
// call came from, when it expires and a link to the approvals list: never the arguments, never a
// credential. Approving still happens in a frontend that authenticates the user.

/// <summary>
/// Sends push notifications for pending actions (#881): one message per burst of new actions from
/// the configured origins, held through quiet hours, and optionally one reminder before an
/// undecided action expires. State is in memory; a restart inside the batch window loses that
/// batch's notification (the action itself is still listed in every frontend).
/// </summary>
internal sealed class ApprovalPushService(
    PendingActionStore store,
    IUserNotificationPublisher notifications,
    AgentClock clock,
    IOptions<AgentHostOptions> options,
    ILogger<ApprovalPushService> logger) : BackgroundService
{
    internal static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan ReminderScanInterval = TimeSpan.FromMinutes(1);
    internal const int MaxListedActions = 5;
    private const int MaxLineChars = 200;

    private readonly Lock _gate = new();
    private readonly List<string> _batch = [];
    private DateTimeOffset _batchStartedAt;
    private readonly HashSet<string> _reminded = new(StringComparer.Ordinal);
    private DateTimeOffset _lastReminderScan = DateTimeOffset.MinValue;

    private ApprovalPushOptions Push => options.Value.ConsequentialActionGate.Push;

    /// <summary>
    /// True when pushing is on and has somewhere to go: an approval topic, <c>Push:Topic</c> or
    /// <c>Notifications:Ntfy:ApprovalTopic</c>.
    /// </summary>
    public bool IsActive => Push.Enabled && NotificationSettings.NtfyTopic(options.Value, UserNotificationKinds.Approval) is not null;

    /// <summary>
    /// Called for each newly queued action. Joins the open batch when its origin pushes; the
    /// batch is sent once <see cref="ApprovalPushOptions.BatchWindowSeconds"/> have passed since
    /// its first action.
    /// </summary>
    public void Offer(PendingAction action)
    {
        if (!IsActive || !Pushes(action))
            return;
        lock (_gate)
        {
            if (_batch.Count == 0)
                _batchStartedAt = store.Time.GetUtcNow();
            if (!_batch.Contains(action.Id))
                _batch.Add(action.Id);
        }
    }

    /// <summary>Sends a batch that is due and, once a minute, reminders for actions about to expire.</summary>
    internal async Task TickAsync(CancellationToken ct)
    {
        var now = store.Time.GetUtcNow();
        var quiet = InQuietHours(now);

        List<string>? due = null;
        lock (_gate)
        {
            if (_batch.Count > 0 && !quiet && now >= _batchStartedAt + BatchWindow())
            {
                due = [.. _batch];
                _batch.Clear();
            }
        }

        if (due is not null)
            await NotifyNewAsync(due, now, ct);

        if (Push.ReminderBeforeExpiryMinutes > 0 && !quiet && now - _lastReminderScan >= ReminderScanInterval)
        {
            _lastReminderScan = now;
            await RemindAsync(now, ct);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Push.Enabled)
            return;
        if (!IsActive)
        {
            logger.LogWarning("Approval push notifications are enabled but no topic is set (AgentHost:ConsequentialActionGate:Push:Topic); not sending any");
            return;
        }
        logger.LogInformation("Approval push notifications on (origins: {Origins})",
            string.Join(", ", Push.EffectiveOrigins));

        using var timer = new PeriodicTimer(TickInterval, store.Time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Approval push tick failed");
            }
        }
    }

    private async Task NotifyNewAsync(List<string> ids, DateTimeOffset now, CancellationToken ct)
    {
        var actions = new List<PendingAction>();
        foreach (var id in ids)
        {
            // Decided (in a frontend that was open after all) or expired while the batch waited.
            if (await store.GetAsync(id, ct) is { State: PendingActionState.Pending } action && action.ExpiresAt > now)
                actions.Add(action);
        }
        if (actions.Count == 0)
            return;

        var title = actions.Count == 1
            ? "RockBot needs your approval"
            : $"RockBot: {actions.Count} actions need your approval";
        if (await SendAsync(title, actions, now, "hourglass_flowing_sand", reminder: false, ct))
        {
            // An action already inside the reminder window needs no reminder on top of this.
            var reminder = ReminderLead();
            if (reminder > TimeSpan.Zero)
                lock (_gate)
                    foreach (var action in actions.Where(a => a.ExpiresAt - now <= reminder))
                        _reminded.Add(action.Id);
        }
    }

    private async Task RemindAsync(DateTimeOffset now, CancellationToken ct)
    {
        var lead = ReminderLead();
        var pending = (await store.ListAsync(ct)).Where(a => a.State == PendingActionState.Pending).ToList();
        List<PendingAction> due;
        lock (_gate)
        {
            // Forget actions that are no longer pending, so the set stays small.
            _reminded.IntersectWith(pending.Select(a => a.Id));
            due = pending
                .Where(a => Pushes(a) && a.ExpiresAt > now && a.ExpiresAt - now <= lead
                            && !_reminded.Contains(a.Id) && !_batch.Contains(a.Id))
                .OrderBy(a => a.ExpiresAt)
                .ToList();
            foreach (var action in due)
                _reminded.Add(action.Id);
        }
        if (due.Count == 0)
            return;

        var title = due.Count == 1
            ? "Reminder: a RockBot approval expires soon"
            : $"Reminder: {due.Count} RockBot approvals expire soon";
        await SendAsync(title, due, now, "alarm_clock", reminder: true, ct);
    }

    private async Task<bool> SendAsync(string title, List<PendingAction> actions, DateTimeOffset now, string tag, bool reminder, CancellationToken ct)
    {
        var body = BuildBody(actions, now, reminder);
        logger.LogInformation("Sending an approval push for {Count} action(s): {Ids}", actions.Count, string.Join(", ", actions.Select(a => a.Id)));
        var link = LinkUrl();
        var result = await notifications.PublishAsync(new NotificationRequest
        {
            Title = title,
            Body = body,
            Kind = UserNotificationKinds.Approval,
            Urgency = UserNotificationUrgency.Normal,
            Link = link,
            LinkLabel = link is null ? null : "Open approvals",
            Tags = [tag],
            RunOrigin = actions.Select(a => a.Origin).Distinct(StringComparer.Ordinal).Count() == 1 ? actions[0].Origin : "mixed",
            Source = actions.Count == 1 ? Source(actions[0]) : "approvals",
        }, ct);
        return result.Outcome == NotificationOutcome.Sent;
    }

    internal string BuildBody(IReadOnlyList<PendingAction> actions, DateTimeOffset now, bool reminder)
    {
        var builder = new StringBuilder();
        var earliest = actions.Min(a => a.ExpiresAt);
        if (actions.Count == 1)
        {
            var action = actions[0];
            builder.AppendLine(Line(action));
            builder.Append("From ").Append(Source(action)).Append(". ");
        }
        else
        {
            foreach (var action in actions.Take(MaxListedActions))
                builder.Append("• ").Append(Line(action)).Append(" (").Append(Source(action)).AppendLine(")");
            if (actions.Count > MaxListedActions)
                builder.Append("…and ").Append(actions.Count - MaxListedActions).AppendLine(" more.");
            builder.Append("The first ");
        }

        builder.Append(actions.Count == 1 ? "Expires " : "expires ").Append(When(earliest, now));
        builder.Append(reminder ? "; it won't run unless you approve it." : " if nobody decides.");
        return builder.ToString();
    }

    private string Line(PendingAction action)
    {
        var line = string.Equals(Push.Detail, "shape", StringComparison.OrdinalIgnoreCase)
            ? PendingActionSummary.BuildShape(action.EffectiveToolName, action.Target, action.ArgumentsJson)
            : action.Summary;
        return PendingActionSummary.Truncate(line, MaxLineChars);
    }

    /// <summary>Where the call came from, in words.</summary>
    internal static string Source(PendingAction action) =>
        RunSourceLabel.Describe(action.Origin, action.Origin == "scheduled" ? action.RunSessionId : null);

    /// <summary>"14:30" today, "Tue 09:00" otherwise, in the user's time zone.</summary>
    private string When(DateTimeOffset at, DateTimeOffset now)
    {
        var zone = clock.Zone;
        var local = TimeZoneInfo.ConvertTime(at, zone);
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        var time = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        return local.Date == today ? $"today at {time}" : $"{local.ToString("ddd", CultureInfo.InvariantCulture)} at {time}";
    }

    private bool Pushes(PendingAction action) =>
        Push.EffectiveOrigins.Contains(action.Origin, StringComparer.OrdinalIgnoreCase);

    private TimeSpan BatchWindow() => TimeSpan.FromSeconds(Math.Max(0, Push.BatchWindowSeconds));

    private TimeSpan ReminderLead() => TimeSpan.FromMinutes(Math.Max(0, Push.ReminderBeforeExpiryMinutes));

    private string? LinkUrl() =>
        string.IsNullOrWhiteSpace(Push.LinkUrl) ? null : Push.LinkUrl.TrimEnd('/') + "/?approvals=1";

    /// <summary>
    /// True when <paramref name="now"/> falls in quiet hours in the user's time zone: the global
    /// notification quiet hours, else the legacy approval-push ones (#896). A message due inside
    /// them waits until they end rather than landing in a session.
    /// </summary>
    internal bool InQuietHours(DateTimeOffset now) => NotificationSettings.InQuietHours(options.Value, clock.Zone, now);
}
