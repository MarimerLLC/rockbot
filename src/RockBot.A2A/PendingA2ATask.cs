namespace RockBot.A2A;

/// <summary>
/// Tracks an in-flight A2A task dispatched by the primary agent.
/// Multi-turn state fields (<see cref="ContextId"/>, <see cref="InputRequiredRound"/>,
/// <see cref="LastInputRequiredQuestion"/>, <see cref="LastInputRequiredAnswer"/>)
/// are mutable because the record lives in <see cref="A2ATaskTracker"/> and is
/// updated across InputRequired follow-up rounds.
/// </summary>
internal sealed record PendingA2ATask
{
    public required string TaskId { get; init; }
    public required string TargetAgent { get; init; }
    public required string Skill { get; init; }
    public required string PrimarySessionId { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public required CancellationTokenSource Cts { get; init; }

    /// <summary>
    /// True when the <c>invoke_agent</c> call that dispatched this task is waiting on
    /// <see cref="Completion"/> and returns the outcome as its tool result
    /// (<see cref="RockBot.Host.A2AInlineResultContext"/>). The terminal paths then complete
    /// <see cref="Completion"/> and deliver nothing else: no working-memory entry, no later turn.
    /// </summary>
    public bool Inline { get; init; }

    /// <summary>
    /// How the task ended. Completed once, by whichever terminal path removed the task from the
    /// tracker. Only an <see cref="Inline"/> caller reads it.
    /// </summary>
    public TaskCompletionSource<A2ATaskOutcome> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// The id an HTTP agent gave this task (A2A v1 or v0.3), once it answers with a task. The
    /// agent assigns it, so it usually differs from <see cref="TaskId"/>, which stays RockBot's own
    /// correlation id on the bus. Follow-up calls to the agent (GetTask, SubscribeToTask, an
    /// InputRequired answer) use this id. Null for queue agents and for HTTP agents that answer
    /// with a plain message.
    /// </summary>
    public string? RemoteTaskId { get; set; }

    /// <summary>Context ID for multi-turn follow-up (set from first non-terminal response).</summary>
    public string? ContextId { get; set; }

    /// <summary>Number of InputRequired round-trips completed so far.</summary>
    public int InputRequiredRound { get; set; }

    /// <summary>
    /// Reports the task's InputRequired rounds to whoever dispatched it (#948), captured on the
    /// dispatching async flow: the queue transport answers from a subscriber's flow, where the
    /// dispatcher's own context is gone. Null when nobody listens — a non-wisp dispatch.
    /// </summary>
    public RockBot.Host.A2AInputRequiredReport.Handler? InputRequiredReporter { get; init; }

    /// <summary>Text of the last InputRequired question (for repetition detection).</summary>
    public string? LastInputRequiredQuestion { get; set; }

    /// <summary>Text of the last response sent back (for repetition detection).</summary>
    public string? LastInputRequiredAnswer { get; set; }
}
