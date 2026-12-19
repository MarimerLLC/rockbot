using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace RockBot.Kernel.Tests;

/// <summary>
/// A model that plays back scripted steps, one per call, and records what it was sent. A step is
/// a list of streamed updates: text pieces and tool calls.
/// </summary>
internal sealed class ScriptedChatClient : IChatClient
{
    private readonly Queue<IReadOnlyList<AIContent>> _steps = new();

    public List<List<ChatMessage>> Requests { get; } = [];

    public List<ChatOptions?> Options { get; } = [];

    public TimeSpan Delay { get; set; }

    /// <summary>Awaited before each answer: lets a test hold this model until something else has happened.</summary>
    public Func<Task>? Before { get; set; }

    public ScriptedChatClient Reply(params AIContent[] contents)
    {
        _steps.Enqueue(contents);
        return this;
    }

    public ScriptedChatClient ReplyText(params string[] pieces) => Reply([.. pieces.Select(p => (AIContent)new TextContent(p))]);

    public ScriptedChatClient CallTool(string callId, string name, Dictionary<string, object?>? arguments = null) =>
        Reply(new FunctionCallContent(callId, name, arguments ?? []));

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in GetStreamingResponseAsync(messages, options, cancellationToken))
            updates.Add(update);
        return updates.ToChatResponse();
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        lock (Requests)
        {
            Requests.Add(messages.Select(m => m.Clone()).ToList());
            Options.Add(options);
        }

        if (Before is not null)
            await Before();
        if (Delay > TimeSpan.Zero)
            await Task.Delay(Delay, cancellationToken);

        IReadOnlyList<AIContent> step;
        lock (_steps)
        {
            if (!_steps.TryDequeue(out step!))
                throw new InvalidOperationException("The script has no more steps.");
        }

        var messageId = Guid.NewGuid().ToString("N");
        foreach (var content in step)
            yield return new ChatResponseUpdate(ChatRole.Assistant, [content]) { MessageId = messageId };
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
