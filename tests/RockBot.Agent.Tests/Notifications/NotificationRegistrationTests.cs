using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Agent.Notifications;
using RockBot.Host;
using RockBot.Messaging;
using RockBot.Tools;

namespace RockBot.Agent.Tests.Notifications;

/// <summary>#896: the notification services resolve from the registrations the agent uses.</summary>
[TestClass]
public class NotificationRegistrationTests
{
    [TestMethod]
    public async Task AddUserNotifications_Resolves()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rockbot-notify-di-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var services = new ServiceCollection();
            services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
            services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
            services.AddOptions<AgentHostOptions>();
            services.AddSingleton<IMessagePublisher, RecordingPublisher>();
            services.AddSingleton<IMessageSubscriber, NullSubscriber>();
            services.AddSingleton(new AgentIdentity("rockbot"));
            services.AddSingleton(NotificationTestHost.Clock(dir));
            services.AddSingleton<IToolRegistry, EmptyRegistry>();
            services.AddUserNotifications();

            await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

            var publisher = provider.GetRequiredService<IUserNotificationPublisher>();
            Assert.AreSame(provider.GetRequiredService<UserNotificationService>(), publisher);
            var hosted = provider.GetServices<IHostedService>().ToList();
            Assert.IsTrue(hosted.Any(h => h is UserNotificationService));
            Assert.IsTrue(hosted.Any(h => h is NtfyNotificationSink));
            Assert.IsTrue(hosted.Any(h => h is NotificationToolRegistrar));
            Assert.IsFalse(provider.GetRequiredService<INotificationSinkDirectory>().IsAvailable("ntfy", "tool"), "off by default");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* temp */ }
        }
    }

    private sealed class EmptyRegistry : IToolRegistry
    {
        public IReadOnlyList<ToolRegistration> GetTools() => [];
        public IToolExecutor? GetExecutor(string toolName) => null;
        public void Register(ToolRegistration registration, IToolExecutor executor) { }
        public bool Unregister(string toolName) => false;
    }
}
