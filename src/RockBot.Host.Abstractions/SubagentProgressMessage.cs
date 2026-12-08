using System.ComponentModel;
using System.Text.Json.Serialization;

namespace RockBot.Host;

/// <summary>
/// Published by a running subagent to report progress back to the primary session.
/// </summary>
public sealed record SubagentProgressMessage
{
    /// <summary>The subagent's or worker's run id (#920).</summary>
    public string RunId { get; init; } = string.Empty;

    /// <summary>
    /// Old wire name of <see cref="RunId"/> (#920). Still written and read for one release so an
    /// older sender or receiver on the bus keeps working; use <see cref="RunId"/>.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [JsonPropertyName("taskId")]
    public string? TaskId
    {
        get => RunId;
        init { if (!string.IsNullOrEmpty(value) && string.IsNullOrEmpty(RunId)) RunId = value; }
    }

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
