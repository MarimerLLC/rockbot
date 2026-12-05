using System.Text.Json;
using System.Text.Json.Serialization;

namespace RockBot.Wisp;

/// <summary>
/// A single step in a wisp pipeline.
/// </summary>
public sealed record WispStep
{
    /// <summary>
    /// Unique identifier for this step within the wisp.
    /// </summary>
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    /// <summary>
    /// The gateway type for tool routing. Required for <c>direct</c> mode steps;
    /// omitted for <c>llm</c> mode steps (the LLM uses its in-scope tools).
    /// </summary>
    [JsonPropertyName("gateway")]
    [JsonConverter(typeof(JsonStringEnumConverter<GatewayType>))]
    public GatewayType? Gateway { get; init; }

    /// <summary>
    /// Execution mode: <c>direct</c> (harness calls tool, zero LLM tokens) or
    /// <c>llm</c> (wisp LLM interprets and executes with minimal context).
    /// </summary>
    [JsonPropertyName("mode")]
    [JsonConverter(typeof(JsonStringEnumConverter<StepMode>))]
    public required StepMode Mode { get; init; }

    /// <summary>
    /// MCP server name (gateway=mcp only).
    /// </summary>
    [JsonPropertyName("server")]
    public string? Server { get; init; }

    /// <summary>
    /// Tool name to invoke (gateway=mcp, web only).
    /// </summary>
    [JsonPropertyName("tool")]
    public string? Tool { get; init; }

    /// <summary>
    /// Script language (gateway=script only). Defaults to "python".
    /// </summary>
    [JsonPropertyName("language")]
    public string? Language { get; init; }

    /// <summary>
    /// Tool parameters as a JSON object. Interpretation depends on the gateway type.
    /// Accepts both <c>"params"</c> and <c>"input"</c> as the JSON property name;
    /// if both are present, <c>"params"</c> wins.
    /// </summary>
    [JsonPropertyName("params")]
    public JsonElement? Params { get; init; }

    /// <summary>
    /// Alias for <see cref="Params"/>. LLMs sometimes use <c>"input"</c> instead of
    /// <c>"params"</c>; this property captures the value so the gateway router can
    /// fall back to it when <c>Params</c> is null.
    /// </summary>
    [JsonPropertyName("input")]
    public JsonElement? Input { get; init; }

    /// <summary>
    /// Alias for <see cref="Params"/>. LLMs sometimes use <c>"arguments"</c> instead of
    /// <c>"params"</c>.
    /// </summary>
    [JsonPropertyName("arguments")]
    public JsonElement? Arguments { get; init; }

    /// <summary>
    /// Resolved parameters: returns the first non-null of <see cref="Params"/>,
    /// <see cref="Input"/>, <see cref="Arguments"/>. As a last resort, if
    /// <see cref="InputFrom"/> looks like a JSON object (starts with '{'), it is
    /// parsed and used — LLMs sometimes stuff tool arguments into that field.
    /// </summary>
    [JsonIgnore]
    public JsonElement? ResolvedParams => Params ?? Input ?? Arguments ?? TryParseInputFromAsParams();

    /// <summary>
    /// Prompt/instruction for <c>llm</c> mode steps.
    /// </summary>
    [JsonPropertyName("prompt")]
    public string? Prompt { get; init; }

    /// <summary>
    /// A2A agent name (gateway=a2a only).
    /// </summary>
    [JsonPropertyName("agent")]
    public string? Agent { get; init; }

    /// <summary>
    /// A2A skill ID (gateway=a2a only).
    /// </summary>
    [JsonPropertyName("skill")]
    public string? Skill { get; init; }

    /// <summary>
    /// A2A message content (gateway=a2a only).
    /// </summary>
    [JsonPropertyName("message")]
    public string? Message { get; init; }

    /// <summary>
    /// Optional A2A message metadata (gateway=a2a only) — per-skill control parameters
    /// that the target agent advertises in its skill description (e.g. <c>providerId</c>,
    /// <c>count</c>, <c>since</c>). Forwarded into <c>invoke_agent</c>'s <c>metadata</c>
    /// argument. Values must be primitives (string/number/boolean).
    /// </summary>
    [JsonPropertyName("metadata")]
    public JsonElement? Metadata { get; init; }

    /// <summary>
    /// Timeout in minutes for A2A steps. Defaults to 5.
    /// </summary>
    [JsonPropertyName("timeout_minutes")]
    public int? TimeoutMinutes { get; init; }

    /// <summary>
    /// File path or step reference to read input from.
    /// For <c>llm</c> steps, the harness reads the file and chunks into working memory.
    /// For <c>direct</c> steps, used for template substitution in params.
    /// Supports <c>{{steps.id.result}}</c> and file path references.
    /// </summary>
    [JsonPropertyName("input_from")]
    public string? InputFrom { get; init; }

    /// <summary>
    /// File path on the shared volume to write step output to.
    /// For <c>direct</c> steps: harness writes tool response content to the file.
    /// For <c>llm</c> steps: harness collects working memory writes and writes to the file.
    /// </summary>
    [JsonPropertyName("output_to")]
    public string? OutputTo { get; init; }

    /// <summary>
    /// Failure handling for <c>direct</c> steps. Defines what happens when this step fails.
    /// </summary>
    [JsonPropertyName("on_failure")]
    public OnFailureAction? OnFailure { get; init; }

    // The for_each properties are left out when null so a wisp that doesn't iterate serializes,
    // and therefore hashes, exactly as it did before they existed (#779).

    /// <summary>
    /// Runs this <c>direct</c> step once per element of a JSON array produced by an earlier step.
    /// Must be a single <c>{{steps.&lt;id&gt;.result[.path]}}</c> template that resolves to an
    /// array. Each run can reference the element as <c>{{item}}</c> / <c>{{item.a.b}}</c> (or the
    /// <see cref="As"/> alias) and its position as <c>{{item_index}}</c>.
    /// </summary>
    [JsonPropertyName("for_each")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ForEach { get; init; }

    /// <summary>
    /// Optional alias for the current element of <see cref="ForEach"/>: with <c>"as": "msg"</c>,
    /// <c>{{msg.id}}</c> works alongside <c>{{item.id}}</c>.
    /// </summary>
    [JsonPropertyName("as")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? As { get; init; }

    /// <summary>
    /// Maximum number of elements <see cref="ForEach"/> may iterate. A longer list fails the step
    /// before any element runs. Defaults to <see cref="WispOptions.ForEachDefaultMaxItems"/> and is
    /// clamped to <see cref="WispOptions.ForEachMaxItemsCeiling"/>.
    /// </summary>
    [JsonPropertyName("max_items")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxItems { get; init; }

    /// <summary>
    /// How many <see cref="ForEach"/> elements run at once. Defaults to 1 and is clamped to
    /// <see cref="WispOptions.ForEachMaxConcurrency"/>.
    /// </summary>
    [JsonPropertyName("concurrency")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Concurrency { get; init; }

    /// <summary>
    /// What a failed <see cref="ForEach"/> element does: <c>abort</c> (default) stops launching
    /// further elements and fails the step; <c>continue</c> runs the rest, and the step succeeds
    /// when at least one element succeeded.
    /// </summary>
    [JsonPropertyName("on_item_failure")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OnItemFailure { get; init; }

    /// <summary>
    /// A guard (#899): a JSON condition (see <see cref="WispCondition"/>) evaluated before the step
    /// runs. False skips the step. On a <c>for_each</c> step whose condition reads the element
    /// (<c>{{item...}}</c>) it is evaluated per element and skips that element. Left out when
    /// null, so a step without a guard serializes, and hashes, as before.
    /// </summary>
    [JsonPropertyName("when")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? When { get; init; }

    /// <summary>
    /// What a <c>Set</c> step computes (#899): a literal whose strings may hold templates, or an
    /// operator (see <see cref="WispValue"/>). The result is addressed like any step's:
    /// <c>{{steps.&lt;id&gt;.result}}</c>. Left out when null.
    /// </summary>
    [JsonPropertyName("value")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Value { get; init; }

    /// <summary>
    /// A working-memory key to save this step's output under (#899), as a full path such as
    /// <c>shared/mail/unread</c>. The harness writes it when the step succeeds, and the entry
    /// outlives the wisp, so the caller or a later batch can read it by name. Left out when null.
    /// </summary>
    [JsonPropertyName("save_as")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SaveAs { get; init; }

    /// <summary>
    /// How long the <see cref="SaveAs"/> entry lives, in minutes. Defaults to
    /// <see cref="WispMemory.DefaultSaveTtlMinutes"/>; at most <see cref="WispOptions.SaveAsMaxTtlMinutes"/>.
    /// </summary>
    [JsonPropertyName("save_ttl_minutes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SaveTtlMinutes { get; init; }

    /// <summary>
    /// For a <see cref="ForEach"/> step (#899): what of each source element to keep in that
    /// element's result entry, as <c>"source"</c>, so a later <c>for_each</c> over this step's
    /// result can still read it. <c>true</c> keeps the whole element; a list of field names keeps
    /// those fields. Without it an entry holds only what the call returned. Left out when null.
    /// </summary>
    [JsonPropertyName("carry")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Carry { get; init; }

    /// <summary>
    /// A parallel group name (#901). Consecutive steps with the same name run at the same time,
    /// and the step after them starts when all have finished. A member can't read another member
    /// of its group. Left out when null, so a sequential step serializes, and hashes, as before.
    /// </summary>
    [JsonPropertyName("parallel")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Parallel { get; init; }

    /// <summary>Whether this step iterates (<see cref="ForEach"/> is set).</summary>
    [JsonIgnore]
    public bool IsIterated => !string.IsNullOrWhiteSpace(ForEach);

    /// <summary>Whether a failed element lets the remaining elements run.</summary>
    [JsonIgnore]
    internal bool ContinuesOnItemFailure =>
        string.Equals(OnItemFailure, "continue", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Attempts to parse <see cref="InputFrom"/> as a JSON object. LLMs sometimes
    /// stuff tool arguments into <c>input_from</c> as a JSON string instead of using
    /// <c>params</c>. Returns null if <c>InputFrom</c> is null, empty, or not valid JSON.
    /// </summary>
    private JsonElement? TryParseInputFromAsParams()
    {
        if (string.IsNullOrEmpty(InputFrom) || !InputFrom.TrimStart().StartsWith('{'))
            return null;

        try
        {
            return JsonDocument.Parse(InputFrom).RootElement;
        }
        catch
        {
            return null;
        }
    }
}
