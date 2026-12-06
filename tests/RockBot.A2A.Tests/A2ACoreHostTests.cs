using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RockBot.Host;
using RockBot.Messaging;

namespace RockBot.A2A.Tests;

/// <summary>
/// An agent that only answers A2A tasks (the SampleAgent's shape) runs on the core host: its
/// whole graph validates with no agent loop, profile, feedback store or working memory, and its
/// task handler resolves with the chat client.
/// </summary>
[TestClass]
public class A2ACoreHostTests
{
    [TestMethod]
    public async Task TaskServingAgent_OnTheCoreHost_ValidatesOnBuild_AndResolvesItsHandler()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IMessagePublisher, TrackingPublisher>();
        services.AddSingleton<IMessageSubscriber, NoSubscriber>();
        services.AddRockBotChatClient(new FixedReplyChatClient());
        services.AddRockBotCoreHost(agent =>
        {
            agent.WithIdentity("TaskServer");
            agent.AddA2A(opts => opts.Card = new AgentCard
            {
                AgentName = "TaskServer",
                Description = "test",
                Version = "1.0",
                Skills = [new AgentSkill { Id = "echo", Name = "Echo", Description = "Echoes." }]
            });
            agent.Services.AddScoped<IAgentTaskHandler, ChatTaskHandler>();
        });

        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();

        Assert.IsInstanceOfType<ChatTaskHandler>(scope.ServiceProvider.GetRequiredService<IAgentTaskHandler>());
        Assert.IsNotNull(scope.ServiceProvider.GetRequiredService<IMessageHandler<AgentTaskRequest>>());
        Assert.IsFalse(services.Any(d => d.ServiceType == typeof(AgentLoopRunner)));
    }

    private sealed class ChatTaskHandler(IChatClient chatClient) : IAgentTaskHandler
    {
        public async Task<AgentTaskResult> HandleTaskAsync(AgentTaskRequest request, AgentTaskContext context)
        {
            var reply = await chatClient.GetResponseAsync([new ChatMessage(ChatRole.User, "x")]);
            return new AgentTaskResult
            {
                TaskId = request.TaskId,
                State = AgentTaskState.Completed,
                Message = new AgentMessage { Role = "agent", Parts = [new AgentMessagePart { Kind = "text", Text = reply.Text }] }
            };
        }
    }

    private sealed class NoSubscriber : IMessageSubscriber
    {
        public Task<ISubscription> SubscribeAsync(string topic, string subscriptionName,
            Func<MessageEnvelope, CancellationToken, Task<MessageResult>> handler,
            CancellationToken cancellationToken = default, int dispatchConcurrency = 1)
            => throw new NotSupportedException("not started in this test");

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FixedReplyChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
