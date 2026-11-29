using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using RockBot.Host;
using RockBot.Tools.Mcp.Elicitation;
using RockBot.UserProxy;

namespace RockBot.Agent.ActionGate;

/// <summary>
/// Editing a pending action's arguments before approving it (#879). The user edits only the
/// "editable arguments": the downstream tool's own arguments for a call through
/// <c>mcp_invoke_tool</c>, the whole argument object for any other tool. The proxy's envelope
/// (<c>server_name</c>, <c>tool_name</c>) is never sent for editing; an edit is put back into the
/// stored envelope, so a frontend has no way to name another tool or server.
/// </summary>
internal static class PendingActionEditing
{
    /// <summary>Largest editable argument object sent to frontends; a larger call can't be edited.</summary>
    internal const int EditableMaxChars = PendingActionSummary.NoticeArgumentsMaxChars;

    /// <summary>Most fields a form is built for; more than this gets the JSON editor.</summary>
    internal const int MaxFormFields = 40;

    private const int DiffValueMaxChars = 120;

    // Rewritten arguments go to a tool, never into HTML: keep quotes, accents and symbols as they
    // are rather than \u-escaping them, so the stored call reads like the one the model made.
    private static readonly JavaScriptEncoder Relaxed = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
    private static readonly JsonSerializerOptions CompactOptions = new() { Encoder = Relaxed };

    private static bool IsProxy(string toolName) =>
        string.Equals(toolName, ToolSideEffects.McpInvokeToolName, StringComparison.OrdinalIgnoreCase);

    /// <summary>The call's editable arguments as compact JSON, or null when it can't be edited.</summary>
    public static string? TryGetEditable(string toolName, string argumentsJson)
    {
        if (ParseObject(argumentsJson) is not { } root)
            return null;

        string? text;
        if (IsProxy(toolName))
        {
            text = Property(root, "arguments") switch
            {
                null or { ValueKind: JsonValueKind.Null } => "{}",
                { ValueKind: JsonValueKind.Object } inner => Compact(inner),
                { ValueKind: JsonValueKind.String } s when ParseObject(s.GetString()) is { } parsed => Compact(parsed),
                _ => null,
            };
        }
        else
        {
            text = Compact(root);
        }

        return text is { Length: <= EditableMaxChars } ? text : null;
    }

    /// <summary>
    /// The full arguments the edited call runs with: <paramref name="editedJson"/> itself, or, for
    /// <c>mcp_invoke_tool</c>, the stored envelope with its <c>arguments</c> replaced (kept as a
    /// string when it was one). Error is set when the edit isn't a JSON object.
    /// </summary>
    public static (string? ArgumentsJson, string? Error) Rewrap(string toolName, string originalArgumentsJson, string editedJson)
    {
        if (ParseObject(editedJson) is not { } edited)
            return (null, "The edited arguments must be a JSON object.");
        if (!IsProxy(toolName))
            return (Compact(edited), null);
        if (ParseObject(originalArgumentsJson) is not { } original)
            return (null, "The queued call can't be edited.");

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = Relaxed }))
        {
            writer.WriteStartObject();
            var replaced = false;
            foreach (var p in original.EnumerateObject())
            {
                if (!string.Equals(p.Name, "arguments", StringComparison.OrdinalIgnoreCase))
                {
                    p.WriteTo(writer);
                    continue;
                }
                replaced = true;
                if (p.Value.ValueKind == JsonValueKind.String)
                    writer.WriteString(p.Name, Compact(edited));
                else
                {
                    writer.WritePropertyName(p.Name);
                    edited.WriteTo(writer);
                }
            }
            if (!replaced)
            {
                writer.WritePropertyName("arguments");
                edited.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return (Encoding.UTF8.GetString(stream.ToArray()), null);
    }

    /// <summary>True when the two editable argument objects say the same thing (formatting aside).</summary>
    public static bool SameArguments(string a, string b) =>
        ParseObject(a) is { } x && ParseObject(b) is { } y && JsonElement.DeepEquals(x, y);

    /// <summary>
    /// A form for the editable arguments when the schema is flat: every property is text, a number,
    /// yes/no, a choice of strings, or several choices of strings, and every argument present is one
    /// of them with a value the form can show. Otherwise null, and the frontend edits the JSON.
    /// </summary>
    public static IReadOnlyList<McpQuestionField>? BuildFields(string? schemaJson, string editableJson)
    {
        if (ParseObject(schemaJson) is not { } schema
            || ParseObject(editableJson) is not { } args
            || Property(schema, "properties") is not { ValueKind: JsonValueKind.Object } properties)
            return null;

        var declared = properties.EnumerateObject().ToList();
        if (declared.Count is 0 or > MaxFormFields)
            return null;
        if (args.EnumerateObject().Any(a => !properties.TryGetProperty(a.Name, out _)))
            return null;

        var required = Property(schema, "required") is { ValueKind: JsonValueKind.Array } r
            ? r.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal)
            : [];

        var fields = new List<McpQuestionField>();
        foreach (var property in declared)
        {
            JsonElement? current = args.TryGetProperty(property.Name, out var value) ? value : null;
            var field = ToField(property.Name, property.Value, current, required.Contains(property.Name));
            if (field is null)
                return null;
            fields.Add(field);
        }
        return fields;
    }

    private static McpQuestionField? ToField(string name, JsonElement definition, JsonElement? current, bool required)
    {
        if (definition.ValueKind != JsonValueKind.Object)
            return null;
        // A value the form can't show or give back unchanged goes to the JSON editor: a null, an
        // empty string (a cleared field means "leave it out"), or multi-line text in a one-line box.
        if (current is { ValueKind: JsonValueKind.Null }
            || current is { ValueKind: JsonValueKind.String } s && (s.GetString() is "" || s.GetString()!.Contains('\n')))
            return null;

        var field = new McpQuestionField
        {
            Name = name,
            Kind = McpQuestionFieldKind.String,
            Title = Label(Text(definition, "title")) ?? Label(name),
            Description = Label(Text(definition, "description")),
            Required = required,
            Default = current?.GetRawText(),
        };

        if (StringEnum(definition) is { } choices)
        {
            if (current is { } c && (c.ValueKind != JsonValueKind.String || !choices.Contains(c.GetString()!)))
                return null;
            return field with { Kind = McpQuestionFieldKind.SingleSelect, Options = Options(choices) };
        }

        switch (SingleType(definition))
        {
            case "string":
                if (current is { ValueKind: not JsonValueKind.String })
                    return null;
                // A format the current value doesn't meet is dropped: a date picker would show
                // "2026-11-29T09:00" as empty, and the form's check would flag a value the user
                // never touched.
                var format = Text(definition, "format") is "email" or "uri" or "date" or "date-time" ? Text(definition, "format") : null;
                if (format is not null && current is { } text && !FitsFormat(format, text.GetString()!))
                    format = null;
                return field with
                {
                    Format = format,
                    MinLength = Int(definition, "minLength"),
                    MaxLength = Int(definition, "maxLength"),
                };
            case "number" or "integer" when current is null
                                            || current is { ValueKind: JsonValueKind.Number } n && RoundTrips(n, SingleType(definition) == "integer"):
                return field with
                {
                    Kind = SingleType(definition) == "integer" ? McpQuestionFieldKind.Integer : McpQuestionFieldKind.Number,
                    Minimum = Number(definition, "minimum"),
                    Maximum = Number(definition, "maximum"),
                };
            case "boolean" when current is null or { ValueKind: JsonValueKind.True or JsonValueKind.False }:
                return field with { Kind = McpQuestionFieldKind.Boolean };
            case "array" when Property(definition, "items") is { } items && StringEnum(items) is { } options:
                // An empty list goes to the JSON editor: the form leaves out a multi-select with
                // nothing chosen, so an untouched [] would vanish from the call.
                if (current is { } list
                    && (list.ValueKind != JsonValueKind.Array
                        || list.GetArrayLength() == 0
                        || list.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.String || !options.Contains(v.GetString()!))))
                    return null;
                return field with
                {
                    Kind = McpQuestionFieldKind.MultiSelect,
                    Options = Options(options),
                    MinItems = Int(definition, "minItems"),
                    MaxItems = Int(definition, "maxItems"),
                };
            default:
                return null;
        }
    }

    /// <summary>
    /// What changed between two editable argument objects, one line per argument:
    /// <c>start: 2026-11-29T12:00 → 2026-11-29T12:30</c>, <c>added location: Cafe</c>, <c>removed notes</c>.
    /// </summary>
    public static IReadOnlyList<string> Diff(string originalJson, string editedJson)
    {
        if (ParseObject(originalJson) is not { } original || ParseObject(editedJson) is not { } edited)
            return [];

        var lines = new List<string>();
        foreach (var p in original.EnumerateObject())
        {
            if (!edited.TryGetProperty(p.Name, out var now))
                lines.Add($"removed {p.Name}");
            else if (!JsonElement.DeepEquals(p.Value, now))
                lines.Add($"{p.Name}: {Show(p.Value)} → {Show(now)}");
        }
        foreach (var p in edited.EnumerateObject())
        {
            if (!original.TryGetProperty(p.Name, out _))
                lines.Add($"added {p.Name}: {Show(p.Value)}");
        }
        return lines;
    }

    /// <summary>A short, stable fingerprint of a JSON payload for the audit log (the payload itself isn't logged).</summary>
    public static string Fingerprint(string json) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..16];

    // ── JSON helpers ─────────────────────────────────────────────────────────

    private static JsonElement? ParseObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Compact(JsonElement element) => JsonSerializer.Serialize(element, CompactOptions);

    private static JsonElement? Property(JsonElement obj, string name)
    {
        foreach (var p in obj.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                return p.Value;
        return null;
    }

    private static string? Text(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? Int(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    private static double? Number(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    /// <summary>
    /// True when the form gives <paramref name="value"/> back unchanged. The form shows a number
    /// through <c>double</c> and writes it back as a long (integer) or double, so a value past
    /// double's precision (an ID above 2^53) would come back different, or fail the form's check.
    /// </summary>
    private static bool RoundTrips(JsonElement value, bool integer)
    {
        if (!value.TryGetDouble(out var shown) || !double.IsFinite(shown))
            return false;
        var text = shown.ToString(CultureInfo.InvariantCulture);
        JsonElement? written = integer
            ? long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole) ? JsonSerializer.SerializeToElement(whole) : null
            : double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? JsonSerializer.SerializeToElement(number) : null;
        return written is { } w && JsonElement.DeepEquals(w, value);
    }

    /// <summary>Whether <paramref name="text"/> passes the form's own check for <paramref name="format"/>.</summary>
    private static bool FitsFormat(string format, string text) => format switch
    {
        "email" => text.Contains('@') && !text.StartsWith('@') && !text.EndsWith('@'),
        "uri" => Uri.TryCreate(text, UriKind.Absolute, out _),
        "date" => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
        "date-time" => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
        _ => true,
    };

    /// <summary>The one declared type, ignoring a <c>"null"</c> alongside it; null when there isn't exactly one.</summary>
    private static string? SingleType(JsonElement definition)
    {
        if (!definition.TryGetProperty("type", out var type)) return null;
        if (type.ValueKind == JsonValueKind.String) return type.GetString();
        if (type.ValueKind != JsonValueKind.Array) return null;
        var types = type.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String)
            .Select(t => t.GetString()!).Where(t => t != "null").ToList();
        return types.Count == 1 ? types[0] : null;
    }

    /// <summary>The choices of a string <c>enum</c>, or null when the definition isn't one.</summary>
    private static List<string>? StringEnum(JsonElement definition)
    {
        if (definition.ValueKind != JsonValueKind.Object
            || !definition.TryGetProperty("enum", out var values) || values.ValueKind != JsonValueKind.Array)
            return null;
        if (SingleType(definition) is { } t && t != "string")
            return null;
        var list = values.EnumerateArray().ToList();
        return list.Count > 0 && list.All(v => v.ValueKind == JsonValueKind.String)
            ? list.Select(v => v.GetString()!).ToList()
            : null;
    }

    private static List<McpQuestionOption> Options(IEnumerable<string> values) =>
        [.. values.Select(v => new McpQuestionOption(v, Label(v) ?? v))];

    private static string? Label(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var flat = McpElicitationSchemaDescriber.Flatten(text);
        return PendingActionSummary.Truncate(flat, McpBridge.Handback.McpQuestionFormMapper.LabelMaxChars);
    }

    private static string Show(JsonElement value)
    {
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.GetRawText();
        return PendingActionSummary.Truncate(text.Replace("\r", " ").Replace("\n", " ").Trim(), DiffValueMaxChars);
    }
}
