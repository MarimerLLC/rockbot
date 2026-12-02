using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RockBot.Host;
using RockBot.Tools;
using RockBot.UserProxy;

namespace RockBot.Agent.Notifications;

/// <summary>Where a run came from, in words, for a notification's source (#881, #896).</summary>
internal static class RunSourceLabel
{
    /// <summary>
    /// <paramref name="runLabel"/> when the run has one (a watch), else "scheduled task {name}" for a
    /// <c>patrol/{name}</c> session, else the origin's wording.
    /// </summary>
    public static string Describe(string? origin, string? runSessionId, string? runLabel = null)
    {
        if (!string.IsNullOrWhiteSpace(runLabel))
            return runLabel;
        if (runSessionId is { } run
            && run.StartsWith(WellKnownSessions.ScheduledTaskPrefix, StringComparison.Ordinal)
            && run.Length > WellKnownSessions.ScheduledTaskPrefix.Length)
            return $"scheduled task {run[WellKnownSessions.ScheduledTaskPrefix.Length..]}";
        return origin switch
        {
            "scheduled" => "a scheduled task",
            "a2a" => "another agent's request",
            "user-turn" or "subagent-of-user-turn" => "a conversation",
            _ => "a background run",
        };
    }
}

/// <summary>
/// The <c>notify_user</c> tool (#896): sends the user a notification through whatever channel the
/// configuration routes it to. Takes no channel: routing, quiet hours, the rate limit and dedupe
/// are decided by <see cref="UserNotificationService"/>. The run's origin, session and label come
/// from <see cref="ActionGateContext"/>, never from the model.
/// </summary>
internal sealed class NotifyUserExecutor(
    IUserNotificationPublisher notifications,
    AgentClock clock,
    IOptions<AgentHostOptions> options) : IToolExecutor
{
    internal const int MaxTitleChars = 120;
    internal const int MaxMessageChars = 1000;

    public async Task<ToolInvokeResponse> ExecuteAsync(ToolInvokeRequest request, CancellationToken ct)
    {
        Dictionary<string, JsonElement> args;
        try
        {
            args = string.IsNullOrWhiteSpace(request.Arguments)
                ? []
                : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(request.Arguments) ?? [];
        }
        catch (JsonException ex)
        {
            return Error(request, $"Invalid arguments: {ex.Message}");
        }

        var title = Read(args, "title")?.Trim();
        var message = Read(args, "message")?.Trim();
        if (string.IsNullOrEmpty(title))
            return Error(request, "Missing required argument: title");
        if (string.IsNullOrEmpty(message))
            return Error(request, "Missing required argument: message");
        if (title.Length > MaxTitleChars)
            return Error(request, $"The title is {title.Length} characters; keep it to {MaxTitleChars}.");
        if (message.Length > MaxMessageChars)
            return Error(request, $"The message is {message.Length} characters; keep it to {MaxMessageChars}. Put the detail in your reply or the session.");

        var urgencyText = Read(args, "urgency");
        var urgency = string.IsNullOrWhiteSpace(urgencyText)
            ? UserNotificationUrgency.Normal
            : UserNotificationUrgency.Parse(urgencyText);
        if (urgency is null)
            return Error(request, "urgency must be low, normal or high.");

        var link = Read(args, "link")?.Trim();
        if (string.IsNullOrEmpty(link))
            link = null;
        else if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return Error(request, "link must be an http or https URL.");

        var scope = ActionGateContext.Scope;
        var origin = ActionGateScope.LogName(scope?.Origin ?? RunOrigin.Unknown);
        var session = scope?.SessionId ?? request.SessionId;
        var fromConversation = scope?.Origin is RunOrigin.UserTurn or RunOrigin.SubagentOfUserTurn
                               && !string.IsNullOrWhiteSpace(session)
                               && !session.StartsWith(WellKnownSessions.ScheduledTaskPrefix, StringComparison.Ordinal)
                               && !WellKnownSessions.IsBroadcast(session);

        var result = await notifications.PublishAsync(new NotificationRequest
        {
            Title = title,
            Body = message,
            Kind = UserNotificationKinds.Tool,
            Urgency = urgency,
            Link = link,
            LinkLabel = link is null ? null : "Open",
            Tags = ["bell"],
            RunOrigin = origin,
            Source = RunSourceLabel.Describe(origin, session, scope?.RunLabel),
            SessionId = session,
            FromUserConversation = fromConversation,
        }, ct);

        return new ToolInvokeResponse
        {
            ToolCallId = request.ToolCallId,
            ToolName = request.ToolName,
            Content = Describe(result),
            IsError = false,
        };
    }

    /// <summary>What the model is told happened.</summary>
    internal string Describe(NotificationResult result) => result.Outcome switch
    {
        NotificationOutcome.Sent =>
            $"Sent to the user ({string.Join(", ", result.Targets)}).",
        NotificationOutcome.RateLimited =>
            $"Not sent: rate limit ({options.Value.Notifications.MaxPerHour.ToString("0.#", CultureInfo.InvariantCulture)} per hour); " +
            "the user was not notified. Put it in your reply or the session instead.",
        NotificationOutcome.Duplicate =>
            $"Not sent: an identical notification went out at {LocalTime(result.FirstSentAt)}.",
        NotificationOutcome.LandedInSession when result.Reason == LandingReason.QuietHours =>
            "Quiet hours: saved to the user's session instead.",
        NotificationOutcome.LandedInSession when result.LandedSession is not null =>
            "No notification channel is available: saved to the user's session instead.",
        _ => "Not sent: no notification channel is available, and it couldn't be saved to a session.",
    };

    private string LocalTime(DateTimeOffset? at) => at is { } value
        ? TimeZoneInfo.ConvertTime(value, clock.Zone).ToString("HH:mm", CultureInfo.InvariantCulture)
        : "an earlier time";

    private static string? Read(Dictionary<string, JsonElement> args, string name) =>
        args.TryGetValue(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static ToolInvokeResponse Error(ToolInvokeRequest request, string message) =>
        new() { ToolCallId = request.ToolCallId, ToolName = request.ToolName, Content = message, IsError = true };
}

/// <summary>Registers <c>notify_user</c> at startup when <c>AgentHost:Notifications:Enabled</c> is true (#896).</summary>
internal sealed class NotificationToolRegistrar(
    IToolRegistry registry,
    IUserNotificationPublisher notifications,
    AgentClock clock,
    IOptions<AgentHostOptions> options,
    ILogger<NotificationToolRegistrar> logger) : IHostedService
{
    internal const string ToolName = "notify_user";
    internal const string Source = "notifications";

    internal const string Schema = """
        {
          "type": "object",
          "properties": {
            "title": {
              "type": "string",
              "description": "A short title, at most 120 characters: what happened, e.g. 'Nightly build failed'."
            },
            "message": {
              "type": "string",
              "description": "The notification text, at most 1000 characters: the finding and what the user may want to do. Keep detail for your reply or the session."
            },
            "urgency": {
              "type": "string",
              "enum": ["low", "normal", "high"],
              "description": "'normal' (default). 'high' only when it can't wait: it is the only urgency sent during the user's quiet hours."
            },
            "link": {
              "type": "string",
              "description": "Optional http(s) URL the notification opens, e.g. the failed build or the email."
            }
          },
          "required": ["title", "message"]
        }
        """;

    internal const string Description = """
        Notify the user right away, on their phone or chat app (configuration picks the channel). Use
        it only when the user would want to be interrupted: a failure, an important finding, a watch
        condition your instructions said to alert on, or when the user asked to be alerted ("alert
        me", "ping me", "let me know right away"). Ordinary results belong in your reply or the
        session, not a notification. A scheduled task or a watch notifies only when its own
        instructions say to. One notification per finding; don't repeat one. During the user's quiet
        hours only high urgency is sent; anything else is saved to their session instead. The result
        says whether it was sent, saved, or held back by the rate limit.
        """;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.Notifications.Enabled)
        {
            logger.LogDebug("notify_user is off (AgentHost:Notifications:Enabled is false)");
            return Task.CompletedTask;
        }

        registry.Register(new ToolRegistration
        {
            Name = ToolName,
            Description = Description,
            ParametersSchema = Schema,
            Source = Source,
        }, new NotifyUserExecutor(notifications, clock, options));
        logger.LogInformation("Registered tool: {Tool}", ToolName);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
