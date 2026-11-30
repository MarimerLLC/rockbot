using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RockBot.Host;
using RockBot.UserProxy;

namespace RockBot.Agent.ActionGate;

// Push notifications for calls waiting for approval (#881). A pending action from a run no user
// started (scheduled, patrol, A2A) reaches no one unless a frontend is open, and expires unseen.
// ApprovalPushService collects new pending actions, waits a short window so a burst becomes one
// message, and sends it through IApprovalPushSender (ntfy). The message carries the deterministic
// summary, where the call came from, when it expires and a link to the approvals list: never the
// arguments, never a credential. Approving still happens in a frontend that authenticates the user.

/// <summary>One push notification.</summary>
internal sealed record ApprovalPushMessage(string Title, string Body, string? ClickUrl, IReadOnlyList<string> Tags);

/// <summary>Sends an <see cref="ApprovalPushMessage"/> to the user's phone.</summary>
internal interface IApprovalPushSender
{
    /// <summary>True when the message was accepted. Never throws for a delivery failure.</summary>
    Task<bool> SendAsync(ApprovalPushMessage message, CancellationToken ct);
}

/// <summary>
/// Publishes to an ntfy topic with ntfy's JSON publishing (<c>POST {server}/</c> with a
/// <c>topic</c> field), so titles and summaries need no header encoding.
/// </summary>
internal sealed class NtfyApprovalPushSender(
    IHttpClientFactory httpClientFactory,
    IOptions<AgentHostOptions> options,
    ILogger<NtfyApprovalPushSender> logger) : IApprovalPushSender
{
    public const string HttpClientName = "RockBot.ApprovalPush";

    public async Task<bool> SendAsync(ApprovalPushMessage message, CancellationToken ct)
    {
        var push = options.Value.ConsequentialActionGate.Push;
        var payload = new Dictionary<string, object?>
        {
            ["topic"] = push.Topic,
            ["title"] = message.Title,
            ["message"] = message.Body,
            ["tags"] = message.Tags,
        };
        if (push.Priority is >= 1 and <= 5)
            payload["priority"] = push.Priority;
        if (message.ClickUrl is { } url)
        {
            payload["click"] = url;
            payload["actions"] = new[]
            {
                new Dictionary<string, object?> { ["action"] = "view", ["label"] = "Open approvals", ["url"] = url, ["clear"] = true },
            };
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, push.Server.TrimEnd('/') + "/")
        {
            Content = JsonContent.Create(payload),
        };
        if (!string.IsNullOrWhiteSpace(push.Token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", push.Token);

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
                return true;
            logger.LogWarning("The approval push to {Server} was refused: HTTP {Status}", push.Server, (int)response.StatusCode);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("The approval push to {Server} failed: {Error}", push.Server, ex.Message);
            return false;
        }
    }
}

/// <summary>
/// Sends push notifications for pending actions (#881): one message per burst of new actions from
/// the configured origins, held through quiet hours, and optionally one reminder before an
/// undecided action expires. State is in memory; a restart inside the batch window loses that
/// batch's notification (the action itself is still listed in every frontend).
/// </summary>
internal sealed class ApprovalPushService(
    PendingActionStore store,
    IApprovalPushSender sender,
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

    /// <summary>True when pushing is on and has somewhere to go.</summary>
    public bool IsActive => Push.Enabled && !string.IsNullOrWhiteSpace(Push.Topic);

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
        if (Push.QuietHoursStart is not null || Push.QuietHoursEnd is not null)
        {
            if (QuietHours() is null)
                logger.LogWarning("Approval push quiet hours '{Start}'–'{End}' aren't two HH:mm times; ignoring them",
                    Push.QuietHoursStart, Push.QuietHoursEnd);
        }
        logger.LogInformation("Approval push notifications on: {Server} (origins: {Origins})",
            Push.Server, string.Join(", ", Push.EffectiveOrigins));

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

    private Task<bool> SendAsync(string title, List<PendingAction> actions, DateTimeOffset now, string tag, bool reminder, CancellationToken ct)
    {
        var body = BuildBody(actions, now, reminder);
        logger.LogInformation("Sending an approval push for {Count} action(s): {Ids}", actions.Count, string.Join(", ", actions.Select(a => a.Id)));
        return sender.SendAsync(new ApprovalPushMessage(title, body, LinkUrl(), [tag]), ct);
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
    internal static string Source(PendingAction action) => action.Origin switch
    {
        "scheduled" when action.RunSessionId is { } run
                         && run.StartsWith(WellKnownSessions.ScheduledTaskPrefix, StringComparison.Ordinal)
                         && run.Length > WellKnownSessions.ScheduledTaskPrefix.Length
            => $"scheduled task {run[WellKnownSessions.ScheduledTaskPrefix.Length..]}",
        "scheduled" => "a scheduled task",
        "a2a" => "another agent's request",
        "user-turn" or "subagent-of-user-turn" => "a conversation",
        _ => "a background run",
    };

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

    private (TimeOnly Start, TimeOnly End)? QuietHours()
    {
        if (TimeOnly.TryParseExact(Push.QuietHoursStart?.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
            && TimeOnly.TryParseExact(Push.QuietHoursEnd?.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)
            && start != end)
            return (start, end);
        return null;
    }

    /// <summary>True when <paramref name="now"/> falls in quiet hours in the user's time zone.</summary>
    internal bool InQuietHours(DateTimeOffset now)
    {
        if (QuietHours() is not { } quiet)
            return false;
        var local = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, clock.Zone).DateTime);
        return quiet.Start < quiet.End
            ? local >= quiet.Start && local < quiet.End
            : local >= quiet.Start || local < quiet.End;
    }
}
