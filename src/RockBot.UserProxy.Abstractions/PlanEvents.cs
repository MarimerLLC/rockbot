namespace RockBot.UserProxy;

/// <summary>
/// The whole plan of a run, sent when the agent sets (or replaces) it. Modeled on AG-UI's
/// <c>STATE_SNAPSHOT</c>. The primary turn's plan goes to the turn's <c>ReplyTo</c> topic; a
/// subagent's is broadcast on <see cref="UserProxyTopics.UserEvent"/>.
/// </summary>
public sealed record PlanSnapshot
{
    public required string ThreadId { get; init; }

    /// <summary>The primary turn's correlation id, when the plan belongs to one.</summary>
    public string? RunId { get; init; }

    /// <summary>Whose plan it is: the primary turn, or a subagent (with its run id).</summary>
    public required ReplySource Source { get; init; }

    public required IReadOnlyList<PlanItem> Items { get; init; }
}

/// <summary>One step of a plan changed. Modeled on AG-UI's <c>STATE_DELTA</c>.</summary>
public sealed record PlanDelta
{
    public required string ThreadId { get; init; }
    public string? RunId { get; init; }
    public required ReplySource Source { get; init; }
    public required PlanItem Item { get; init; }
}

/// <summary>One step of an agent's plan.</summary>
public sealed record PlanItem
{
    public required string Id { get; init; }
    public required string Description { get; init; }

    /// <summary><c>pending</c>, <c>in_progress</c> or <c>completed</c>.</summary>
    public required string Status { get; init; }
}

/// <summary>
/// The bus message types plan events travel under (<c>MessageEnvelope.MessageType</c>). Until
/// #921 the records were <c>TaskListSnapshot</c> / <c>TaskListDelta</c>, and envelopes carry the
/// type's full name, so an agent and a proxy that deploy separately must agree on it. For one
/// release the agent keeps publishing under the legacy names and the proxy accepts both; the
/// follow-up switches the agent to the new names once every proxy accepts them, then drops the
/// legacy names here.
/// </summary>
public static class PlanEventTypes
{
    /// <summary>The message type of a <see cref="PlanSnapshot"/> under its own name.</summary>
    public static readonly string Snapshot = typeof(PlanSnapshot).FullName!;

    /// <summary>The message type of a <see cref="PlanDelta"/> under its own name.</summary>
    public static readonly string Delta = typeof(PlanDelta).FullName!;

    /// <summary>The message type a <see cref="PlanSnapshot"/> went out under before #921.</summary>
    public const string LegacySnapshot = "RockBot.UserProxy.TaskListSnapshot";

    /// <summary>The message type a <see cref="PlanDelta"/> went out under before #921.</summary>
    public const string LegacyDelta = "RockBot.UserProxy.TaskListDelta";

    /// <summary>Whether <paramref name="messageType"/> is a plan snapshot, under either name.</summary>
    public static bool IsSnapshot(string? messageType) =>
        messageType == Snapshot || messageType == LegacySnapshot;

    /// <summary>Whether <paramref name="messageType"/> is a plan delta, under either name.</summary>
    public static bool IsDelta(string? messageType) =>
        messageType == Delta || messageType == LegacyDelta;
}
