using System.Text;
using System.Text.Json;

namespace RockBot.Tools.Mcp;

/// <summary>
/// A short description of what a tool returns, built from its MCP <c>outputSchema</c> (#876) and
/// added to its typed tool description, so the model can plan around fields before calling it. The
/// full schema would cost too much on every turn the tool is offered (SocialAgent's run to 275–956
/// characters each), so this keeps property names, their types and up to
/// <see cref="MaxDepth"/> levels of nesting, e.g.
/// <c>Returns JSON: {summary: {totalPosts: integer, topEngagers: [{handle: string}]}, notice: string}</c>.
/// <para>
/// The result never exceeds <see cref="MaxChars"/>. When the richest form is too long, detail
/// goes in this order: leaf types below the top level, then a level of nesting, until only the top
/// level is left; then the top-level list is cut and ends <c>…+N more</c>. A schema that says
/// nothing useful (not JSON, no properties) gives null, and the description stays as it was.
/// </para>
/// </summary>
internal static class McpOutputShape
{
    /// <summary>Most characters the description gains from one tool's output schema, prefix included.</summary>
    public const int MaxChars = 300;

    /// <summary>Most levels of nested objects shown.</summary>
    public const int MaxDepth = 3;

    public const string Prefix = "Returns JSON: ";

    // Richest first: (levels of objects expanded, types shown on leaves below the top level).
    private static readonly (int Depth, bool LeafTypes)[] Details =
    [
        (3, true), (3, false), (2, true), (2, false), (1, true)
    ];

    public static string? Describe(string? outputSchema, int maxChars = MaxChars)
    {
        if (string.IsNullOrWhiteSpace(outputSchema))
            return null;

        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(outputSchema);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }

        if (root.ValueKind != JsonValueKind.Object || IsScalarResultWrapper(root))
            return null;

        var budget = maxChars - Prefix.Length;
        if (budget <= 0)
            return null;

        foreach (var (depth, leafTypes) in Details)
        {
            var text = new Renderer(root, depth, leafTypes).Render(root, 0);
            if (!IsComposite(text))
                return null;
            if (text.Length <= budget)
                return Prefix + text;
        }

        return new Renderer(root, 1, false).Truncated(budget) is { } cut ? Prefix + cut : null;
    }

    /// <summary>
    /// A schema whose only property is a scalar <c>result</c>: what the Python MCP SDK declares for
    /// a tool that returns a plain string or number (<c>{"result": string}</c>, seen on the OneDrive
    /// servers), and the .NET SDK's legacy-wire wrap of a scalar. It says no more than "returns
    /// text", and the result's text already carries the value (so its <c>structuredContent</c> is not
    /// shown either, #870), so it gets no shape.
    /// </summary>
    private static bool IsScalarResultWrapper(JsonElement root)
    {
        if (!root.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
            return false;

        using var members = properties.EnumerateObject();
        if (!members.MoveNext() || members.Current.Name != "result")
            return false;
        var result = members.Current.Value;
        if (members.MoveNext() || result.ValueKind != JsonValueKind.Object)
            return false;

        return TypesOf(result) is var types && types.All(t => t is "string" or "number" or "integer" or "boolean")
               && !result.TryGetProperty("$ref", out _)
               && !result.TryGetProperty("anyOf", out _)
               && !result.TryGetProperty("oneOf", out _);
    }

    private static bool IsComposite(string rendered) =>
        rendered.StartsWith('{') || rendered.StartsWith('[');

    private sealed class Renderer(JsonElement root, int depth, bool leafTypes)
    {
        public string Render(JsonElement schema, int level)
        {
            schema = Resolve(schema);
            if (schema.ValueKind != JsonValueKind.Object)
                return "any";

            // anyOf/oneOf: a nullable value is the one non-null alternative; anything else is "any".
            foreach (var keyword in (ReadOnlySpan<string>)["anyOf", "oneOf", "allOf"])
            {
                if (!schema.TryGetProperty(keyword, out var alternatives) || alternatives.ValueKind != JsonValueKind.Array)
                    continue;
                var nonNull = alternatives.EnumerateArray().Where(a => !IsNullOnly(a)).ToList();
                return nonNull.Count == 1 ? Render(nonNull[0], level) : "any";
            }

            var types = TypesOf(schema);
            if (types.Count != 1)
                return types.Count == 0 ? "any" : string.Join("|", types);

            switch (types[0])
            {
                case "object":
                    if (!schema.TryGetProperty("properties", out var properties)
                        || properties.ValueKind != JsonValueKind.Object
                        || !properties.EnumerateObject().Any())
                        return "object";
                    if (level >= depth)
                        return "object";
                    return "{" + string.Join(", ", properties.EnumerateObject().Select(p => Member(p, level + 1))) + "}";

                case "array":
                    // Arrays don't count as a level: [{...}] reads as one thing.
                    return schema.TryGetProperty("items", out var items)
                        ? "[" + Render(items, level) + "]"
                        : "array";

                default:
                    return types[0];
            }
        }

        /// <summary>
        /// The top level's property names only, cut to fit <paramref name="budget"/> with a
        /// <c>…+N more</c> ending. Handles an object root, or an array root of objects.
        /// </summary>
        public string? Truncated(int budget)
        {
            var schema = Resolve(root);
            var (open, close) = ("{", "}");
            if (TypesOf(schema) is ["array"] && schema.TryGetProperty("items", out var items))
            {
                schema = Resolve(items);
                (open, close) = ("[{", "}]");
            }

            if (!schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
                return null;

            var names = properties.EnumerateObject().Select(p => p.Name).ToList();
            var sb = new StringBuilder(open);
            for (var i = 0; i < names.Count; i++)
            {
                var rest = names.Count - i - 1;
                var piece = (i > 0 ? ", " : "") + names[i];
                var tail = rest > 0 ? $", …+{rest} more" : "";
                if (sb.Length + piece.Length + tail.Length + close.Length > budget)
                {
                    var more = $"{(i > 0 ? ", " : "")}…+{names.Count - i} more";
                    if (sb.Length + more.Length + close.Length > budget)
                        return null;
                    return sb.Append(more).Append(close).ToString();
                }
                sb.Append(piece);
            }
            return sb.Append(close).ToString();
        }

        private string Member(JsonProperty property, int level)
        {
            var rendered = Render(property.Value, level);
            // Below the top level, a plain leaf may drop its type to save room.
            return !leafTypes && level > 1 && !IsComposite(rendered)
                ? property.Name
                : $"{property.Name}: {rendered}";
        }

        /// <summary>Follows a local <c>$ref</c> (<c>#/$defs/...</c>), a few hops at most.</summary>
        private JsonElement Resolve(JsonElement schema)
        {
            for (var hops = 0; hops < 4; hops++)
            {
                if (schema.ValueKind != JsonValueKind.Object
                    || !schema.TryGetProperty("$ref", out var reference)
                    || reference.ValueKind != JsonValueKind.String)
                    return schema;

                var target = Pointer(reference.GetString()!);
                if (target is null)
                    return default;
                schema = target.Value;
            }
            return default;
        }

        private JsonElement? Pointer(string reference)
        {
            if (reference == "#")
                return root;
            if (!reference.StartsWith("#/", StringComparison.Ordinal))
                return null;

            var current = root;
            foreach (var raw in reference[2..].Split('/'))
            {
                var segment = Uri.UnescapeDataString(raw).Replace("~1", "/").Replace("~0", "~");
                if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
                    return null;
            }
            return current;
        }
    }

    /// <summary>The schema's types, <c>null</c> left out; inferred from its keywords when it has no <c>type</c>.</summary>
    private static List<string> TypesOf(JsonElement schema)
    {
        var types = new List<string>();
        if (schema.TryGetProperty("type", out var type))
        {
            if (type.ValueKind == JsonValueKind.String)
                types.Add(type.GetString()!);
            else if (type.ValueKind == JsonValueKind.Array)
                types.AddRange(type.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!));
            types.RemoveAll(t => t == "null");
            return types;
        }

        if (schema.TryGetProperty("properties", out _))
            types.Add("object");
        else if (schema.TryGetProperty("items", out _))
            types.Add("array");
        else if (schema.TryGetProperty("enum", out var values) && values.ValueKind == JsonValueKind.Array
                 && values.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.String })
            types.Add("string");
        return types;
    }

    private static bool IsNullOnly(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Object
        && schema.TryGetProperty("type", out var type)
        && type.ValueKind == JsonValueKind.String
        && type.GetString() == "null";
}
