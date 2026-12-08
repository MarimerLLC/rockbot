using System.Globalization;
using System.Text.Json;

namespace RockBot.Host;

/// <summary>
/// Brings a tool call's arguments in line with the types its schema declares, where a string was
/// sent for a non-string parameter: <c>"false"</c> for a boolean, <c>"5"</c> for an integer, a JSON
/// array or object sent as a string. A model does this when it calls a tool before it has seen the
/// tool's schema: a deferred tool called by name, before its family joins the list (#670), or a
/// typed MCP tool from a skill or memory. On 2026-12-08 every <c>edit_memory</c> call of such a batch
/// failed to bind <c>replace_all: "false"</c> and the model saw only "Function failed."
/// <para>
/// Only a string whose parameter does not accept strings is touched, and only when it parses as one
/// of the declared types; anything else is left for the tool to judge. The executor-level unwrapping
/// of stringified arrays (#782, <c>ToolArgumentJson.UnwrapStringified</c>) still covers calls that
/// never pass through here.
/// </para>
/// </summary>
public static class ToolArgumentCoercion
{
    private static readonly string[] BranchKeywords = ["anyOf", "oneOf"];

    /// <summary>
    /// Replaces, in <paramref name="arguments"/>, each string value whose parameter in
    /// <paramref name="schema"/> takes no string with the typed value it parses as. Returns the names
    /// of the arguments changed (empty when none).
    /// </summary>
    public static IReadOnlyList<string> Coerce(IDictionary<string, object?>? arguments, JsonElement schema)
    {
        if (arguments is not { Count: > 0 }
            || schema.ValueKind != JsonValueKind.Object
            || !schema.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object)
            return [];

        List<string>? changed = null;
        foreach (var (name, value) in arguments.ToList())
        {
            if (AsString(value) is not { } text
                || !properties.TryGetProperty(name, out var parameter)
                || DeclaredTypes(parameter) is not { Count: > 0 } types
                || types.Contains("string"))
                continue;

            if (TryConvert(text, types) is { } converted)
            {
                arguments[name] = converted;
                (changed ??= []).Add(name);
            }
        }
        return changed ?? (IReadOnlyList<string>)[];
    }

    private static string? AsString(object? value) => value switch
    {
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
        _ => null,
    };

    /// <summary>The JSON types a parameter schema allows: its <c>type</c>, or those of its <c>anyOf</c>/<c>oneOf</c> branches.</summary>
    private static HashSet<string> DeclaredTypes(JsonElement parameter)
    {
        var types = new HashSet<string>(StringComparer.Ordinal);
        if (parameter.ValueKind != JsonValueKind.Object)
            return types;

        if (parameter.TryGetProperty("type", out var type))
        {
            if (type.ValueKind == JsonValueKind.String)
                types.Add(type.GetString()!);
            else if (type.ValueKind == JsonValueKind.Array)
                foreach (var t in type.EnumerateArray())
                    if (t.ValueKind == JsonValueKind.String)
                        types.Add(t.GetString()!);
        }

        foreach (var keyword in BranchKeywords)
        {
            if (parameter.TryGetProperty(keyword, out var branches) && branches.ValueKind == JsonValueKind.Array)
                foreach (var branch in branches.EnumerateArray())
                    types.UnionWith(DeclaredTypes(branch));
        }
        return types;
    }

    private static JsonElement? TryConvert(string text, HashSet<string> types)
    {
        var trimmed = text.Trim();

        if (types.Contains("boolean") && bool.TryParse(trimmed, out var b))
            return JsonSerializer.SerializeToElement(b);
        if (types.Contains("integer")
            && long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
            return JsonSerializer.SerializeToElement(l);
        if (types.Contains("number")
            && double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            && double.IsFinite(d))
            return JsonSerializer.SerializeToElement(d);

        if ((types.Contains("array") && trimmed.StartsWith('['))
            || (types.Contains("object") && trimmed.StartsWith('{')))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var kind = doc.RootElement.ValueKind;
                if ((kind == JsonValueKind.Array && types.Contains("array"))
                    || (kind == JsonValueKind.Object && types.Contains("object")))
                    return doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                // Not JSON after all: leave it for the tool to judge.
            }
        }
        return null;
    }
}
