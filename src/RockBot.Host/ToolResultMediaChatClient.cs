using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace RockBot.Host;

/// <summary>
/// Sits on an OpenAI-compatible client, whose <c>tool</c> messages carry text only. A tool result
/// holding a file for the model to look at is sent as its text, and the file itself as one user
/// message right after that tool message, which the API does accept. Streaming and single calls are
/// shaped the same way.
/// </summary>
public sealed class ToolResultMediaChatClient : DelegatingChatClient
{
    public ToolResultMediaChatClient(IChatClient inner) : base(inner)
    {
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        await base.GetResponseAsync(Prepare(messages), options, cancellationToken);

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var update in base.GetStreamingResponseAsync(Prepare(messages), options, cancellationToken)
                         .WithCancellation(cancellationToken))
        {
            yield return update;
        }
    }

    /// <summary>The messages as sent: each result's files moved into one user message after it.</summary>
    internal static IReadOnlyList<ChatMessage> Prepare(IEnumerable<ChatMessage> messages)
    {
        var original = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        var shaped = new List<ChatMessage>();
        var changed = false;

        foreach (var message in original)
        {
            var media = new List<AIContent>();
            var contents = new List<AIContent>();
            foreach (var content in message.Contents)
            {
                if (content is not FunctionResultContent result || result.Result is null)
                {
                    contents.Add(content);
                    continue;
                }

                var parts = Parts(result.Result);
                var files = parts.OfType<DataContent>().Where(d => d.Data is { Length: > 0 }).ToList();
                if (files.Count == 0)
                {
                    contents.Add(content);
                    continue;
                }

                media.AddRange(files);
                contents.Add(new FunctionResultContent(result.CallId,
                    string.Concat(parts.OfType<TextContent>().Select(t => t.Text))));
            }

            if (media.Count == 0)
            {
                shaped.Add(message);
                continue;
            }

            changed = true;
            shaped.Add(new ChatMessage(message.Role, contents) { AuthorName = message.AuthorName, MessageId = message.MessageId });
            shaped.Add(new ChatMessage(ChatRole.User, media) { AuthorName = message.AuthorName });
        }

        return changed ? shaped : original;
    }

    private static IReadOnlyList<AIContent> Parts(object? result) => result switch
    {
        null => [],
        string text => [new TextContent(text)],
        AIContent content => [content],
        IEnumerable<AIContent> parts => [.. parts],
        _ => [new TextContent(result.ToString() ?? string.Empty)],
    };
}
