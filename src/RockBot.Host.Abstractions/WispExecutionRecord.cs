using System.Text.Json.Serialization;

namespace RockBot.Host;

/// <summary>
/// Persistent record of a single wisp execution, written after every run (success or failure).
/// Queried by the dream system to detect recurring failure patterns and skill improvement candidates.
/// </summary>
public sealed record WispExecutionRecord
{
    /// <summary>Unique identifier for this wisp execution.</summary>
    public required string WispId { get; init; }

    /// <summary>Description from the wisp definition.</summary>
    public required string Description { get; init; }

    /// <summary>SHA-256 hash of the serialized step definitions for matching retries.</summary>
    public required string DefinitionHash { get; init; }

    /// <summary>
    /// Normalized "shape" hash of the wisp — descriptions, prompts, and per-run
    /// parameter values are stripped, leaving only structural identity (mode,
    /// gateway, server, tool, language, agent, skill, on_failure, and the SORTED
    /// SET of parameter keys per step). Two runs of the same pipeline that differ
    /// only by description text, dates, account ids, or other literal values will
    /// share the same shape hash.
    /// Null on records written before this field existed; consumers should fall
    /// back to <see cref="DefinitionHash"/> grouping in that case.
    /// </summary>
    public string? ShapeHash { get; init; }

    /// <summary>Whether all steps completed successfully.</summary>
    public required bool Succeeded { get; init; }

    /// <summary>Total number of steps in the definition.</summary>
    public required int StepCount { get; init; }

    /// <summary>Number of steps that executed successfully.</summary>
    public required int StepsCompleted { get; init; }

    /// <summary>Step ID that caused failure, if any.</summary>
    public string? FailedStepId { get; init; }

    /// <summary>Step index that caused failure, if any.</summary>
    public int? FailedStepIndex { get; init; }

    /// <summary>Failure classification for the failed step.</summary>
    public string? FailureCategory { get; init; }

    /// <summary>Error message from the failed step.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>Tool name that failed, if applicable.</summary>
    public string? FailedToolName { get; init; }

    /// <summary>Total execution duration in milliseconds.</summary>
    public required int DurationMs { get; init; }

    /// <summary>When the wisp execution occurred.</summary>
    public required DateTimeOffset Timestamp { get; init; }

    /// <summary>
    /// Session ID of the calling agent, for correlating retries.
    /// </summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// The wisp id of the run this one retries (#949): the <c>retry_of</c> the caller gave on the
    /// <c>spawn_wisps</c> definition, or else — for a successful run that named none — a prior
    /// failed execution with the same definition hash, inferred from the log. Null when the run
    /// retries nothing; a failed run carries only a link its caller gave it.
    /// </summary>
    public string? RetryOf { get; init; }

    /// <summary>
    /// Batch identifier for correlating wisps executed together in a single spawn_wisps call.
    /// Null for single-wisp executions or legacy records.
    /// </summary>
    public string? BatchId { get; init; }

    /// <summary>
    /// JSON-serialized step definitions for this run, retained when the run succeeded
    /// and the body fits the size cap so promotion to a skill resource is possible.
    /// Null for failed runs, oversize runs (see <see cref="BodyOmittedTooLarge"/>),
    /// and pre-existing records from before this field was added.
    /// </summary>
    public string? DefinitionBody { get; init; }

    /// <summary>
    /// True when <see cref="DefinitionBody"/> would have been retained but the
    /// serialized body exceeded the per-record cap. Promotion passes treat such
    /// records as ineligible.
    /// </summary>
    public bool BodyOmittedTooLarge { get; init; }

    /// <summary>
    /// A compact per-step tally for each <c>for_each</c> step that ran its items (#779). Null —
    /// and left out of the JSONL line — for a wisp with no such step, and on records from before
    /// this field existed.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<WispIteratedStepSummary>? IteratedSteps { get; init; }

    /// <summary>
    /// The saved wisp this run came from, as <c>&lt;skill&gt;/&lt;resource file&gt;</c>, when it was run
    /// by reference (#899). Such a run is a use of an existing skill resource, not a newly found
    /// pattern, so promotion passes leave it alone. Null, and left out of the JSONL line, for a
    /// run of a definition the caller sent in full and on records from before this field existed.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SavedFrom { get; init; }

    /// <summary>
    /// The ids of the steps a <c>when</c> guard skipped on this run (#899). A wisp with guards can
    /// succeed having run only one branch, so this says which steps a success did not exercise.
    /// Null, and left out of the JSONL line, when no step was skipped that way.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? GuardSkippedSteps { get; init; }

    /// <summary>
    /// What started this run (#933): the user's turn, a schedule, a schedule's gate, a subagent, a
    /// worker, or other agent work. Null, and left out of the JSONL line, on records from before this
    /// field existed.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WispStartedBy? StartedBy { get; init; }

    /// <summary>
    /// The run's LLM steps that ran (#933). With <see cref="InputTokens"/>, <see cref="OutputTokens"/>
    /// and <see cref="CostUsd"/>, set only when the run made LLM requests (its LLM steps, or the MCP
    /// parameter auto-correct); null, and left out of the JSONL line, otherwise and on records from
    /// before these fields existed, whose cost is unknown rather than zero.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LlmSteps { get; init; }

    /// <summary>Input tokens of the run's LLM requests (#933). See <see cref="LlmSteps"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? InputTokens { get; init; }

    /// <summary>Output tokens of the run's LLM requests (#933). See <see cref="LlmSteps"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? OutputTokens { get; init; }

    /// <summary>
    /// The estimated cost of the run's LLM requests, from the agent's pricing table (#933). Null as well
    /// when any request was on a model no pricing row matches, whose cost isn't known. See <see cref="LlmSteps"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CostUsd { get; init; }

    /// <summary>
    /// The InputRequired rounds the run's agents asked for (#948), one per question, as the run
    /// reported them while it was live. Null, and left out of the JSONL line, when no agent asked
    /// for input and on records from before this field existed.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? InputRounds { get; init; }
}

/// <summary>What started a wisp run (#933).</summary>
/// <param name="Kind">One of the <see cref="WispStartedBy"/> kind constants.</param>
/// <param name="Name">
/// The schedule's name (<see cref="Schedule"/>, <see cref="Gate"/>), the run id
/// (<see cref="Subagent"/>, <see cref="Worker"/>) or the session id (<see cref="Agent"/>). Null for
/// <see cref="User"/> and <see cref="Dream"/>.
/// </param>
public sealed record WispStartedBy(string Kind, string? Name = null)
{
    /// <summary>A turn in a user's conversation.</summary>
    public const string User = "user";

    /// <summary>A schedule's agent turn.</summary>
    public const string Schedule = "schedule";

    /// <summary>A schedule's gate, run before the schedule's turn.</summary>
    public const string Gate = "gate";

    /// <summary>A subagent.</summary>
    public const string Subagent = "subagent";

    /// <summary>A worker.</summary>
    public const string Worker = "worker";

    /// <summary>The dream service. Reserved: the dream inspects wisps but doesn't run them yet.</summary>
    public const string Dream = "dream";

    /// <summary>Other agent work, such as a turn handling an A2A or MCP task result.</summary>
    public const string Agent = "agent";
}

/// <summary>
/// How the items of one <c>for_each</c> wisp step fared (#779), as kept in the execution log.
/// </summary>
public sealed record WispIteratedStepSummary
{
    /// <summary>At most this many failed indices are kept, so a large fan-out stays one short line.</summary>
    public const int MaxFailedIndices = 10;

    /// <summary>The iterated step's ID.</summary>
    public required string StepId { get; init; }

    /// <summary>Items in the source list.</summary>
    public required int Total { get; init; }

    /// <summary>Items whose call succeeded.</summary>
    public required int Succeeded { get; init; }

    /// <summary>Items whose call failed.</summary>
    public required int Failed { get; init; }

    /// <summary>Items that never ran because an earlier one failed under <c>on_item_failure: abort</c>.</summary>
    public int Skipped { get; init; }

    /// <summary>Elements the step's <c>when</c> left out (#899): no call was made for them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Filtered { get; init; }

    /// <summary>The first <see cref="MaxFailedIndices"/> failed item indices; null when none failed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<int>? FailedIndices { get; init; }
}
