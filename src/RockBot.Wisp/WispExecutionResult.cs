using RockBot.Host;

namespace RockBot.Wisp;

/// <summary>
/// Result of executing a complete wisp pipeline.
/// </summary>
public sealed record WispExecutionResult
{
    /// <summary>
    /// Unique identifier for this wisp execution.
    /// </summary>
    public required string WispId { get; init; }

    /// <summary>
    /// Whether all steps completed successfully.
    /// </summary>
    public required bool IsSuccess { get; init; }

    /// <summary>
    /// Per-step results in execution order.
    /// </summary>
    public required IReadOnlyList<WispStepResult> StepResults { get; init; }

    /// <summary>
    /// Total execution duration.
    /// </summary>
    public required TimeSpan Duration { get; init; }

    /// <summary>
    /// The step the wisp aborted at: the first failure that <c>on_failure</c> did not handle. A
    /// failure that <c>skip_to</c> carried the wisp past is not where it stopped. In a parallel
    /// group (#901) this is the first failed member in definition order, as members are recorded
    /// in that order. When no failure went unhandled (the wisp succeeded), the first handled
    /// failure, if any.
    /// </summary>
    public WispStepResult? FailedStep =>
        StepResults.FirstOrDefault(s => !s.IsSuccess && !s.FailureHandled)
        ?? StepResults.FirstOrDefault(s => !s.IsSuccess);

    /// <summary>Every tool call the wisp's steps made, in order (#686).</summary>
    public IReadOnlyList<LoopToolCall> ToolCalls =>
        StepResults.SelectMany(s => s.ToolCalls ?? []).ToList();

    /// <summary>
    /// The original wisp definition for provenance tracking.
    /// </summary>
    public required WispDefinition Definition { get; init; }

    /// <summary>
    /// How many agent calls this wisp had dispatched and RockBot cancelled when the wisp aborted
    /// (#912). Those calls did not complete, and that is RockBot's doing, not the agent's.
    /// </summary>
    public int CancelledAgentTasks { get; init; }

    /// <summary>
    /// The InputRequired rounds the run's agents asked for and RockBot answered on their behalf
    /// (#948): one round per question, however many queued behind each other on the session.
    /// Zero when no agent asked for input.
    /// </summary>
    public int InputRounds { get; init; }

    /// <summary>
    /// The ids of the definition's steps the run never reached, in order: it aborted before them.
    /// A skipped step was reached and has a result, so it is not one of these.
    /// </summary>
    public IReadOnlyList<string> StepsNotRun
    {
        get
        {
            var reached = StepResults.Select(s => s.StepId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return Definition.Steps.Select(s => s.Id).Where(id => !reached.Contains(id)).ToList();
        }
    }
}
