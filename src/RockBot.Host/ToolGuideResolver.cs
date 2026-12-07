using System.Text.Json;
using RockBot.Tools;

namespace RockBot.Host;

/// <summary>
/// Maps a tool call to the guide skills that cover it (#910), so the skills a guide requires can
/// be loaded the first time a run does that kind of work:
/// <list type="bullet">
///   <item>an MCP call (<c>mcp_invoke_tool</c>, <c>mcp_get_service_details</c>, the other
///   <c>mcp_*</c> server tools, or a typed <c>{server}__{tool}</c> wrapper) → <c>mcp/{server}</c>
///   (and its <c>mcp/{server}/*</c> sub-skills, found by the caller) plus the <c>mcp</c> guide;</item>
///   <item><c>get_skill(name)</c> / <c>get_tool_guide(name)</c> → that skill, so a skill loaded on
///   purpose brings its requirements too;</item>
///   <item>any other tool → the code-owned guide whose <see cref="IToolSkillProvider.ToolNames"/>
///   lists it.</item>
/// </list>
/// Guide names are returned whether or not a skill of that name is stored.
/// </summary>
internal sealed class ToolGuideResolver
{
    /// <summary>The MCP gateway tools that work against one named server.</summary>
    private static readonly HashSet<string> McpServerTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "mcp_invoke_tool", "mcp_get_service_details", "mcp_get_prompt",
        "mcp_list_resources", "mcp_read_resource",
    };

    /// <summary>The code-owned guide covering the MCP gateway as a whole.</summary>
    internal const string McpGuideName = "mcp";

    private const string TypedToolSeparator = "__";

    private readonly Dictionary<string, string> _exact = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Prefix, string Guide)> _prefixes = [];

    /// <summary>A resolver with no non-MCP tool groups.</summary>
    public static readonly ToolGuideResolver McpOnly = new([]);

    public ToolGuideResolver(IEnumerable<IToolSkillProvider> providers)
    {
        foreach (var provider in providers)
        {
            foreach (var entry in provider.ToolNames)
            {
                if (string.IsNullOrWhiteSpace(entry))
                    continue;
                if (entry.EndsWith('*'))
                    _prefixes.Add((entry[..^1], provider.Name));
                else
                    _exact.TryAdd(entry, provider.Name);
            }
        }
        // Longest prefix first, so a narrower group wins over a broader one.
        _prefixes.Sort((a, b) => b.Prefix.Length.CompareTo(a.Prefix.Length));
    }

    /// <summary>A call's guides, from structured arguments (the native tool loop).</summary>
    public Resolved Resolve(string toolName, IEnumerable<KeyValuePair<string, object?>>? arguments) =>
        Resolve(toolName,
            key => StringArgument(arguments, key),
            key => StringArgument(arguments, key) ?? NestedArgument(arguments, key));

    /// <summary>A call's guides, from a <c>key=value</c> or JSON argument summary (nested calls).</summary>
    public Resolved Resolve(string toolName, string? argumentsText) =>
        Resolve(toolName, key => TextArgument(argumentsText, key), key => TextArgument(argumentsText, key));

    /// <summary>
    /// The guides for one call. <see cref="Resolved.McpServer"/> is set for an MCP call, so the
    /// caller can add the server's <c>mcp/{server}/*</c> sub-skills.
    /// </summary>
    public sealed record Resolved(IReadOnlyList<string> Guides, string? McpServer)
    {
        public static readonly Resolved None = new([], null);
    }

    /// <param name="argument">A top-level argument of the call.</param>
    /// <param name="anyArgument">
    /// An argument at the top level or inside the call's <c>arguments</c> object, for the
    /// <c>serverName</c> an aggregator's <c>invoke_tool</c> takes.
    /// </param>
    private Resolved Resolve(string toolName, Func<string, string?> argument, Func<string, string?> anyArgument)
    {
        if (string.IsNullOrWhiteSpace(toolName))
            return Resolved.None;

        if (McpServerTools.Contains(toolName))
        {
            var server = argument("server_name") ?? argument("serverName");
            return string.IsNullOrWhiteSpace(server)
                ? Resolved.None
                : Mcp(server, Downstream(server, argument("tool_name") ?? argument("toolName"), anyArgument));
        }

        if (toolName.Equals("get_skill", StringComparison.OrdinalIgnoreCase)
            || toolName.Equals("get_tool_guide", StringComparison.OrdinalIgnoreCase))
        {
            var name = argument("name");
            return string.IsNullOrWhiteSpace(name) ? Resolved.None : new Resolved([name.Trim()], null);
        }

        var sep = toolName.IndexOf(TypedToolSeparator, StringComparison.Ordinal);
        if (sep > 0 && sep + TypedToolSeparator.Length < toolName.Length)
        {
            var server = toolName[..sep];
            return Mcp(server, Downstream(server, toolName[(sep + TypedToolSeparator.Length)..], anyArgument));
        }

        if (_exact.TryGetValue(toolName, out var guide))
            return new Resolved([guide], null);
        foreach (var (prefix, prefixGuide) in _prefixes)
        {
            if (toolName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return new Resolved([prefixGuide], null);
        }
        return Resolved.None;
    }

    /// <summary>
    /// The server behind an aggregator call, as <c>McpBridgeService.RoutedCallOf</c> unwraps it: the
    /// <c>serverName</c> argument of its <c>invoke_tool</c>, or the server part of a
    /// <c>{downstream}__{tool}</c> tool name. Null for a server that isn't an aggregator.
    /// </summary>
    private static string? Downstream(string server, string? innerTool, Func<string, string?> anyArgument)
    {
        if (!server.Contains("aggregator", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(innerTool))
            return null;

        var downstream = innerTool.Equals("invoke_tool", StringComparison.OrdinalIgnoreCase)
            ? anyArgument("serverName") ?? anyArgument("server_name")
            : innerTool.IndexOf(TypedToolSeparator, StringComparison.Ordinal) is var sep and > 0
                ? innerTool[..sep]
                : null;
        return string.IsNullOrWhiteSpace(downstream)
               || downstream.Equals(server, StringComparison.OrdinalIgnoreCase)
            ? null
            : downstream;
    }

    /// <summary>
    /// The guides of an MCP call: the server's, the downstream server's behind an aggregator, and the
    /// <c>mcp</c> guide. Sub-skills are looked up for the server that does the work.
    /// </summary>
    private static Resolved Mcp(string server, string? downstream = null)
    {
        var name = server.Trim().ToLowerInvariant();
        if (downstream is null)
            return new Resolved([$"mcp/{name}", McpGuideName], name);

        var inner = downstream.Trim().ToLowerInvariant();
        return new Resolved([$"mcp/{name}", $"mcp/{inner}", McpGuideName], inner);
    }

    private static string? StringArgument(IEnumerable<KeyValuePair<string, object?>>? arguments, string key)
    {
        if (arguments is null)
            return null;
        foreach (var (k, value) in arguments)
        {
            if (!string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                continue;
            return value switch
            {
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
                null => null,
                _ => value.ToString(),
            };
        }
        return null;
    }

    /// <summary>A string property of the call's <c>arguments</c> object (JSON or a dictionary).</summary>
    private static string? NestedArgument(IEnumerable<KeyValuePair<string, object?>>? arguments, string key)
    {
        var inner = arguments?.FirstOrDefault(a => string.Equals(a.Key, "arguments", StringComparison.OrdinalIgnoreCase)).Value;
        switch (inner)
        {
            case IEnumerable<KeyValuePair<string, object?>> dictionary:
                return StringArgument(dictionary, key);
            case JsonElement { ValueKind: JsonValueKind.Object } element:
                foreach (var property in element.EnumerateObject())
                {
                    if (string.Equals(property.Name, key, StringComparison.OrdinalIgnoreCase)
                        && property.Value.ValueKind == JsonValueKind.String)
                        return property.Value.GetString();
                }
                return null;
            case JsonElement { ValueKind: JsonValueKind.String } text:
                return TextArgument(text.GetString(), key);
            case string text:
                return TextArgument(text, key);
            default:
                return null;
        }
    }

    private static string? TextArgument(string? text, string key)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        var match = System.Text.RegularExpressions.Regex.Match(
            text,
            "(?<![A-Za-z0-9_])\"?" + System.Text.RegularExpressions.Regex.Escape(key) +
            "\"?\\s*[:=]\\s*\"?(?<v>[A-Za-z0-9_./\\-]+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        return match.Success ? match.Groups["v"].Value : null;
    }
}
