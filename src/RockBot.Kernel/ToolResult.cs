using System.Text.Json;
using Microsoft.Extensions.AI;

namespace RockBot.Kernel;

/// <summary>
/// A file for the model to look at, on its way from a tool to the model. Its bytes never go into
/// the stored history: the loop keeps them under an id and puts them in the prompt only while the
/// session's model can take that media type.
/// </summary>
/// <param name="MediaType">What the file is, such as <c>image/png</c> or <c>application/pdf</c>.</param>
/// <param name="Bytes">The whole file.</param>
/// <param name="EstimatedTokens">What it counts as in the token estimate.</param>
/// <param name="Path">The workspace path it came from, when it has one.</param>
public sealed record ToolAttachment(string MediaType, byte[] Bytes, int EstimatedTokens, string? Path = null);

/// <summary>
/// What a tool returned: the text the model reads, and any files it may look at. A tool that returns
/// anything else is reported as its text, as before.
/// </summary>
public sealed record ToolResult(string Text, IReadOnlyList<ToolAttachment> Attachments)
{
    /// <summary>Key under which the ids of a result's attachments are stored beside it.</summary>
    public const string AttachmentsKey = "rockbot.attachments";

    /// <summary>
    /// The text of a result as it comes back from storage: what was stored as text reads back as
    /// JSON, not as a string, so both are the result's text.
    /// </summary>
    public static string TextOf(FunctionResultContent result) => TextOf(result.Result);

    /// <summary>
    /// The text a result carries, however it arrives: a string, the JSON of one, or the text parts
    /// of the list a prompt is built with (the loop puts a result's file beside its text as parts).
    /// </summary>
    public static string TextOf(object? result) => result switch
    {
        null => "",
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? "",
        JsonElement element => element.GetRawText(),
        AIContent content => PartsText([content]),
        IEnumerable<AIContent> parts => PartsText(parts),
        _ => result.ToString() ?? "",
    };

    private static string PartsText(IEnumerable<AIContent> parts) =>
        string.Join(" ", parts.OfType<TextContent>().Select(t => t.Text));

    /// <summary>The attachment ids a stored result carries, in order; empty when it carries none.</summary>
    public static IReadOnlyList<long> AttachmentIds(FunctionResultContent result) =>
        result.AdditionalProperties is { } properties && properties.TryGetValue(AttachmentsKey, out var value)
            ? value switch
            {
                JsonElement { ValueKind: JsonValueKind.Array } array => [.. array.EnumerateArray().Select(e => e.GetInt64())],
                IEnumerable<long> ids => [.. ids],
                _ => [],
            }
            : [];
}
