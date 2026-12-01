using System.Globalization;

namespace RockBot.Host;

/// <summary>
/// User notifications (#896), under <c>AgentHost:Notifications</c>: the <c>notify_user</c> tool,
/// the channels (sinks) a notification is routed to, and the guardrails every notification passes
/// (dedupe, rate limit, quiet hours). Approval push notifications (#881) travel the same path.
/// </summary>
public sealed class NotificationOptions
{
    /// <summary>The route used when none is configured.</summary>
    public static readonly IReadOnlyList<string> DefaultRoute = ["ntfy"];

    /// <summary>
    /// Registers the <c>notify_user</c> tool (env: <c>AgentHost__Notifications__Enabled</c>).
    /// Off by default. Approval push notifications don't need it.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The sinks to try, by name, in order (default <c>["ntfy"]</c>). A sink that isn't available
    /// (not configured, or a chat client that isn't connected) is skipped.
    /// </summary>
    /// <remarks>Null rather than a filled list: the binder appends configured items to a list's initial ones.</remarks>
    public List<string>? Route { get; set; }

    /// <summary>
    /// <c>first</c> (default): the first available sink in <see cref="Route"/>, so "Discord when
    /// connected, else ntfy" is <c>["discord", "ntfy"]</c>. <c>all</c>: every available sink.
    /// </summary>
    public string RouteMode { get; set; } = "first";

    /// <summary>
    /// Start of quiet hours, <c>HH:mm</c> in the user's time zone, for every channel. During them a
    /// low or normal notification goes to no channel and is saved in a session instead; a high one
    /// is still sent; approval notifications wait until they end. When neither this nor
    /// <see cref="QuietHoursEnd"/> is set, <c>ConsequentialActionGate:Push:QuietHours*</c> apply.
    /// </summary>
    public string? QuietHoursStart { get; set; }

    /// <summary>End of quiet hours, <c>HH:mm</c> in the user's time zone.</summary>
    public string? QuietHoursEnd { get; set; }

    /// <summary>
    /// How many <c>notify_user</c> notifications may go out per hour, on average (default 10).
    /// 0 or less: no limit. Approval notifications are never limited.
    /// </summary>
    public double MaxPerHour { get; set; } = 10;

    /// <summary>How many may go out back to back before the hourly rate applies (default 3).</summary>
    public int Burst { get; set; } = 3;

    /// <summary>
    /// A notification with the same title and text as one sent within this many minutes is not
    /// sent again (default 60). 0: no dedupe.
    /// </summary>
    public double DedupeWindowMinutes { get; set; } = 60;

    /// <summary>
    /// How long to wait for a sink to say it delivered a notification before saving it in a
    /// session instead, in seconds (default 60).
    /// </summary>
    public double ReceiptTimeoutSeconds { get; set; } = 60;

    /// <summary>The ntfy sink, under <c>AgentHost:Notifications:Ntfy</c>.</summary>
    public NtfySinkOptions Ntfy { get; } = new();

    /// <summary><see cref="Route"/>, or <see cref="DefaultRoute"/> when none is set.</summary>
    public IReadOnlyList<string> EffectiveRoute =>
        Route?.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()).ToList() is { Count: > 0 } route
            ? route
            : DefaultRoute;

    /// <summary>True when <see cref="RouteMode"/> is <c>all</c>.</summary>
    public bool RoutesToAll => string.Equals(RouteMode?.Trim(), "all", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The ntfy notification sink (#896), under <c>AgentHost:Notifications:Ntfy</c>. Unset values fall
/// back to the approval push settings (<c>AgentHost:ConsequentialActionGate:Push</c>), so an existing
/// approval-push setup keeps working unchanged.
/// </summary>
public sealed class NtfySinkOptions
{
    /// <summary>Turns the sink on for <c>notify_user</c>. Approval push being on turns it on too.</summary>
    public bool Enabled { get; set; }

    /// <summary>The ntfy server's base URL. Falls back to <c>Push:Server</c> (default <c>https://ntfy.sh</c>).</summary>
    public string? Server { get; set; }

    /// <summary>The topic <c>notify_user</c> notifications go to. Required for them.</summary>
    public string? Topic { get; set; }

    /// <summary>The topic approval notifications go to. Falls back to <c>Push:Topic</c>.</summary>
    public string? ApprovalTopic { get; set; }

    /// <summary>
    /// The ntfy access token, sent as a bearer token; set it only from a secret
    /// (<c>AgentHost__Notifications__Ntfy__Token</c>). Falls back to <c>Push:Token</c>.
    /// </summary>
    public string? Token { get; set; }
}

/// <summary>
/// The effective notification settings (#896): <see cref="NotificationOptions"/>, falling back to
/// the approval push settings (#881) where unset. The one place both sections are read.
/// </summary>
public static class NotificationSettings
{
    /// <summary>The ntfy server, without a trailing slash.</summary>
    public static string NtfyServer(AgentHostOptions o) =>
        (string.IsNullOrWhiteSpace(o.Notifications.Ntfy.Server)
            ? o.ConsequentialActionGate.Push.Server
            : o.Notifications.Ntfy.Server).Trim().TrimEnd('/');

    /// <summary>The ntfy bearer token, or null to publish anonymously.</summary>
    public static string? NtfyToken(AgentHostOptions o) =>
        NullIfBlank(o.Notifications.Ntfy.Token) ?? NullIfBlank(o.ConsequentialActionGate.Push.Token);

    /// <summary>The topic for <paramref name="kind"/> (a <c>UserNotificationKinds</c> value), or null when none is set.</summary>
    public static string? NtfyTopic(AgentHostOptions o, string kind) =>
        string.Equals(kind, "approval", StringComparison.OrdinalIgnoreCase)
            ? NullIfBlank(o.Notifications.Ntfy.ApprovalTopic) ?? NullIfBlank(o.ConsequentialActionGate.Push.Topic)
            : NullIfBlank(o.Notifications.Ntfy.Topic);

    /// <summary>True when the ntfy sink runs: turned on itself, or by approval push.</summary>
    public static bool NtfyEnabled(AgentHostOptions o) =>
        o.Notifications.Ntfy.Enabled || o.ConsequentialActionGate.Push.Enabled;

    /// <summary>The configured quiet hours as written (the global ones, else the legacy approval-push ones).</summary>
    public static (string? Start, string? End) QuietHoursText(AgentHostOptions o) =>
        o.Notifications.QuietHoursStart is not null || o.Notifications.QuietHoursEnd is not null
            ? (o.Notifications.QuietHoursStart, o.Notifications.QuietHoursEnd)
            : (o.ConsequentialActionGate.Push.QuietHoursStart, o.ConsequentialActionGate.Push.QuietHoursEnd);

    /// <summary>The quiet hours, or null when none are set or they aren't two different <c>HH:mm</c> times.</summary>
    public static (TimeOnly Start, TimeOnly End)? QuietHours(AgentHostOptions o)
    {
        var (startText, endText) = QuietHoursText(o);
        if (TimeOnly.TryParseExact(startText?.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
            && TimeOnly.TryParseExact(endText?.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)
            && start != end)
            return (start, end);
        return null;
    }

    /// <summary>True when <paramref name="now"/> falls in quiet hours in <paramref name="zone"/>.</summary>
    public static bool InQuietHours(AgentHostOptions o, TimeZoneInfo zone, DateTimeOffset now)
    {
        if (QuietHours(o) is not { } quiet)
            return false;
        var local = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        return quiet.Start < quiet.End
            ? local >= quiet.Start && local < quiet.End
            : local >= quiet.Start || local < quiet.End;
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
