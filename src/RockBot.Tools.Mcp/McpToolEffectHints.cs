using RockBot.Host;

namespace RockBot.Tools.Mcp;

/// <summary>
/// <see cref="IToolEffectHints"/> from the MCP servers' own tool annotations (#872), as the bridge
/// reported them in <see cref="McpServerSummary.ToolHints"/>. A typed <c>{server}__{tool}</c>
/// wrapper resolves through the wrapper catalog (or, when the catalog doesn't hold it, by matching
/// the indexed servers' typed names); <c>mcp_invoke_tool</c> resolves from its <c>server_name</c> and
/// <c>tool_name</c> arguments. Anything that doesn't resolve, or a tool with no explicit hint,
/// gives null, and the gate's name heuristic decides.
/// </summary>
public sealed class McpToolEffectHints(McpServerIndex index, McpWrapperCatalog? catalog = null) : IToolEffectHints
{
    /// <inheritdoc />
    public ToolEffect? Lookup(string toolName, string? arguments) =>
        Resolve(toolName, arguments) is { } target ? HintFor(index.TryGet(target.Server), target.Tool) : null;

    /// <inheritdoc />
    public (string Server, string Tool)? Resolve(string toolName, string? arguments)
    {
        if (string.IsNullOrWhiteSpace(toolName))
            return null;

        if (string.Equals(toolName, ToolSideEffects.McpInvokeToolName, StringComparison.OrdinalIgnoreCase))
        {
            if (!ToolSideEffects.TryParseMcpInvokeTarget(arguments, out var server, out var tool))
                return null;

            // The index's own spelling, when it knows the server and tool; otherwise as written.
            var summary = index.TryGet(server);
            var known = summary?.ToolNames.FirstOrDefault(n => string.Equals(n, tool, StringComparison.Ordinal))
                        ?? summary?.ToolNames.FirstOrDefault(n => string.Equals(n, tool, StringComparison.OrdinalIgnoreCase));
            return (summary?.ServerName ?? server, known ?? tool);
        }

        if (!toolName.Contains("__", StringComparison.Ordinal))
            return null;

        if (catalog is not null && catalog.TryGet(toolName, out var wrapper))
            return (wrapper.ServerName, wrapper.ToolName);

        // Not in the catalog (wrappers not indexed in this host): match the typed name the
        // catalog would have given each indexed tool.
        foreach (var summary in index.Snapshot())
        {
            foreach (var name in summary.ToolNames)
            {
                if (string.Equals(McpWrapperNaming.For(summary.ServerName, name), toolName, StringComparison.Ordinal))
                    return (summary.ServerName, name);
            }
        }

        return null;
    }

    private static ToolEffect? HintFor(McpServerSummary? summary, string tool)
    {
        if (summary is null || summary.ToolHints.Count == 0)
            return null;

        if (summary.ToolHints.TryGetValue(tool, out var exact))
            return exact.Effect;

        // A model that writes the tool name in another case still reaches the same tool.
        foreach (var (name, hints) in summary.ToolHints)
        {
            if (string.Equals(name, tool, StringComparison.OrdinalIgnoreCase))
                return hints.Effect;
        }

        return null;
    }
}
