using RockBot.Host;

namespace RockBot.Wisp;

/// <summary>
/// Result of executing a single wisp step.
/// </summary>
public sealed record WispStepResult
{
    /// <summary>
    /// The step ID from the wisp definition.
    /// </summary>
    public required string StepId { get; init; }

    /// <summary>
    /// Zero-based index of this step in the definition.
    /// </summary>
    public required int StepIndex { get; init; }

    /// <summary>
    /// Whether this step succeeded.
    /// </summary>
    public required bool IsSuccess { get; init; }

    /// <summary>
    /// The tool response content on success, or LLM output for llm steps.
    /// </summary>
    public string? Content { get; init; }

    /// <summary>
    /// The tool's typed result (#877) for a successful direct step whose tool returned
    /// <c>structuredContent</c>; null otherwise, and always null for a <c>for_each</c> step, whose
    /// <see cref="Content"/> aggregates several calls. Lets a reader such as a scheduled task's gate
    /// judge the data instead of parsing <see cref="Content"/>, which may hold only a summary and
    /// an elided rendering.
    /// </summary>
    public System.Text.Json.JsonElement? StructuredContent { get; init; }

    /// <summary>
    /// Error details if the step failed.
    /// </summary>
    public WispStepError? Error { get; init; }

    /// <summary>
    /// Execution duration for this step.
    /// </summary>
    public required TimeSpan Duration { get; init; }

    /// <summary>
    /// Whether this step was skipped (e.g. due to on_failure skip_to).
    /// </summary>
    /// <summary>
    /// For a <c>Set</c> step (#899): the value it computed, with its JSON type. Conditions and
    /// other Set steps read this rather than <see cref="Content"/>, so the string "12345" stays a
    /// string. Null for every other step.
    /// </summary>
    public System.Text.Json.JsonElement? ComputedValue { get; init; }

    /// <summary>The working-memory key this step's output was saved under (<c>save_as</c>, #899), if any.</summary>
    public string? SavedAs { get; init; }

    /// <summary>The entries working memory evicted to make room for <see cref="SavedAs"/>, if any.</summary>
    public IReadOnlyList<string>? SaveEvicted { get; init; }

    public bool WasSkipped { get; init; }

    /// <summary>
    /// Why a skipped step was skipped (#899): <c>when</c> for a guard that was false,
    /// <c>on_failure</c> for a step an earlier step's <c>skip_to</c> jumped over. Null for a step
    /// that ran.
    /// </summary>
    public string? SkipReason { get; init; }

    /// <summary>
    /// Whether this step's failure was handled by an on_failure action (e.g. skip_to).
    /// When true, the failure does not abort the pipeline.
    /// </summary>
    public bool FailureHandled { get; init; }

    /// <summary>
    /// The tool calls this step made (#686): the one call of a direct step, every substantive call
    /// of an LLM step's loop. Null when the step made none (a validation failure, a skipped step).
    /// They are reported on the parent's <c>spawn_wisps</c> call so a claim about the wisps' work
    /// can be checked against what actually ran.
    /// </summary>
    public IReadOnlyList<LoopToolCall>? ToolCalls { get; init; }

    /// <summary>
    /// For a <c>for_each</c> step (#779): how its elements fared. Null for a step that doesn't
    /// iterate, and for one that failed before any element ran.
    /// </summary>
    public ForEachItemOutcome? ItemOutcome { get; init; }
}

/// <summary>
/// How the elements of a <c>for_each</c> step fared (#779). <see cref="Skipped"/> counts elements
/// that never ran because an earlier one failed under <c>on_item_failure: abort</c>.
/// </summary>
public sealed record ForEachItemOutcome(
    int Total,
    int Succeeded,
    int Failed,
    int Skipped,
    IReadOnlyList<int> FailedIndices,
    bool ContinueOnFailure,
    int Filtered = 0);
