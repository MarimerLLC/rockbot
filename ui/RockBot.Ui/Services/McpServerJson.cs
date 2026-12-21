using System.Text.Json;
using System.Text.Json.Nodes;

namespace RockBot.Ui.Services;

/// <summary>What the MCP editor's JSON box refused: the message is what the editor shows.</summary>
public sealed class McpServerJsonException(string message) : Exception(message);

/// <summary>
/// What the MCP editor's JSON box accepts, turned into the settings the bridge stores: the
/// bridge's own shape passes through (PascalCase property names, as bridge.json writes them), and
/// a standard <c>mcpServers</c> entry — lower-case <c>url</c>, <c>type</c> and <c>headers</c>,
/// alone or inside a whole <c>{"mcpServers": {"name": {...}}}</c> document — is converted to it.
/// A stdio server is refused: the bridge connects over HTTP.
/// </summary>
public static class McpServerJson
{
    /// <summary>What a stdio server is refused with.</summary>
    public const string StdioRefusal = "stdio servers aren't supported; the bridge connects over HTTP";

    /// <summary>What the JSON box gave: the server's name when the JSON carried one (a whole
    /// mcpServers document does), and the settings in the shape the bridge stores.</summary>
    public sealed record Result(string? Name, JsonObject Settings);

    /// <summary>Turns what was typed into the settings to send. Throws
    /// <see cref="McpServerJsonException"/> with the message to show when the JSON is not
    /// something the bridge can be given.</summary>
    public static Result Parse(string json)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            throw new McpServerJsonException("that is not valid JSON");
        }
        if (root is not JsonObject document)
            throw new McpServerJsonException("the JSON must be an object of settings");

        // A whole mcpServers document with one entry: the entry is the settings, its key the name.
        if (document.TryGetPropertyValue("mcpServers", out var serversNode))
        {
            if (serversNode is not JsonObject servers)
                throw new McpServerJsonException("the \"mcpServers\" value must be an object of server entries");
            if (servers.Count == 0)
                throw new McpServerJsonException("the \"mcpServers\" document carries no server");
            if (servers.Count > 1)
                throw new McpServerJsonException($"the \"mcpServers\" document carries {servers.Count} servers; the editor takes one");
            var (name, entryNode) = servers.Single();
            if (entryNode is not JsonObject entry)
                throw new McpServerJsonException($"the server '{name}' must be an object of settings");
            return new Result(name, ToBridgeSettings(entry));
        }

        return new Result(null, ToBridgeSettings(document));
    }

    /// <summary>One entry as the bridge stores it. A standard mcpServers entry's lower-case
    /// <c>url</c>, <c>type</c> and <c>headers</c> become <c>Url</c>, <c>TransportMode</c> and
    /// <c>Headers</c>, and the keys the editor doesn't know go along as they are; the bridge's own
    /// shape (no lower-case keys of those) passes through untouched.</summary>
    private static JsonObject ToBridgeSettings(JsonObject entry)
    {
        if (entry.ContainsKey("command") || string.Equals(TypeOf(entry), "stdio", StringComparison.OrdinalIgnoreCase))
            throw new McpServerJsonException(StdioRefusal);

        foreach (var (lower, upper) in new[] { ("url", "Url"), ("type", "TransportMode"), ("headers", "Headers") })
            if (entry.ContainsKey(lower) && entry.ContainsKey(upper))
                throw new McpServerJsonException($"the entry carries both '{lower}' and '{upper}'; give it one shape or the other");

        if (!entry.ContainsKey("url") && !entry.ContainsKey("type") && !entry.ContainsKey("headers"))
            return entry;

        var settings = new JsonObject();
        foreach (var (key, value) in entry)
        {
            switch (key)
            {
                case "url":
                    settings["Url"] = RequireString(value, "url");
                    break;
                case "type":
                    settings["TransportMode"] = TransportMode(RequireString(value, "type"));
                    break;
                case "headers":
                    settings["Headers"] = Headers(value);
                    break;
                default:
                    settings[key] = value?.DeepClone();
                    break;
            }
        }
        return settings;
    }

    private static string? TypeOf(JsonObject entry) =>
        entry["type"] is JsonValue { } value && value.TryGetValue(out string? type) ? type : null;

    /// <summary>The standard entry's transport becomes the bridge's: <c>http</c> is the
    /// streamable HTTP transport under another name.</summary>
    private static string TransportMode(string type) => type.ToLowerInvariant() switch
    {
        "http" or "streamable-http" => "streamable-http",
        "sse" => "sse",
        _ => throw new McpServerJsonException($"the type \"{type}\" is not supported; the values are \"http\", \"sse\" and \"streamable-http\""),
    };

    private static JsonObject Headers(JsonNode? node)
    {
        if (node is not JsonObject headers)
            throw new McpServerJsonException("the \"headers\" value must be an object of header names to values");
        var result = new JsonObject();
        foreach (var (name, value) in headers)
            result[name] = RequireString(value, $"the header '{name}'");
        return result;
    }

    private static string RequireString(JsonNode? node, string what) =>
        node is JsonValue { } value && value.TryGetValue(out string? text)
            ? text
            : throw new McpServerJsonException($"{what} must be a string");
}