using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Host;
using RockBot.Messaging;

namespace RockBot.Host.Tests;

/// <summary>
/// Working memory is optional for the chat client: it only stashes oversized tool results. An
/// agent that registers none (the SampleAgent offers no tools) must still get a client, and an
/// oversized result is then cut head-only, with no promise that it can be fetched back.
/// </summary>
[TestClass]
public class OptionalWorkingMemoryTests
{
    private const string LegacyMarker = "[truncated to fit context window]";
    private const string ElisionMarkerPrefix = "[content elided to fit context window";

    [TestMethod]
    public async Task ChatClient_Resolves_WhenNoWorkingMemoryIsRegistered()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMessagePublisher, StubPublisher>(); // every agent has its bus
        services.AddRockBotHost(agent => agent.WithIdentity("no-memory-agent"));
        services.AddRockBotChatClient(new FixedReplyChatClient("ok"));

        await using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IChatClient>();

        Assert.IsInstanceOfType<RockBotFunctionInvokingChatClient>(client);
        Assert.IsNull(provider.GetService<IWorkingMemory>());
    }

    [TestMethod]
    public async Task ChatClient_WithoutWorkingMemory_AnswersAPlainPrompt()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMessagePublisher, StubPublisher>(); // every agent has its bus
        services.AddRockBotHost(agent => agent.WithIdentity("no-memory-agent"));
        services.AddRockBotChatClient(new FixedReplyChatClient("echo: hi"));

        await using var provider = services.BuildServiceProvider();
        var response = await provider.GetRequiredService<IChatClient>()
            .GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.AreEqual("echo: hi", response.Text);
    }

    [TestMethod]
    public async Task Cap_WithoutWorkingMemory_TruncatesHeadOnly_AndRegistersNothing()
    {
        var stashState = new AgentLoopStashContext.State { SessionId = "sess-1" };
        var big = "HEAD" + new string('A', 4000) + "TAIL";

        var result = await AgentLoopRunner.CapToolResultAsync(
            big, "call-1", "fetch_url", workingMemory: null, stashState,
            maxChars: 500, headRatio: 0.6, ttl: TimeSpan.FromMinutes(60), logger: NullLogger.Instance);

        StringAssert.StartsWith(result, "HEAD");
        StringAssert.EndsWith(result, LegacyMarker);
        Assert.IsFalse(result.Contains(ElisionMarkerPrefix), "no stash, so no marker inviting a fetch");
        Assert.IsTrue(stashState.Registry.IsEmpty);
    }

    [TestMethod]
    public async Task Trim_WithoutWorkingMemory_TruncatesHeadOnly_AndRegistersNothing()
    {
        var stashState = new AgentLoopStashContext.State { SessionId = "sess-1" };
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "go"),
            new(ChatRole.Assistant, [new FunctionCallContent("call-1", "fetch_url")]),
            new(ChatRole.Tool, [new FunctionResultContent("call-1", "HEAD" + new string('A', 20_000))]),
            new(ChatRole.Assistant, [new FunctionCallContent("call-2", "fetch_url")]),
            new(ChatRole.Tool, [new FunctionResultContent("call-2", "small")]),
        };

        await ToolResultTrimmer.TrimAsync(
            messages, maxTokens: 1_000, "sess-1", stashState, workingMemory: null,
            headTailRatio: 0.6, stashTtlMinutes: 60, NullLogger.Instance);

        var trimmed = ((FunctionResultContent)messages[2].Contents[0]).Result!.ToString()!;
        Assert.IsTrue(trimmed.Length < 20_000, $"the old result was cut (length {trimmed.Length})");
        StringAssert.StartsWith(trimmed, "HEAD");
        StringAssert.EndsWith(trimmed, LegacyMarker);
        Assert.IsTrue(stashState.Registry.IsEmpty);
    }

    private sealed class StubPublisher : IMessagePublisher
    {
        public Task PublishAsync(string topic, MessageEnvelope envelope, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FixedReplyChatClient(string reply) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
