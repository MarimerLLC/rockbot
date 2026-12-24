namespace RockBot.Kernel;

/// <summary>
/// What a running turn reports, in order. The host maps these onto its channel (AG-UI); the
/// kernel knows nothing about the wire format.
/// </summary>
public abstract record TurnEvent(string SessionId, string RunId);

public sealed record RunStarted(string SessionId, string RunId) : TurnEvent(SessionId, RunId);

/// <summary>An inbox input became part of this run (at its start, or between model steps).</summary>
public sealed record InputDelivered(string SessionId, string RunId, long InboxId) : TurnEvent(SessionId, RunId);

public sealed record TextStarted(string SessionId, string RunId, string MessageId) : TurnEvent(SessionId, RunId);

public sealed record TextDelta(string SessionId, string RunId, string MessageId, string Text) : TurnEvent(SessionId, RunId);

public sealed record TextEnded(string SessionId, string RunId, string MessageId) : TurnEvent(SessionId, RunId);

public sealed record ToolCallStarted(string SessionId, string RunId, string CallId, string Name, string ArgumentsJson)
    : TurnEvent(SessionId, RunId);

public sealed record ToolCallFinished(string SessionId, string RunId, string CallId, string Result)
    : TurnEvent(SessionId, RunId);

/// <summary>The run ended. <paramref name="StopReason"/> names a cap when one ended it.</summary>
public sealed record RunFinished(string SessionId, string RunId, string? StopReason) : TurnEvent(SessionId, RunId);

public sealed record RunFailed(string SessionId, string RunId, string Message) : TurnEvent(SessionId, RunId);

/// <summary>A model call moved down the chain: <paramref name="To"/> answers in place of <paramref name="From"/>, which was <paramref name="Reason"/>.</summary>
public sealed record ModelFallback(string SessionId, string RunId, string From, string To, string Reason) : TurnEvent(SessionId, RunId);

/// <summary>Kinds of inbox input.</summary>
public static class InputKinds
{
    /// <summary>A message from the user.</summary>
    public const string User = "user";

    /// <summary>The task of a background run, from <c>spawn</c>.</summary>
    public const string Task = "task";

    /// <summary>The task of a background run spawned from a run the user started: it carries the user's request on.</summary>
    public const string UserTask = "user-task";

    /// <summary>A schedule's prompt, when it fires.</summary>
    public const string Schedule = "schedule";

    /// <summary>The outcome of a background run, for the session that started it.</summary>
    public const string RunResult = "run-result";

    /// <summary>From the bridge: what became of a call that waited for the user's approval.</summary>
    public const string ApprovalResult = "approval-result";

    /// <summary>From the bridge: how an operation (a call running in the background on its server) ended.</summary>
    public const string OperationResult = "operation-result";

    /// <summary>From the bridge: an MCP server asks the user a question, which only the user answers.</summary>
    public const string Question = "question";

    /// <summary>From the bridge: the user's reply to the agent's own question (<c>ask_user</c>).</summary>
    public const string Answer = "answer";

    /// <summary>From the bridge: a watched MCP resource changed (<c>watch</c>).</summary>
    public const string WatchChange = "watch-change";

    /// <summary>From the bridge: an A2A agent the session sent a message to asks it for input.</summary>
    public const string A2AInput = "a2a-input";

    /// <summary>From the bridge: another agent asks rockbot for something (inbound A2A), in an <c>a2a</c> session.</summary>
    public const string A2ARequest = "a2a-request";

    /// <summary>
    /// What reached the notification feed from other sessions (<see cref="ActivityNote"/>). Only a label in
    /// the history: it is written with the user's message and is never an inbox item.
    /// </summary>
    public const string Activity = "activity";
}

/// <summary>
/// How a run ended: its final <paramref name="Reply"/>, the cap that stopped it, or the error that
/// failed it, and the kinds of input it took. <paramref name="Fallback"/> says which fallback models
/// answered in it, and why, when any did.
/// </summary>
public sealed record TurnResult(
    string RunId, IReadOnlyList<string> InputKinds, string? Reply, string? StopReason, string? Error, string? Fallback = null)
{
    /// <summary>The outcome as one text, for a parent session or a notification; null when there is nothing to say.</summary>
    public string? Outcome => Error is not null ? $"The run failed: {Error}{Note}"
        : StopReason is not null ? $"{Reply}\n\n[The run stopped: {StopReason}]{Note}".TrimStart()
        : string.IsNullOrWhiteSpace(Reply) ? null : Reply + Note;

    private string Note => Fallback is null ? "" : $"\n\n[{Fallback}]";
}
/// <summary>Kinds of session.</summary>
public static class SessionKinds
{
    /// <summary>A conversation with the user: one per client thread.</summary>
    public const string User = "user";

    /// <summary>A background run started by <c>spawn</c>; its outcome goes to its parent.</summary>
    public const string Run = "run";

    /// <summary>One per schedule; its replies go to the notification channel.</summary>
    public const string Schedule = "schedule";

    /// <summary>
    /// The one session for events whose own session is gone (deleted by hand, or never known): like a
    /// schedule's, its replies go to the notification channel, so nothing the bridge sends is dropped.
    /// </summary>
    public const string Operations = "operations";

    /// <summary>One per inbound A2A caller and context: a peer agent's requests, whose replies go back to it.</summary>
    public const string A2A = "a2a";
}