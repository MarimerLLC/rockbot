namespace RockBot.UserProxy;

// A wisp's lifecycle as the UI sees it (#933): started and finished, broadcast on
// UserProxyTopics.UserEvent like SubagentStarted/SubagentFinished. Its steps arrive as progress
// replies (ReplySource.Wisp, one tool-call card per step) and its step list as the run's plan.
// None of these carry a step's parameters, inputs or outputs: only names, counts, durations and
// failure categories.

/// <summary>
/// A wisp has been running for about a second (#933). A wisp that finishes sooner sends only
/// <see cref="WispFinished"/>, so quick lookups don't flash a card in and out.
/// </summary>
public sealed record WispStarted
{
    /// <summary>The wisp's id, <c>wisp-…</c>; also its <see cref="ReplySource.RunId"/>.</summary>
    public required string WispId { get; init; }

    /// <summary>Wisps from one <c>spawn_wisps</c> call share it.</summary>
    public required string BatchId { get; init; }

    /// <summary>The raw session id of the conversation the wisp's events belong to.</summary>
    public required string ThreadId { get; init; }

    /// <summary>The wisp definition's description.</summary>
    public required string Description { get; init; }

    /// <summary>The saved wisp's <c>skill/resource</c>, when it was run by reference.</summary>
    public string? SavedFrom { get; init; }

    /// <summary>
    /// The id of the run this one retries (#949), as <c>retry_of</c> on the <c>spawn_wisps</c>
    /// definition — the run was named a retry when it was spawned. Null when the caller named
    /// none; a success that named none can still end up linked to a recent failure of the same
    /// definition, which rides on <see cref="WispFinished.RetryOf"/>.
    /// </summary>
    public string? RetryOf { get; init; }

    /// <summary>What started it: <c>user</c>, <c>schedule</c>, <c>gate</c>, <c>subagent</c>, <c>worker</c> or <c>agent</c>.</summary>
    public string? StartedByKind { get; init; }

    /// <summary>The schedule's name, or the subagent's or worker's run id.</summary>
    public string? StartedByName { get; init; }

    /// <summary>The <c>spawn_wisps</c> call that started it, when there was one.</summary>
    public string? ParentToolCallId { get; init; }

    public required int StepCount { get; init; }

    public required DateTimeOffset StartedAt { get; init; }
}

/// <summary>
/// A wisp has finished (#933). Carries everything <see cref="WispStarted"/> does, since a short wisp
/// sends only this.
/// </summary>
public sealed record WispFinished
{
    /// <summary>At most this many characters of a failed step's error go out.</summary>
    public const int MaxErrorChars = 200;

    public required string WispId { get; init; }
    public required string BatchId { get; init; }
    public required string ThreadId { get; init; }
    public required string Description { get; init; }
    public string? SavedFrom { get; init; }

    /// <summary>
    /// The run this one retries (#949): the caller's <c>retry_of</c>, or — for a success that named
    /// none — the id of the recent failure of the same definition, inferred from the log at the
    /// end. Null when it retries nothing. See <see cref="WispStarted.RetryOf"/>.
    /// </summary>
    public string? RetryOf { get; init; }

    public string? StartedByKind { get; init; }
    public string? StartedByName { get; init; }
    public string? ParentToolCallId { get; init; }
    public required int StepCount { get; init; }

    public required bool Succeeded { get; init; }

    /// <summary>Steps that ran to completion or were skipped as planned.</summary>
    public required int StepsCompleted { get; init; }

    public required long DurationMs { get; init; }

    /// <summary>The step it failed at.</summary>
    public string? FailedStepId { get; init; }

    /// <summary>The failure's category, e.g. <c>Timeout</c> or <c>External</c>.</summary>
    public string? FailureCategory { get; init; }

    /// <summary>The tool the failing step called.</summary>
    public string? FailedToolName { get; init; }

    /// <summary>The failing step's error, cut to <see cref="MaxErrorChars"/>.</summary>
    public string? Error { get; init; }

    /// <summary>Steps a <c>when</c> guard skipped.</summary>
    public IReadOnlyList<string>? GuardSkippedSteps { get; init; }

    /// <summary>How each <c>for_each</c> step's items fared.</summary>
    public IReadOnlyList<WispForEachTally>? ForEach { get; init; }

    /// <summary>
    /// InputRequired rounds the wisp's agent calls needed (#948): how much of the run went in
    /// asking and answering. 0 when no agent asked for input.
    /// </summary>
    public int InputRounds { get; init; }

    public required DateTimeOffset StartedAt { get; init; }
    public required DateTimeOffset FinishedAt { get; init; }
}

/// <summary>How the items of one <c>for_each</c> step fared.</summary>
public sealed record WispForEachTally
{
    public required string StepId { get; init; }
    public required int Total { get; init; }
    public int Succeeded { get; init; }
    public int Failed { get; init; }
    public int Skipped { get; init; }
    public int Filtered { get; init; }
}
