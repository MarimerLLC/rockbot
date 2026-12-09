namespace RockBot.UserProxy;

/// <summary>
/// Which part of the agent produced an <see cref="AgentReply"/> or event, so a frontend doesn't
/// have to guess from agent-name prefixes or session ids.
/// </summary>
public sealed record ReplySource
{
    /// <summary>One of <see cref="ReplySourceKind"/>.</summary>
    public required string Kind { get; init; }

    /// <summary>
    /// The run id: a subagent's or worker's (#920), or the wisp id for <see cref="ReplySourceKind.Wisp"/> (#933).
    /// </summary>
    public string? RunId { get; init; }

    public static ReplySource Primary { get; } = new() { Kind = ReplySourceKind.Primary };
    public static ReplySource A2A { get; } = new() { Kind = ReplySourceKind.A2A };
    public static ReplySource Scheduled { get; } = new() { Kind = ReplySourceKind.Scheduled };
    public static ReplySource Bridge { get; } = new() { Kind = ReplySourceKind.Bridge };
    public static ReplySource Subagent(string runId) => new() { Kind = ReplySourceKind.Subagent, RunId = runId };
    public static ReplySource Worker(string runId) => new() { Kind = ReplySourceKind.Worker, RunId = runId };

    /// <summary>A running wisp (#933). Its run id is the wisp id, which already reads <c>wisp-…</c>.</summary>
    public static ReplySource Wisp(string wispId) => new() { Kind = ReplySourceKind.Wisp, RunId = wispId };
}

/// <summary>Kinds a <see cref="ReplySource"/> names.</summary>
public static class ReplySourceKind
{
    /// <summary>The agent's own turn for the user.</summary>
    public const string Primary = "primary";
    public const string Subagent = "subagent";
    public const string Worker = "worker";

    /// <summary>A remote agent reached over A2A, or an inbound notification.</summary>
    public const string A2A = "a2a";

    /// <summary>A schedule or a background system job.</summary>
    public const string Scheduled = "scheduled";

    /// <summary>A wisp: a deterministic pipeline the agent started (#933).</summary>
    public const string Wisp = "wisp";

    /// <summary>The MCP bridge (forms, restart notices).</summary>
    public const string Bridge = "bridge";
}
