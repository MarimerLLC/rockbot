namespace RockBot.A2A;

/// <summary>The kind of A2A reply that arrived late and is being folded back.</summary>
public enum NotificationKind
{
    Result,
    Status,
    Error,
    InputRequired
}

/// <summary>
/// Published when an A2A reply arrives for a subagent that has already exited. Rather than
/// dropping the reply, the receive-side handler stashes its payload to the primary session's
/// working memory and emits this message so the <c>LateA2ANotificationHandler</c> can fold it
/// into a fresh primary-agent turn.
/// </summary>
/// <remarks>
/// Going through the bus (rather than synthesizing inline in the A2A handler) lets multiple
/// late arrivals serialize into separate primary turns without colliding with an in-progress
/// turn, and lets the original A2A handler return promptly.
/// </remarks>
public sealed record LateA2ANotificationMessage(
    string PrimarySessionId,
    string SubagentRunId,
    string SubagentName,
    string PeerAgent,
    NotificationKind Kind,
    string WorkingMemoryKey,
    string? RunOrigin = null,
    string? UserAskedFor = null,
    string? Instructions = null,
    bool ExcludeFromLearning = false)
{
    // RunOrigin / UserAskedFor: the consequential-action scope (#685) of the run whose work this
    // is, as ActionGateScope.LogName and CompletionEvalTriggers.LogName write them. The folding
    // turn runs under it. Null when unknown (A2A late replies don't carry it yet).
    //
    // Instructions: text the sender wrote for the folding turn, appended to it as is. A watched
    // resource's change carries the user's instructions for the watch here (#855), so they reach
    // the primary agent as they would have reached the subagent.
    //
    // ExcludeFromLearning: the folding turn and its reply stay out of what the dream learns from,
    // as every watch turn does (#853).

    /// <summary>
    /// Old wire name of <see cref="SubagentRunId"/> (#920). Still written and read for one release
    /// so an older sender or receiver on the bus keeps working; use <see cref="SubagentRunId"/>.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    [System.Text.Json.Serialization.JsonPropertyName("subagentTaskId")]
    public string? SubagentTaskId
    {
        get => SubagentRunId;
        init { if (!string.IsNullOrEmpty(value) && string.IsNullOrEmpty(SubagentRunId)) SubagentRunId = value; }
    }

    /// <summary>
    /// Prefix of <see cref="PeerAgent"/> when the late reply is a background MCP task's, not an A2A
    /// peer's: <c>mcp:{server}</c>.
    /// </summary>
    public const string McpPeerPrefix = "mcp:";
}
