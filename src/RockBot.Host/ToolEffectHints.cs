namespace RockBot.Host;

/// <summary>What a tool's own declaration says it does to the world (#872).</summary>
public enum ToolEffect
{
    /// <summary>It only reads: nothing outside the agent changes.</summary>
    ReadOnly,

    /// <summary>It changes something, additively (MCP <c>destructiveHint: false</c>).</summary>
    Writes,

    /// <summary>It changes something and may destroy or overwrite (MCP's default for a non-read-only tool).</summary>
    Destructive,
}

/// <summary>
/// The side effects a tool declares for itself, where it declares any (#872): an MCP server's
/// <c>readOnlyHint</c> / <c>destructiveHint</c> annotations. The consequential-action gate
/// (<see cref="ConsequentialActionGate"/>) prefers an explicit declaration to its verb heuristic
/// (<see cref="ToolSideEffects"/>), in both directions.
/// </summary>
public interface IToolEffectHints
{
    /// <summary>
    /// The declared effect of a call to <paramref name="toolName"/> with <paramref name="arguments"/>
    /// (a <c>key=value</c> summary or JSON; <c>mcp_invoke_tool</c> names its target in them), or
    /// null when the tool declared nothing explicit and the heuristic applies.
    /// </summary>
    ToolEffect? Lookup(string toolName, string? arguments);
}
