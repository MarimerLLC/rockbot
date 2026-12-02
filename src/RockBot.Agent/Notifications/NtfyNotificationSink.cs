using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RockBot.Host;
using RockBot.Messaging;
using RockBot.UserProxy;

namespace RockBot.Agent.Notifications;

/// <summary>
/// The ntfy notification sink (#896): subscribes to the agent's notifications, delivers the ones
/// that target <c>ntfy</c> with ntfy's JSON publishing (<c>POST {server}/</c> with a <c>topic</c>
/// field, so titles need no header encoding) and answers each with a receipt. Approval
/// notifications go to the approval topic with the approval push priority; <c>notify_user</c>
/// ones go to the alerts topic with a priority from their urgency.
/// </summary>
internal sealed class NtfyNotificationSink(
    IHttpClientFactory httpClientFactory,
    IMessagePublisher publisher,
    IMessageSubscriber subscriber,
    AgentIdentity agent,
    IOptions<AgentHostOptions> options,
    ILogger<NtfyNotificationSink> logger) : BackgroundService, INotificationSink
{
    public const string SinkName = "ntfy";
    public const string HttpClientName = "RockBot.Notifications.Ntfy";

    public string Name => SinkName;

    private AgentHostOptions Options => options.Value;

    public bool CanDeliver(string kind) =>
        NotificationSettings.NtfyEnabled(Options) && NotificationSettings.NtfyTopic(Options, kind) is not null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!NotificationSettings.NtfyEnabled(Options))
            return;
        if (NotificationSettings.NtfyTopic(Options, UserNotificationKinds.Tool) is null
            && NotificationSettings.NtfyTopic(Options, UserNotificationKinds.Approval) is null)
        {
            logger.LogWarning("The ntfy notification sink is on but no topic is set (AgentHost:Notifications:Ntfy:Topic); not sending any");
            return;
        }

        await using var subscription = await subscriber.SubscribeAsync(
            $"{UserProxyTopics.Notification}.{agent.Name}", $"{agent.Name}.notify.{SinkName}", HandleAsync, stoppingToken);
        logger.LogInformation("ntfy notifications on: {Server} (alerts: {Alerts}, approvals: {Approvals})",
            NotificationSettings.NtfyServer(Options),
            NotificationSettings.NtfyTopic(Options, UserNotificationKinds.Tool) is null ? "off" : "on",
            NotificationSettings.NtfyTopic(Options, UserNotificationKinds.Approval) is null ? "off" : "on");

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    /// <summary>Delivers a notification that targets ntfy and publishes the receipt.</summary>
    internal async Task<MessageResult> HandleAsync(MessageEnvelope envelope, CancellationToken ct)
    {
        UserNotification? notification;
        try
        {
            notification = envelope.GetPayload<UserNotification>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read a notification");
            return MessageResult.Ack;
        }
        if (notification is null || !notification.IsTargeted(SinkName))
            return MessageResult.Ack;

        var error = await SendAsync(notification, ct);
        var receipt = new UserNotificationReceipt
        {
            NotificationId = notification.NotificationId,
            Sink = SinkName,
            Delivered = error is null,
            Error = error,
        };
        try
        {
            await publisher.PublishAsync($"{UserProxyTopics.NotificationReceipt}.{agent.Name}",
                receipt.ToEnvelope<UserNotificationReceipt>(source: agent.Name), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not publish the receipt for notification {NotificationId}", notification.NotificationId);
        }
        return MessageResult.Ack;
    }

    /// <summary>Posts the notification to ntfy. Null when accepted, else a short reason. Never throws for a delivery failure.</summary>
    internal async Task<string?> SendAsync(UserNotification notification, CancellationToken ct)
    {
        var o = Options;
        if (NotificationSettings.NtfyTopic(o, notification.Kind) is not { } topic)
            return "no topic";

        var payload = new Dictionary<string, object?>
        {
            ["topic"] = topic,
            ["title"] = notification.Title,
            ["message"] = notification.Body,
            ["tags"] = notification.Tags,
        };
        if (Priority(o, notification) is { } priority)
            payload["priority"] = priority;
        if (notification.Link is { } url)
        {
            payload["click"] = url;
            payload["actions"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["action"] = "view", ["label"] = notification.LinkLabel ?? "Open", ["url"] = url, ["clear"] = true,
                },
            };
        }

        var server = NotificationSettings.NtfyServer(o);
        using var request = new HttpRequestMessage(HttpMethod.Post, server + "/")
        {
            Content = JsonContent.Create(payload),
        };
        if (NotificationSettings.NtfyToken(o) is { } token)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
                return null;
            logger.LogWarning("The ntfy notification to {Server} was refused: HTTP {Status}", server, (int)response.StatusCode);
            return $"HTTP {(int)response.StatusCode}";
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("The ntfy notification to {Server} failed: {Error}", server, ex.Message);
            return ex is TaskCanceledException ? "timed out" : "unreachable";
        }
    }

    /// <summary>
    /// The ntfy priority: an approval keeps the approval push priority (0 leaves the server's
    /// default); a <c>notify_user</c> notification maps its urgency (low 2, normal 3, high 5).
    /// </summary>
    internal static int? Priority(AgentHostOptions o, UserNotification notification)
    {
        if (notification.Kind == UserNotificationKinds.Approval)
            return o.ConsequentialActionGate.Push.Priority is >= 1 and <= 5 ? o.ConsequentialActionGate.Push.Priority : null;
        return UserNotificationUrgency.Parse(notification.Urgency) switch
        {
            UserNotificationUrgency.Low => 2,
            UserNotificationUrgency.High => 5,
            _ => 3,
        };
    }
}
