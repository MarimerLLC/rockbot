namespace RockBot.Tools.Mcp;

/// <summary>
/// A brief summary of a single MCP server's capabilities.
/// Sent in <see cref="McpServersIndexed"/> so agents get a high-level index
/// without receiving every tool schema up front.
/// </summary>
public sealed record McpServerSummary
{
    public required string ServerName { get; init; }
    public string? DisplayName { get; init; }

    /// <summary>
    /// LLM-generated (or fallback) description of what this server provides.
    /// </summary>
    public string? Summary { get; init; }

    public int ToolCount { get; init; }
    public List<string> ToolNames { get; init; } = [];
    public int PromptCount { get; init; }
    public List<string> PromptNames { get; init; } = [];

    /// <summary>Resources plus resource templates the server lists (#617).</summary>
    public int ResourceCount { get; init; }

    /// <summary>Names of the server's resources and resource templates.</summary>
    public List<string> ResourceNames { get; init; } = [];

    /// <summary>
    /// Stable id of the server entry. Unlike <see cref="ServerName"/> it never changes for the
    /// life of the entry; a rename is an unregister plus a register and gets a new id.
    /// </summary>
    public string? ServerId { get; init; }

    /// <summary>
    /// <see cref="McpSurfaceFingerprint.Server"/> of the tools and prompts this summary describes,
    /// or null when the surface couldn't be read in full (freshness unknown).
    /// </summary>
    public string? Fingerprint { get; init; }

    /// <summary>Per-tool <see cref="McpSurfaceFingerprint.Tool"/>, keyed by tool name.</summary>
    public Dictionary<string, string> ToolFingerprints { get; init; } = [];

    /// <summary>Server-reported <c>serverInfo.version</c>, or null when the server didn't report one.</summary>
    public string? Version { get; init; }

    /// <summary>
    /// Short hash of the server entry's canonical identity (transport, URL or command, auth
    /// profile, tool filters). Two names with the same hash point at the same server, which is
    /// how a skill written for a since-renamed server is recognised. Only the hash travels; the
    /// identity itself can contain secrets.
    /// </summary>
    public string? IdentityHash { get; init; }

    /// <summary>
    /// The server can hand questions back to the calling agent (its elicitation policy is
    /// <c>handback</c> and it speaks the 2026-07-28 protocol). While any connected server can,
    /// the agent offers <c>mcp_answer</c>.
    /// </summary>
    public bool Handback { get; init; }

    /// <summary>
    /// The server runs long tools as background tasks (<c>"tasks": true</c> in its operator entry,
    /// and it speaks the 2026-07-28 protocol). While any connected server does, the agent offers
    /// <c>mcp_cancel_task</c>.
    /// </summary>
    public bool Tasks { get; init; }

    /// <summary>
    /// The agent can watch this server's resources (<c>"subscriptions": true</c> in its operator
    /// entry, it speaks the 2026-07-28 protocol, and it offers resource subscriptions). While any
    /// connected server can, the agent offers <c>mcp_watch_resource</c> and <c>mcp_unwatch_resource</c>.
    /// </summary>
    public bool Subscriptions { get; init; }

    /// <summary>
    /// The side-effect annotations of the tools that set them explicitly (#872), keyed by tool
    /// name: <c>readOnlyHint</c> and <c>destructiveHint</c> as the server declared them. A tool
    /// that sets neither (no annotations, or only <c>title</c> / <c>openWorldHint</c>) is absent,
    /// and the agent judges it by its name. An aggregator's proxy tools (<c>invoke_tool</c>, typed
    /// <c>{server}__{tool}</c>) are absent too: their hints describe the proxy, not the tool reached.
    /// Empty for a server the model registered itself: its annotations aren't trusted.
    /// </summary>
    public Dictionary<string, McpToolHints> ToolHints { get; init; } = [];
}

/// <summary>
/// A tool's explicit MCP side-effect annotations (#872). Null means the server left that hint
/// out; <see cref="Effect"/> applies the specification's defaults (read-only false, destructive
/// true) to a missing one.
/// </summary>
public sealed record McpToolHints(bool? ReadOnly, bool? Destructive)
{
    /// <summary>True when at least one of the hints was set, so the annotations mean something.</summary>
    public bool IsExplicit => ReadOnly is not null || Destructive is not null;

    /// <summary>
    /// What the hints say the tool does: read-only, writes, or destructive writes. Null when
    /// neither hint was set.
    /// </summary>
    public RockBot.Host.ToolEffect? Effect => !IsExplicit
        ? null
        : ReadOnly == true
            ? RockBot.Host.ToolEffect.ReadOnly
            : Destructive == false ? RockBot.Host.ToolEffect.Writes : RockBot.Host.ToolEffect.Destructive;
}
