namespace RockBot.UserProxy;

/// <summary>
/// Structured description of one tool call, carried on a progress <see cref="AgentReply.ToolCall"/>.
/// A call is reported twice under the same <see cref="ToolCallId"/>: once when it starts and once
/// when it finishes or fails. Modeled on AG-UI's <c>TOOL_CALL_*</c> events.
/// </summary>
public sealed record ToolCallInfo
{
    public required string ToolCallId { get; init; }
    public required string ToolCallName { get; init; }

    /// <summary>One of <see cref="ToolCallPhase"/>.</summary>
    public required string Phase { get; init; }

    /// <summary>A short, human-readable summary of the arguments.</summary>
    public string? ArgsSummary { get; init; }

    /// <summary>A short summary of the result, for <see cref="ToolCallPhase.Finished"/>.</summary>
    public string? Result { get; init; }

    /// <summary>How long the call took, for <see cref="ToolCallPhase.Finished"/> and <see cref="ToolCallPhase.Failed"/>.</summary>
    public long? DurationMs { get; init; }

    /// <summary>What went wrong, for <see cref="ToolCallPhase.Failed"/>.</summary>
    public string? Error { get; init; }

    /// <summary>
    /// The tool's own summary of its outcome (#686, #933), e.g. <c>6 of 7 wisps failed</c>, for
    /// <see cref="ToolCallPhase.Finished"/> and <see cref="ToolCallPhase.Failed"/>. A batch tool such
    /// as <c>spawn_wisps</c> finishes without error when some of its work failed, so this is where
    /// that shows. Null when the tool reported nothing, and from agents that predate it.
    /// </summary>
    public string? Detail { get; init; }

    /// <summary>
    /// The calls a batch tool such as <c>spawn_wisps</c> made on the agent's behalf (#686, #933), one
    /// line each, e.g. <c>calendar-mcp__create_event FAILED (wisp wisp-9eaa… step create)</c>: tool
    /// names, outcomes and where they ran, never their arguments or results. At most
    /// <see cref="MaxNestedCalls"/> lines, the last saying how many more there were. Null when there
    /// were none, and from agents that predate it.
    /// </summary>
    public IReadOnlyList<string>? NestedCalls { get; init; }

    /// <summary>
    /// How many calls the batch tool made in all, including any <see cref="NestedCalls"/> leaves out.
    /// Set with <see cref="NestedCalls"/>.
    /// </summary>
    public int? NestedCallCount { get; init; }

    /// <summary>How many of those calls failed. Set with <see cref="NestedCalls"/>.</summary>
    public int? NestedFailedCount { get; init; }

    /// <summary>At most this many <see cref="NestedCalls"/> lines go out with one call.</summary>
    public const int MaxNestedCalls = 50;
}

/// <summary>Phases a <see cref="ToolCallInfo"/> reports.</summary>
public static class ToolCallPhase
{
    public const string Started = "started";
    public const string Finished = "finished";
    public const string Failed = "failed";
}
