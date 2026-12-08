namespace RockBot.Host;

/// <summary>
/// Published by a running subagent to report progress back to the primary session.
/// </summary>
public sealed record SubagentProgressMessage
{
    /// <summary>The subagent's or worker's run id (#920).</summary>
    public string RunId { get; init; } = string.Empty;

    public required string SubagentSessionId { get; init; }
    public required string PrimarySessionId { get; init; }
    public required string Message { get; init; }
    public required DateTimeOffset Timestamp { get; init; }

    /// <summary>
    /// <c>subagent</c> or <c>worker</c> (#795). Null from older senders, which were subagents or
    /// workers mislabelled as subagents.
    /// </summary>
    public string? Kind { get; init; }
}
