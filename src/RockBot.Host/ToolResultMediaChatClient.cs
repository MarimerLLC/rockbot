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
            var reshaped = false;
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
                    // A result of text parts with no file in them (the kernel builds one when the
                    // model cannot be shown the file) goes as its joined text, not as a list an
                    // OpenAI-compatible API would serialize as JSON.
                    if (result.Result is string)
                        contents.Add(content);
                    else
                    {
                        contents.Add(new FunctionResultContent(result.CallId, Joined(parts)));
                        reshaped = true;
                    }
                    continue;
                }

                media.AddRange(files);
                contents.Add(new FunctionResultContent(result.CallId, Joined(parts)));
                reshaped = true;
            }

            if (media.Count == 0)
            {
                if (reshaped)
                {
                    changed = true;
                    shaped.Add(new ChatMessage(message.Role, contents) { AuthorName = message.AuthorName, MessageId = message.MessageId });
                }
                else
                    shaped.Add(message);
                continue;
            }

            changed = true;
            shaped.Add(new ChatMessage(message.Role, contents) { AuthorName = message.AuthorName, MessageId = message.MessageId });
            shaped.Add(new ChatMessage(ChatRole.User, media) { AuthorName = message.AuthorName });
        }

        return changed ? shaped : original;
    }

    /// <summary>The result's text: its text parts joined with spaces.</summary>
    private static string Joined(IEnumerable<AIContent> parts) =>
        string.Join(" ", parts.OfType<TextContent>().Select(t => t.Text));

    private static IReadOnlyList<AIContent> Parts(object? result) => result switch
    {
        null => [],
        string text => [new TextContent(text)],
        AIContent content => [content],
        IEnumerable<AIContent> parts => [.. parts],
        _ => [new TextContent(result.ToString() ?? string.Empty)],
    };
}
