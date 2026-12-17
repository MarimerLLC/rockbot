// Ported from MarimerLLC/rockbot src/RockBot.Tools.Mcp/McpSurfaceFingerprint.cs at dee954a.
// Tools only (mini-rockbot bridges no prompts or resources); annotations are hashed too, so a
// tool that changes its read-only or destructive hint counts as a changed surface.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace MiniRockBot.Bridge.Mcp;

/// <summary>
/// SHA-256 fingerprint of the tools an MCP server lists, to tell whether its surface changed.
/// Descriptions and schemas are both hashed: a server can keep every name and rewrite every
/// description and schema. Schemas are canonicalised first (object keys sorted at every level,
/// array order kept), so a server that merely reorders keys doesn't look changed.
/// </summary>
internal static class McpSurfaceFingerprint
{
    private const char FieldSeparator = '\u001F';
    private const char RecordSeparator = '\u001E';

    public static string Of(IEnumerable<Tool> tools)
    {
        var sb = new StringBuilder();
        foreach (var tool in tools.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            sb.Append(tool.Name).Append(FieldSeparator)
              .Append(tool.Title).Append(FieldSeparator)
              .Append(tool.Description).Append(FieldSeparator)
              .Append(Canonicalize(tool.InputSchema.GetRawText()));
            if (tool.OutputSchema is { } output)
                sb.Append(FieldSeparator).Append("output").Append(FieldSeparator).Append(Canonicalize(output.GetRawText()));
            if (tool.Annotations is { } a)
                sb.Append(FieldSeparator).Append("hints").Append(FieldSeparator)
                  .Append($"{a.ReadOnlyHint}/{a.DestructiveHint}/{a.IdempotentHint}/{a.OpenWorldHint}");
            sb.Append(RecordSeparator);
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>
    /// Canonical JSON text: object keys sorted ordinally at every level, array order kept, no
    /// insignificant whitespace. Null or blank input becomes <c>""</c>; text that isn't JSON is
    /// returned as-is so it still contributes to the hash.
    /// </summary>
    public static string Canonicalize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(json);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
                WriteCanonical(writer, doc.RootElement);
            return Encoding.UTF8.GetString(stream.ToArray());
        }
        catch (JsonException)
        {
            return json;
        }
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }
}
