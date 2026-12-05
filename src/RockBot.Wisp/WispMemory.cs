using System.Text.Json;
using System.Text.Json.Nodes;
using RockBot.Host;

namespace RockBot.Wisp;

/// <summary>
/// A wisp's hand-off through working memory (#899), done by the harness with no LLM:
/// <list type="bullet">
/// <item><c>save_as</c> on a step writes its output to a named key that outlives the wisp, so
/// the calling agent, a worker or a later batch can pick it up by name.</item>
/// <item>An input given as <c>{ "from_wm": "&lt;key&gt;" }</c> is read from working memory before
/// the first step, so a batch can take what an earlier one saved without the LLM carrying it.</item>
/// </list>
/// Keys are full paths (<c>shared/mail/unread</c>). A wisp runs under whichever context spawned
/// it — a conversation, a patrol, a subagent — and has no reliable way to tell that context's
/// own namespace, so a bare key is refused rather than guessed at.
/// </summary>
internal static class WispMemory
{
    /// <summary>The member that marks an input as read from working memory.</summary>
    internal const string FromMemory = "from_wm";

    /// <summary>How long a <c>save_as</c> entry lives when the step doesn't say.</summary>
    internal const int DefaultSaveTtlMinutes = 60;

    private const int MaxKeyLength = 256;

    // ── save_as ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Checks every step's <c>save_as</c> before any step runs.
    /// </summary>
    /// <returns>Null when all are well formed; otherwise a Structural error and its step.</returns>
    public static WispStepError? Validate(WispDefinition definition, WispOptions options, out int failedStepIndex)
    {
        failedStepIndex = 0;
        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < definition.Steps.Count; i++)
        {
            var step = definition.Steps[i];
            string? problem = null;

            if (step.SaveAs is null)
            {
                if (step.SaveTtlMinutes is not null)
                    problem = "sets 'save_ttl_minutes' but has no 'save_as'. Add the key to save under, or remove it.";
            }
            else if (step.Gateway == GatewayType.A2A)
            {
                // The same reason output_to is refused there: the step returns a dispatch
                // acknowledgement, and the agent's result arrives later.
                problem = "is an A2A step, which can't use 'save_as': it returns before the agent has answered, " +
                          "so there is no result to save yet.";
            }
            else if (KeyProblem(step.SaveAs, saving: true) is { } keyProblem)
            {
                problem = $"has an invalid 'save_as': {keyProblem}";
            }
            else if (step.SaveTtlMinutes is { } ttl && (ttl < 1 || ttl > options.SaveAsMaxTtlMinutes))
            {
                problem = $"has 'save_ttl_minutes' of {ttl}; it must be between 1 and {options.SaveAsMaxTtlMinutes}.";
            }
            else if (!keys.TryAdd(step.SaveAs.Trim(), step.Id))
            {
                // The later one would replace the earlier, and both would be reported as saved.
                problem = $"saves to '{step.SaveAs.Trim()}', which step '{keys[step.SaveAs.Trim()]}' already saves to. Give each step its own key.";
            }

            if (problem is not null)
            {
                failedStepIndex = i;
                return Error($"Step '{step.Id}' {problem}");
            }
        }
        return null;
    }

    /// <summary>
    /// Writes a successful step's output to its <c>save_as</c> key.
    /// </summary>
    /// <returns>The error when it was not stored; otherwise any entries the store evicted to make room.</returns>
    public static async Task<(WispStepError? Error, IReadOnlyList<string>? Evicted)> SaveAsync(
        WispStep step, string content, string wispNamespace, string? parentSessionId,
        IWorkingMemory workingMemory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = step.SaveAs!.Trim();
        try
        {
            var written = await workingMemory.TrySetAsync(
                key, content,
                ttl: TimeSpan.FromMinutes(step.SaveTtlMinutes ?? DefaultSaveTtlMinutes),
                category: "wisp-saved",
                // Who it was saved for, then by which wisp: the wisp's id is gone within the
                // hour, and the reader needs to know which conversation or patrol this came from.
                writer: string.IsNullOrEmpty(parentSessionId) ? wispNamespace : $"{parentSessionId} via {wispNamespace}");
            return written.Stored
                ? (null, written.EvictedKeys is { Count: > 0 } evicted ? evicted : null)
                : (NotSaved(step, key, written.Reason ?? "working memory refused the entry"), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (NotSaved(step, key, ex.Message), null);
        }
    }

    // The step did its work; only the save failed. Said plainly, so a retry doesn't repeat a write.
    private static WispStepError NotSaved(WispStep step, string key, string reason) => new()
    {
        Category = FailureCategory.External,
        Message = $"Step '{step.Id}' ran, but saving its output to working memory key '{key}' failed: {reason}"
    };

    // ── from_wm ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Replaces every input given as <c>{ "from_wm": "&lt;key&gt;" }</c> with that working-memory
    /// entry: its JSON value when it parses as JSON, its text otherwise. Returns
    /// <paramref name="definition"/> itself when it has none.
    /// </summary>
    /// <returns>The definition to run, or the Structural error that stops it before any step.</returns>
    public static async Task<(WispDefinition Definition, WispStepError? Error)> ResolveInputsAsync(
        WispDefinition definition, IWorkingMemory workingMemory)
    {
        if (definition.Inputs is not { ValueKind: JsonValueKind.Object } inputs
            || !inputs.EnumerateObject().Any(p => IsFromMemory(p.Value, out _)))
            return (definition, null);

        var resolved = new JsonObject();
        foreach (var input in inputs.EnumerateObject())
        {
            if (!IsFromMemory(input.Value, out var key))
            {
                resolved[input.Name] = JsonNode.Parse(input.Value.GetRawText());
                continue;
            }

            if (KeyProblem(key, saving: false) is { } keyProblem)
                return (definition, Error($"Input '{input.Name}' has an invalid 'from_wm': {keyProblem}"));

            string? value;
            try
            {
                value = await workingMemory.GetAsync(key!.Trim());
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return (definition, Error($"Input '{input.Name}' could not be read from working memory key '{key}': {ex.Message}"));
            }

            if (value is null)
                return (definition, Error(
                    $"Input '{input.Name}' reads working memory key '{key!.Trim()}', which was not found or has expired. " +
                    "Nothing was run. Save it again (a step's \"save_as\", or save_to_working_memory), or pass the value itself."));

            resolved[input.Name] = ParseOrText(value);
        }

        return (definition with { Inputs = JsonSerializer.SerializeToElement(resolved) }, null);
    }

    // { "from_wm": "<key>" } and nothing else.
    private static bool IsFromMemory(JsonElement value, out string? key)
    {
        key = null;
        if (value.ValueKind != JsonValueKind.Object)
            return false;

        using var members = value.EnumerateObject();
        if (!members.MoveNext() || members.Current.Name != FromMemory)
            return false;
        var only = members.Current;
        if (members.MoveNext())
            return false;

        key = only.Value.ValueKind == JsonValueKind.String ? only.Value.GetString() : null;
        return true;
    }

    private static JsonNode? ParseOrText(string value)
    {
        try
        {
            return JsonNode.Parse(value);
        }
        catch (JsonException)
        {
            return JsonValue.Create(value);
        }
    }

    // ── Keys ─────────────────────────────────────────────────────────────────

    private static string? KeyProblem(string? key, bool saving)
    {
        var trimmed = key?.Trim() ?? "";
        if (trimmed.Length == 0)
            return "it needs a working-memory key, e.g. \"shared/mail/unread\".";
        if (trimmed.Length > MaxKeyLength)
            return $"the key is longer than {MaxKeyLength} characters.";
        if (trimmed.Contains("{{", StringComparison.Ordinal))
            return $"'{trimmed}' holds a template. Only {{{{inputs.<name>}}}} can be used in a key.";
        if (trimmed.Any(char.IsControl))
            return "the key holds a control character.";
        if (!trimmed.Contains('/') || trimmed.StartsWith('/') || trimmed.EndsWith('/') || trimmed.Contains("//", StringComparison.Ordinal))
            return $"'{trimmed}' is not a full key. A wisp can't tell which namespace a bare key belongs to: " +
                   "give the whole path, e.g. \"shared/mail/unread\" (shared/ is visible to every context).";

        if (saving)
        {
            if (trimmed.StartsWith("wisp/", StringComparison.OrdinalIgnoreCase))
                return "keys under 'wisp/' are the wisps' own step outputs, which expire with them. Save under another path, e.g. \"shared/...\".";
            if (trimmed.StartsWith(ToolResultStash.Tag + "/", StringComparison.OrdinalIgnoreCase))
                return $"keys under '{ToolResultStash.Tag}/' are the tool-result stash, which only the system writes.";
        }
        return null;
    }

    private static WispStepError Error(string message) => new()
    {
        Category = FailureCategory.Structural,
        Message = message
    };
}
