using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace RockBot.Tools.Mcp;

/// <summary>
/// How a tool result's <c>structuredContent</c> is shown to the model (#870), and how JSON is
/// found inside a text block. Shared by <see cref="McpToolExecutor"/> (which decides whether the
/// structured block is worth adding) and the bridge's binary capture (which must clean base64 out
/// of both), so the two recognise the same shapes.
/// </summary>
internal static class McpStructuredContent
{
    /// <summary>Label on the text block that carries a result's <c>structuredContent</c>.</summary>
    public const string Label = "Structured result (JSON):";

    /// <summary>Stands in for a string the result's text blocks already contain.</summary>
    public const string ShownAboveMarker = "[shown in the text above]";

    /// <summary>Strings shorter than this are kept even when the text contains them.</summary>
    private const int MinElidedLength = 16;

    /// <summary>Strings at least this long are checked for base64 or mangled binary.</summary>
    private const int MinBinaryLength = 1024;

    /// <summary>
    /// Largest <c>structuredContent</c>, in UTF-8 bytes of its JSON, carried on
    /// <see cref="ToolInvokeResponse.StructuredContent"/> (#877). A guard against a runaway
    /// payload on the bus, not a limit any ordinary result comes near.
    /// </summary>
    public const int MaxTransportBytes = 1024 * 1024;

    /// <summary>How many places in a text block are tried as the start of its JSON.</summary>
    private const int MaxJsonCandidates = 4;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false,
        MaxDepth = 1000,
    };

    /// <summary>JSON found inside a text block, with the prose around it.</summary>
    /// <param name="Prefix">Text before the JSON (a summary line, an opening code fence), verbatim.</param>
    /// <param name="Json">The JSON itself.</param>
    /// <param name="Suffix">Text after the JSON (a closing code fence), verbatim.</param>
    /// <param name="Value">The parsed JSON.</param>
    public sealed record JsonInText(string Prefix, string Json, string Suffix, JsonElement Value);

    /// <summary>
    /// Finds a JSON object or array in <paramref name="text"/>: the whole text, the text from the
    /// first line that starts one (after a summary or a preamble of any length), or the body of a
    /// code fence. Null when there is none.
    /// </summary>
    public static JsonInText? FindJson(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var candidates = 0;
        var lineStart = 0;
        while (lineStart < text.Length && candidates < MaxJsonCandidates)
        {
            var lineEnd = text.IndexOf('\n', lineStart);
            if (lineEnd < 0) lineEnd = text.Length;
            var line = text.AsSpan(lineStart, lineEnd - lineStart).Trim();

            if (line.StartsWith("```"))
            {
                candidates++;
                var bodyStart = Math.Min(lineEnd + 1, text.Length);
                var close = text.IndexOf("```", bodyStart, StringComparison.Ordinal);
                if (close >= 0 && Parse(text[bodyStart..close]) is { } fenced)
                    return new JsonInText(text[..bodyStart], text[bodyStart..close], text[close..], fenced);
            }
            else if (line.Length > 0 && line[0] is '{' or '[')
            {
                candidates++;
                if (Parse(text[lineStart..]) is { } value)
                    return new JsonInText(text[..lineStart], text[lineStart..], "", value);
            }

            lineStart = lineEnd + 1;
        }
        return null;
    }

    /// <summary>
    /// The text of the block that shows <paramref name="structured"/> to the model, or null when
    /// the result's text blocks already say all of it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Null when a text block is the same JSON (the SDK default and the spec's back-compat advice,
    /// with or without a summary or fence around it), the same scalar, or contains every string in
    /// it — the shape of a server that writes its prose for the model and the same facts as
    /// structured content for programs.
    /// </para>
    /// <para>
    /// Otherwise the JSON is rendered compact and readable (non-ASCII left as is), with two kinds
    /// of string replaced by a note: one a text block already contains, so a long answer is not
    /// shown twice, and one that is base64 or binary decoded as text, which only capture can make
    /// useful and which would otherwise flood context.
    /// </para>
    /// </remarks>
    public static string? Render(JsonElement structured, IReadOnlyList<string> texts)
    {
        if (structured.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;

        if (texts.Any(t => SaysTheSame(t, structured))) return null;
        if (structured.ValueKind is JsonValueKind.Object or JsonValueKind.Array && texts.Count > 0
            && EveryStringIsCovered(structured, texts))
            return null;

        string json;
        try
        {
            var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
                Write(writer, structured, texts);
            json = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            json = structured.GetRawText();
        }

        return $"{Label}\n{json}";
    }

    /// <summary>
    /// What a result's <c>structuredContent</c> carries on <see cref="ToolInvokeResponse.StructuredContent"/>
    /// (#877): the value itself, detached from the result's document, or null when there is none or
    /// its JSON as the bus writes it (default escaping) is larger than <see cref="MaxTransportBytes"/>
    /// (<paramref name="dropped"/> then says so, with that size, for the caller to log).
    /// <paramref name="carriesBinary"/> is true when a carried value still holds a base64 or
    /// binary-looking string that capture left in place, so the caller can point the operator at a
    /// capture rule.
    /// </summary>
    public static JsonElement? ForTransport(JsonElement? structured, out long? dropped, out bool carriesBinary)
    {
        dropped = null;
        carriesBinary = false;
        if (structured is not { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } value)
            return null;

        var size = EncodedSize(value);
        if (size > MaxTransportBytes)
        {
            dropped = size;
            return null;
        }
        carriesBinary = HasBinaryString(value);
        return value.Clone();
    }

    /// <summary>
    /// Bytes <paramref name="value"/> takes when written with the default encoder, as the bus
    /// serializer writes it; counted, not buffered.
    /// </summary>
    private static long EncodedSize(JsonElement value)
    {
        using var counter = new CountingStream();
        using (var writer = new Utf8JsonWriter(counter, new JsonWriterOptions { MaxDepth = 1000 }))
            value.WriteTo(writer);
        return counter.Length;
    }

    private static bool HasBinaryString(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().Any(p => HasBinaryString(p.Value)),
        JsonValueKind.Array => element.EnumerateArray().Any(HasBinaryString),
        JsonValueKind.String => LooksBinary(element.GetString() ?? ""),
        _ => false,
    };

    /// <summary>A write-only stream that only counts what is written to it.</summary>
    private sealed class CountingStream : Stream
    {
        private long _length;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _length;
        public override long Position { get => _length; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override void Write(byte[] buffer, int offset, int count) => _length += count;
        public override void Write(ReadOnlySpan<byte> buffer) => _length += buffer.Length;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>
    /// Whether <paramref name="value"/> is a long run of base64, or binary that a server decoded as
    /// text and mangled: either way, unreadable bytes rather than content.
    /// </summary>
    public static bool LooksBinary(string value) => LooksBase64(value) || LooksMangled(value);

    /// <summary>
    /// Whether a string is binary that some server decoded as text and wrecked in the process.
    /// </summary>
    /// <remarks>
    /// U+FFFD is the giveaway: it is what a UTF-8 decoder substitutes for a byte sequence it
    /// cannot represent, so a PNG run through <c>Encoding.UTF8.GetString</c> comes out studded
    /// with them. The thresholds keep an ordinary document that happens to carry a couple of
    /// encoding glitches out of scope — at eight or more in a kilobyte the file is not text
    /// anyone can use.
    /// </remarks>
    public static bool LooksMangled(string value)
    {
        const int MinReplacementChars = 8;

        if (value.Length < MinBinaryLength) return false;

        var count = 0;
        foreach (var c in value)
        {
            if (c != '�') continue;
            if (++count >= MinReplacementChars) return true;
        }
        return false;
    }

    private static bool LooksBase64(string value)
    {
        if (value.Length < MinBinaryLength) return false;
        foreach (var c in value)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=' or '-' or '_' or '\r' or '\n') continue;
            return false;
        }
        return true;
    }

    private static JsonElement? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool SaysTheSame(string text, JsonElement structured)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();

        switch (structured.ValueKind)
        {
            case JsonValueKind.Object or JsonValueKind.Array:
                return FindJson(trimmed) is { } found && JsonElement.DeepEquals(found.Value, structured);
            case JsonValueKind.String:
                if (string.Equals(trimmed, structured.GetString()?.Trim(), StringComparison.Ordinal)) return true;
                break;
            default:
                if (string.Equals(trimmed, structured.GetRawText(), StringComparison.Ordinal)) return true;
                break;
        }

        // A scalar written as JSON ("\"ok\"", "4.0").
        return Parse(trimmed) is { } parsed && JsonElement.DeepEquals(parsed, structured);
    }

    private static bool EveryStringIsCovered(JsonElement element, IReadOnlyList<string> texts) =>
        element.ValueKind switch
        {
            JsonValueKind.Object => element.EnumerateObject().All(p => EveryStringIsCovered(p.Value, texts)),
            JsonValueKind.Array => element.EnumerateArray().All(e => EveryStringIsCovered(e, texts)),
            JsonValueKind.String => IsCovered(element.GetString(), texts),
            // A number the text doesn't mention is data the model would lose.
            JsonValueKind.Number => IsCovered(element.GetRawText(), texts),
            _ => true,
        };

    /// <summary>Whether a text block contains <paramref name="value"/> (an empty value always is).</summary>
    private static bool IsCovered(string? value, IReadOnlyList<string> texts)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return true;
        foreach (var text in texts)
            if (text.Contains(trimmed, StringComparison.Ordinal)) return true;
        return false;
    }

    private static void Write(Utf8JsonWriter writer, JsonElement element, IReadOnlyList<string> texts)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    Write(writer, property.Value, texts);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    Write(writer, item, texts);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                var value = element.GetString() ?? "";
                if (LooksBinary(value))
                    writer.WriteStringValue(
                        $"[{value.Length.ToString("N0", CultureInfo.InvariantCulture)} characters of binary data, not shown]");
                else if (value.Trim().Length >= MinElidedLength && IsCovered(value, texts))
                    writer.WriteStringValue(ShownAboveMarker);
                else
                    writer.WriteStringValue(value);
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }
}
