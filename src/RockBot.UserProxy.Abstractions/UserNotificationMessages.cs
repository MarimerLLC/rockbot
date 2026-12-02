namespace RockBot.UserProxy;

// User notifications (#896). The agent decides that something is worth interrupting the user for
// (the notify_user tool, or an action waiting for approval) and publishes one UserNotification on
// user.notification.{agent}. Channels are subscribing sinks: the agent's own ntfy sink today, and
// chat clients (Discord, WhatsApp) later. Routing picks the sinks and stamps them on the message as
// Targets; a sink delivers only what targets it and answers with a UserNotificationReceipt on
// user.notification.receipt.{agent}. A notification no sink delivers lands in a session instead.

/// <summary>The kinds of <see cref="UserNotification"/>.</summary>
public static class UserNotificationKinds
{
    /// <summary>Sent by the model with the <c>notify_user</c> tool.</summary>
    public const string Tool = "tool";

    /// <summary>Actions waiting for the user's approval (#881).</summary>
    public const string Approval = "approval";
}

/// <summary>How urgent a <see cref="UserNotification"/> is.</summary>
public static class UserNotificationUrgency
{
    public const string Low = "low";
    public const string Normal = "normal";
    public const string High = "high";

    /// <summary>The canonical value for <paramref name="value"/>, or null when it isn't one.</summary>
    public static string? Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Low => Low,
        Normal => Normal,
        High => High,
        _ => null,
    };
}

/// <summary>
/// One notification for the user, published on <see cref="UserProxyTopics.Notification"/> (suffixed
/// with the agent name). Carries no tool arguments and no credentials: only what the user is shown.
/// </summary>
public sealed record UserNotification
{
    /// <summary>Unique id; receipts name it.</summary>
    public required string NotificationId { get; init; }

    /// <summary>A short title.</summary>
    public required string Title { get; init; }

    /// <summary>The message text.</summary>
    public required string Body { get; init; }

    /// <summary>One of <see cref="UserNotificationUrgency"/>.</summary>
    public string Urgency { get; init; } = UserNotificationUrgency.Normal;

    /// <summary>An http(s) link the notification opens, if any.</summary>
    public string? Link { get; init; }

    /// <summary>The label of <see cref="Link"/>'s button, e.g. "Open approvals".</summary>
    public string? LinkLabel { get; init; }

    /// <summary>Short tags a channel may show as icons (ntfy emoji short codes).</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>One of <see cref="UserNotificationKinds"/>.</summary>
    public string Kind { get; init; } = UserNotificationKinds.Tool;

    /// <summary>What started the run that sent it: <c>user-turn</c>, <c>scheduled</c>, <c>a2a</c>…</summary>
    public string? RunOrigin { get; init; }

    /// <summary>Where it came from, in words: "scheduled task inbox", "watch calendar/…", "a conversation".</summary>
    public string? Source { get; init; }

    /// <summary>The session the run served, when there is one.</summary>
    public string? SessionId { get; init; }

    /// <summary>Correlates the notification with the run that sent it, when known.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>When it was published.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>
    /// The sinks routing picked, by name (<c>ntfy</c>, later <c>discord</c>…). A sink delivers the
    /// notification only when it is named here, and every one named answers with a receipt.
    /// </summary>
    public IReadOnlyList<string> Targets { get; init; } = [];

    /// <summary>True when <paramref name="sink"/> is one of <see cref="Targets"/>.</summary>
    public bool IsTargeted(string sink) => Targets.Contains(sink, StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// A sink's answer to a <see cref="UserNotification"/> that targeted it, published on
/// <see cref="UserProxyTopics.NotificationReceipt"/> (suffixed with the agent name).
/// </summary>
public sealed record UserNotificationReceipt
{
    /// <summary>The <see cref="UserNotification.NotificationId"/> this answers.</summary>
    public required string NotificationId { get; init; }

    /// <summary>The sink's name.</summary>
    public required string Sink { get; init; }

    /// <summary>True when the channel accepted the notification.</summary>
    public bool Delivered { get; init; }

    /// <summary>Why it wasn't delivered: a short, value-free reason.</summary>
    public string? Error { get; init; }
}
