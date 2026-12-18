using System.Text.Json;
using System.Text.Json.Nodes;

namespace RockBot.Bridge.Approvals;

/// <summary>
/// The user's changes to a waiting call's arguments (#975): top-level keys to set, null to remove.
/// Keys the user leaves out keep the agent's values, hidden ones included, so an edit never has to
/// send back a secret it was shown as <c>[hidden]</c>. The result is checked against the tool's input schema.
/// </summary>
internal static class ApprovalEdits
{
    /// <summary>The agent's arguments with <paramref name="changes"/> applied, or why they can't be.</summary>
    public static (string? Json, string? Problem) Apply(string argumentsJson, JsonElement changes, JsonElement? schema)
    {
        if (changes.ValueKind != JsonValueKind.Object)
            return (null, "arguments must be a JSON object of the arguments to change (null removes one).");
        var edited = JsonNode.Parse(argumentsJson)!.AsObject();
        foreach (var change in changes.EnumerateObject())
        {
            if (change.Value.ValueKind == JsonValueKind.Null)
                edited.Remove(change.Name);
            else
                edited[change.Name] = JsonNode.Parse(change.Value.GetRawText());
        }
        var json = edited.ToJsonString();
        if (schema is null)
            return (null, "the tool's input schema isn't known right now (its server isn't connected), so the changed arguments can't be checked.");
        var problems = new List<string>();
        Check(schema.Value, JsonDocument.Parse(json).RootElement, "arguments", problems);
        return problems.Count == 0 ? (json, null) : (null, "the changed arguments don't fit the tool's input schema: " + string.Join("; ", problems.Take(5)) + ".");
    }

    /// <summary>A subset of JSON Schema: type, enum, required, properties, additionalProperties false and items.</summary>
    internal static void Check(JsonElement schema, JsonElement value, string path, List<string> problems)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return;
        if (schema.TryGetProperty("type", out var type))
        {
            var types = type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Select(t => t.GetString()).ToList() : [type.GetString()];
            if (!types.Any(t => Is(value, t)))
            {
                problems.Add($"{path} must be {string.Join(" or ", types)}");
                return;
            }
        }
        if (schema.TryGetProperty("enum", out var options) && options.ValueKind == JsonValueKind.Array
            && !options.EnumerateArray().Any(o => JsonElement.DeepEquals(o, value)))
        {
            problems.Add($"{path} must be one of {options.GetRawText()}");
        }
        if (value.ValueKind == JsonValueKind.Object)
        {
            if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
            {
                foreach (var name in required.EnumerateArray().Select(r => r.GetString()!).Where(n => !value.TryGetProperty(n, out _)))
                    problems.Add($"{path}.{name} is required");
            }
            var properties = schema.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
            var closed = schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.False;
            foreach (var property in value.EnumerateObject())
            {
                if (properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty(property.Name, out var inner))
                    Check(inner, property.Value, $"{path}.{property.Name}", problems);
                else if (closed)
                    problems.Add($"{path}.{property.Name} is not an argument of the tool");
            }
        }
        if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items))
        {
            var i = 0;
            foreach (var item in value.EnumerateArray())
                Check(items, item, $"{path}[{i++}]", problems);
        }
    }

    private static bool Is(JsonElement value, string? type) => type switch
    {
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "string" => value.ValueKind == JsonValueKind.String,
        "number" => value.ValueKind == JsonValueKind.Number,
        "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var d) && d == decimal.Truncate(d),
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => value.ValueKind == JsonValueKind.Null,
        _ => true,
    };

    /// <summary>What the user changed, for the session's event: each changed key, old → new, secret-looking ones hidden.</summary>
    public static string Describe(string originalJson, string editedJson)
    {
        var before = JsonNode.Parse(originalJson)!.AsObject();
        var after = JsonNode.Parse(editedJson)!.AsObject();
        var lines = new List<string>();
        foreach (var key in before.Select(p => p.Key).Union(after.Select(p => p.Key)).Order(StringComparer.Ordinal))
        {
            var (old, now) = (before[key]?.ToJsonString(), after[key]?.ToJsonString());
            if (old == now && before.ContainsKey(key) == after.ContainsKey(key))
                continue;
            var hidden = ApprovalGate.Redact(new Dictionary<string, object?> { [key] = "" })[key] is "[hidden]";
            lines.Add(hidden ? $"- {key}: changed (hidden)"
                : !after.ContainsKey(key) ? $"- {key}: {Cut(old)} → removed"
                : !before.ContainsKey(key) ? $"- {key}: added {Cut(now)}"
                : $"- {key}: {Cut(old)} → {Cut(now)}");
        }
        return lines.Count == 0 ? "(no change)" : string.Join("\n", lines);
    }

    private static string Cut(string? json) => json is null ? "null" : json.Length > 300 ? json[..300] + "…" : json;
}
