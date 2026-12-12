namespace MiniRockBot.Kernel;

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
