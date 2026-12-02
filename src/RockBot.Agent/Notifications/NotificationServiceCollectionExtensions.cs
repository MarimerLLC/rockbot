using Microsoft.Extensions.DependencyInjection;

namespace RockBot.Agent.Notifications;

/// <summary>DI registration for user notifications (#896).</summary>
internal static class NotificationServiceCollectionExtensions
{
    /// <summary>
    /// Registers the notification publisher (dedupe, rate limit, quiet hours, routing, landing), the
    /// in-process ntfy sink and the <c>notify_user</c> registrar, which adds the tool only when
    /// <c>AgentHost:Notifications:Enabled</c> is true. Needs a message bus, the agent identity,
    /// <c>AgentClock</c>, the tool registry and <c>AgentHostOptions</c>.
    /// </summary>
    public static IServiceCollection AddUserNotifications(this IServiceCollection services)
    {
        services.AddHttpClient(NtfyNotificationSink.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(15));
        services.AddSingleton<NtfyNotificationSink>();
        services.AddSingleton<INotificationSink>(sp => sp.GetRequiredService<NtfyNotificationSink>());
        services.AddHostedService(sp => sp.GetRequiredService<NtfyNotificationSink>());
        services.AddSingleton<INotificationSinkDirectory, NotificationSinkDirectory>();
        services.AddSingleton<UserNotificationService>();
        services.AddSingleton<IUserNotificationPublisher>(sp => sp.GetRequiredService<UserNotificationService>());
        services.AddHostedService(sp => sp.GetRequiredService<UserNotificationService>());
        services.AddHostedService<NotificationToolRegistrar>();
        return services;
    }
}
