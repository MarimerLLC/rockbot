namespace RockBot.UserProxy;

// Pending approvals (#871). When the consequential-action gate holds a tool call back — the user's
// message didn't ask for the change, or an autonomy rule says ask — the agent stores the exact call
// and asks the user. A PendingActionNotice is broadcast on user.response.{agent} when it is queued
// and every time its state changes; a user interface answers with a PendingActionDecision. On
// Approve the agent runs the stored call verbatim (no re-planning) and relays the result as a turn.

/// <summary>
/// A tool call waiting for the user's approval, or a change in its state, broadcast on
/// <see cref="UserProxyTopics.UserResponse"/> as its own message type to every connected frontend.
/// </summary>
public sealed record PendingActionNotice
{
    /// <summary>The approval id a <see cref="PendingActionDecision"/> names.</summary>
    public required string ActionId { get; init; }

    /// <summary>One of <see cref="PendingActionState"/>.</summary>
    public required string State { get; init; }

    /// <summary>The tool as shown to the user, e.g. <c>create_event (via mcp_invoke_tool)</c>.</summary>
    public required string ToolName { get; init; }

    /// <summary>The system the call changes (an MCP server name, or "the agent's scheduled tasks").</summary>
    public required string Target { get; init; }

    /// <summary>A one-line summary built from the stored arguments (never written by the model).</summary>
    public required string Summary { get; init; }

    /// <summary>The exact arguments that will run, as JSON (possibly truncated for display).</summary>
    public string? Arguments { get; init; }

    /// <summary>Why approval is needed: <c>not-asked</c> (the message didn't ask for it) or <c>rule</c>.</summary>
    public string? Reason { get; init; }

    /// <summary>The rule that required approval, when one did.</summary>
    public string? RuleId { get; init; }

    /// <summary>What started the run that made the call: <c>user-turn</c>, <c>scheduled</c>, <c>a2a</c>…</summary>
    public string? Origin { get; init; }

    /// <summary>
    /// The conversation the call came from, when it came from one. Null for scheduled, patrol and
    /// A2A runs: those approvals belong to no thread, and frontends show them wherever the user is.
    /// </summary>
    public string? SessionId { get; init; }

    /// <summary>When the call was queued.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>When it expires undecided.</summary>
    public DateTimeOffset ExpiresAt { get; init; }

    /// <summary>Who decided, once someone has.</summary>
    public string? DecidedBy { get; init; }

    /// <summary>The user's reason for a rejection, or why it failed or couldn't be decided.</summary>
    public string? Message { get; init; }

    /// <summary>The start of the tool's result, once an approved call has run.</summary>
    public string? ResultPreview { get; init; }

    /// <summary>
    /// The session whose decision this notice answers: an <see cref="PendingActionState.Unavailable"/>
    /// notice, or a pending one carrying <see cref="EditError"/>. Only that session's frontends act
    /// on it; to everyone else the action is unchanged (another tab may be showing it running, or
    /// it may still be open for its owner).
    /// </summary>
    public string? AnswersSession { get; init; }

    /// <summary>
    /// The part of the call the user may edit before approving (#879), as a JSON object, untruncated:
    /// the downstream tool's own arguments for a call through <c>mcp_invoke_tool</c> (its server and
    /// tool can't be changed), otherwise the call's whole arguments. Edits go back in
    /// <see cref="PendingActionDecision.ArgumentsJson"/> in this same shape. Null when the call
    /// can't be edited (too large to send, or not a JSON object), and once it is decided.
    /// </summary>
    public string? EditableArguments { get; init; }

    /// <summary>
    /// A form for <see cref="EditableArguments"/>, built from the tool's input schema when every
    /// argument is a plain value (text, number, yes/no, a choice). Null means edit the JSON instead.
    /// Field defaults are the call's current values.
    /// </summary>
    public IReadOnlyList<McpQuestionField>? EditFields { get; init; }

    /// <summary>
    /// Why an approval with edits was refused (#879): the edited arguments don't fit the tool. Sent
    /// on a pending notice addressed to the deciding session (<see cref="AnswersSession"/>); the
    /// action is still pending, so the card stays open with this error.
    /// </summary>
    public string? EditError { get; init; }

    /// <summary>What the user changed, once the call was approved with edits: <c>start: 12:00 → 12:30</c>.</summary>
    public string? EditSummary { get; init; }
}

/// <summary>States a <see cref="PendingActionNotice"/> reports.</summary>
public static class PendingActionState
{
    /// <summary>Waiting for the user.</summary>
    public const string Pending = "pending";

    /// <summary>The user approved it; the call is running.</summary>
    public const string Approved = "approved";

    /// <summary>The approved call ran.</summary>
    public const string Executed = "executed";

    /// <summary>The approved call ran and failed, or could no longer be run.</summary>
    public const string Failed = "failed";

    /// <summary>The user rejected it.</summary>
    public const string Rejected = "rejected";

    /// <summary>Nobody decided before it expired.</summary>
    public const string Expired = "expired";

    /// <summary>
    /// A decision named an action that is unknown, already settled, expired, or another
    /// conversation's. Meant for the deciding session only (<see cref="PendingActionNotice.AnswersSession"/>),
    /// so it can close a stale card.
    /// </summary>
    public const string Unavailable = "unavailable";

    /// <summary>True for every state except <see cref="Pending"/> and <see cref="Approved"/>.</summary>
    public static bool IsSettled(string? state) => state is not (Pending or Approved);
}

/// <summary>
/// The user's decision on a pending action, published to <see cref="UserProxyTopics.ActionDecision"/>
/// suffixed with the agent name. Fire-and-forget: the outcome arrives as a
/// <see cref="PendingActionNotice"/>, and an approved call's result as an <see cref="AgentReply"/>
/// with <see cref="AgentReply.FollowsActionId"/>.
/// </summary>
public sealed record PendingActionDecision
{
    public required string ActionId { get; init; }

    /// <summary>True to run the stored call; false to reject it.</summary>
    public required bool Approve { get; init; }

    /// <summary>The user's optional reason (for a rejection).</summary>
    public string? Reason { get; init; }

    /// <summary>
    /// Approve with edits (#879): the edited arguments, as a JSON object in the shape of
    /// <see cref="PendingActionNotice.EditableArguments"/>. Read only when <see cref="Approve"/> is
    /// true. The agent checks them against the tool's schema and runs them verbatim; the tool and
    /// its target can't be changed. Null approves the call as queued.
    /// </summary>
    public string? ArgumentsJson { get; init; }

    /// <summary>The session the decision was made in. An approval with no thread of its own reports there.</summary>
    public required string SessionId { get; init; }

    public required string UserId { get; init; }
}

/// <summary>
/// Asks the agent for its pending actions, published to <see cref="UserProxyTopics.ActionDecision"/>
/// with a reply-to; answered by <see cref="PendingActionListResponse"/>. A frontend seeds its list
/// with it on connect; notices keep it current afterwards.
/// </summary>
public sealed record PendingActionListRequest
{
    /// <summary>True to include actions settled in the last day as well as pending ones.</summary>
    public bool IncludeSettled { get; init; }
}

/// <summary>The agent's answer to a <see cref="PendingActionListRequest"/>, newest first.</summary>
public sealed record PendingActionListResponse
{
    public List<PendingActionNotice> Actions { get; init; } = [];
}
