// Ported from MarimerLLC/rockbot src/RockBot.Tools.Mcp/McpToolExecutor.cs (MapContentBlocks) and
// src/RockBot.Wisp/WispExecutor.cs (TryExtractSoftError) at dee954a.
using System.Globalization;
using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace MiniRockBot.Bridge.Mcp;

/// <summary>One piece of a call result: text, or binary the client saves to a file.</summary>
/// <param name="Type"><c>text</c>, <c>image</c>, <c>audio</c> or <c>resource</c> (an embedded binary resource).</param>
/// <param name="Data">Base64 of the bytes, for binary pieces.</param>
public sealed record McpContentItem(string Type, string? Text = null, string? MimeType = null, string? Data = null, string? Uri = null);

/// <summary>What <c>POST /mcp/call</c> returns.</summary>
/// <param name="Error">
/// Why the call failed, when it did: <c>tool-error</c> (the server said so), <c>soft-error</c> (an
/// error in a result the server called a success), <c>timeout</c>, <c>rejected</c>,
/// <c>unavailable</c>, <c>unknown-server</c>, <c>unknown-tool</c>, <c>invalid-arguments</c>,
/// <c>auth</c>, <c>too-many-operations</c> or <c>failed</c>. The content says it in words.
/// </param>
/// <param name="Operation">Set when the call runs in the background: the operation whose ending comes later as an event.</param>
public sealed record McpCallResponse(bool IsError, string? Error, IReadOnlyList<McpContentItem> Content, string? Operation = null)
{
    public static McpCallResponse Fail(string error, string message) => new(true, error, [new("text", message)]);
}

/// <summary>Maps an MCP tool result to <see cref="McpCallResponse"/>.</summary>
internal static class McpResults
{
    // Content mapping adapted from MarimerLLC/rockbot src/RockBot.Tools.Mcp/McpToolExecutor.cs
    // (MapContentBlocks) at dee954a. Binary is returned as data for the client to save, not
    // described; only files a server stages (McpFiles) are saved by the bridge. SDK 2.4.1's DecodedData replaces
    // RockBot's McpBinaryPayload (audit lesson 39: Data is base64 text, DecodedData the bytes).
    public static McpCallResponse Map(CallToolResult result)
    {
        var content = new List<McpContentItem>(result.Content.Count + 1);
        foreach (var block in result.Content)
        {
            content.Add(block switch
            {
                TextContentBlock text => new McpContentItem("text", text.Text),
                ImageContentBlock image => Binary("image", image.MimeType, () => image.DecodedData),
                AudioContentBlock audio => Binary("audio", audio.MimeType, () => audio.DecodedData),
                EmbeddedResourceBlock { Resource: TextResourceContents text } =>
                    new McpContentItem("text", $"[resource {text.Uri}{MimeSuffix(text.MimeType)}]\n{text.Text}", text.MimeType, Uri: text.Uri),
                EmbeddedResourceBlock { Resource: BlobResourceContents blob } =>
                    Binary("resource", blob.MimeType, () => blob.DecodedData) with { Uri = blob.Uri },
                ResourceLinkBlock link => new McpContentItem("text", DescribeLink(link), link.MimeType, Uri: link.Uri),
                _ => new McpContentItem("text", $"[{block.Type} content, not shown]"),
            });
        }

        var texts = content.Where(c => c.Type == "text" && !string.IsNullOrEmpty(c.Text)).Select(c => c.Text!).ToList();
        if (result.StructuredContent is { } structured && McpStructuredContent.Render(structured, texts) is { } rendered)
            content.Add(new McpContentItem("text", rendered));

        if (result.IsError == true)
            return new McpCallResponse(true, "tool-error", content);
        if (texts.Count == 1 && SoftError(texts[0]) is { } softError)
            return new McpCallResponse(true, "soft-error", [new McpContentItem("text", $"The server reported an error: {softError}"), .. content]);
        return new McpCallResponse(false, null, content);
    }

    // Ported from MarimerLLC/rockbot src/RockBot.Wisp/WispExecutor.cs (TryExtractSoftError) at dee954a.
    /// <summary>
    /// An error some servers return as ordinary content instead of flagging the result: a top-level
    /// object with a string <c>error</c>, or an HTTP-style error (an integer <c>status</c> from 400
    /// to 599, as a number or a string, with a non-empty string <c>message</c>). Kept narrow, so a
    /// resource with <c>"status":"open"</c> and a message still reads as data (audit lesson 38).
    /// </summary>
    internal static string? SoftError(string? content)
    {
        var trimmed = content?.TrimStart();
        if (string.IsNullOrEmpty(trimmed) || trimmed[0] != '{')
            return null;

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                return error.GetString() ?? "";

            if (root.TryGetProperty("status", out var statusElement)
                && HttpErrorStatus(statusElement) is { } status
                && root.TryGetProperty("message", out var message)
                && message.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(message.GetString()))
                return $"HTTP {status}: {message.GetString()}";

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int? HttpErrorStatus(JsonElement element)
    {
        var status = element.ValueKind switch
        {
            JsonValueKind.Number when element.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(element.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var text) => text,
            _ => 0,
        };
        return status is >= 400 and <= 599 ? status : null;
    }

    private static McpContentItem Binary(string type, string? mimeType, Func<ReadOnlyMemory<byte>> bytes)
    {
        try
        {
            return new McpContentItem(type, MimeType: mimeType, Data: Convert.ToBase64String(bytes().Span));
        }
        catch (FormatException)
        {
            return new McpContentItem("text", $"[{type}{MimeSuffix(mimeType)} that is not valid base64, not shown]", mimeType);
        }
    }

    private static string DescribeLink(ResourceLinkBlock link)
    {
        var label = !string.IsNullOrWhiteSpace(link.Title) ? link.Title : link.Name;
        var details = new List<string>();
        if (!string.IsNullOrWhiteSpace(link.MimeType)) details.Add(link.MimeType);
        if (link.Size is long size) details.Add($"{size.ToString("N0", CultureInfo.InvariantCulture)} bytes");
        return $"[resource link] {label}: {link.Uri}{(details.Count > 0 ? $" ({string.Join(", ", details)})" : "")}";
    }

    private static string MimeSuffix(string? mime) => string.IsNullOrWhiteSpace(mime) ? "" : $" ({mime})";
}
