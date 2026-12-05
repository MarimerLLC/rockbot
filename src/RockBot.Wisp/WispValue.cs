using System.Text.Json;
using System.Text.Json.Nodes;

namespace RockBot.Wisp;

/// <summary>
/// A <c>Set</c> step (#899): computes a value from earlier steps with no tool call and no LLM,
/// and stores it as the step's result, addressed like any other (<c>{{steps.&lt;id&gt;.result}}</c>).
/// Each step is assigned once, when it runs; nothing is ever reassigned.
/// <para>
/// The <c>value</c> is a literal whose strings may hold templates (a string that is exactly one
/// template has that value's JSON type), or an object with one operator:
/// <c>coalesce</c> (the first operand that resolves and isn't null), <c>count</c> (the size of a
/// list, an object or text), <c>first</c> (the first element of a list, or null), or any
/// <see cref="WispCondition"/> operator, giving true or false. Objects and arrays are built
/// member by member, so a value can gather fields from several steps.
/// </para>
/// <para>
/// A template that doesn't resolve fails the step, as it does in a condition. Only
/// <c>coalesce</c> moves on to its next operand instead, which is what joins the two branches of
/// an if/else back together.
/// </para>
/// </summary>
internal static class WispValue
{
    private const int MaxDepth = 16;

    // ── Checked before any step runs ─────────────────────────────────────────

    /// <summary>
    /// Checks every <c>Set</c> step, and that no other step carries a <c>value</c>.
    /// </summary>
    /// <returns>Null when all is well formed; otherwise a Structural error and its step.</returns>
    public static WispStepError? Validate(WispDefinition definition, out int failedStepIndex)
    {
        failedStepIndex = 0;
        for (var i = 0; i < definition.Steps.Count; i++)
        {
            var step = definition.Steps[i];
            string? problem;
            if (step.Mode != StepMode.Set)
            {
                problem = step.Value is null
                    ? null
                    : $"Step '{step.Id}' has a 'value', which only a Set step takes. Use \"mode\": \"Set\" to compute a value, or remove it.";
            }
            else if (step.Value is not { } value)
            {
                problem = $"Step '{step.Id}' is a Set step with no 'value'. Give it the value to compute, e.g. " +
                          "\"value\": { \"count\": \"{{steps.<id>.result.<list>}}\" }.";
            }
            else if (Extras(step) is { Count: > 0 } extras)
            {
                problem = $"Step '{step.Id}' is a Set step, which makes no call: remove {string.Join(", ", extras.Select(e => $"'{e}'"))}. " +
                          "A Set step takes 'value', and optionally 'when' and 'output_to'.";
            }
            else
            {
                var earlier = definition.Steps.Take(i).Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                problem = ValidateValue(value, step, earlier, depth: 0) is { } invalid
                    ? $"Step '{step.Id}' has an invalid 'value': {invalid}"
                    : null;
            }

            if (problem is not null)
            {
                failedStepIndex = i;
                return new WispStepError { Category = FailureCategory.Structural, Message = problem };
            }
        }
        return null;
    }

    // The fields that belong to a call, which a Set step doesn't make.
    private static List<string> Extras(WispStep step)
    {
        var extras = new List<string>();
        if (step.Gateway is not null) extras.Add("gateway");
        if (step.Tool is not null) extras.Add("tool");
        if (step.Server is not null) extras.Add("server");
        if (step.ResolvedParams is not null) extras.Add("params");
        if (step.Prompt is not null) extras.Add("prompt");
        if (step.Agent is not null) extras.Add("agent");
        if (step.Message is not null) extras.Add("message");
        if (step.InputFrom is not null) extras.Add("input_from");
        if (step.OnFailure is not null) extras.Add("on_failure");
        if (step.ForEach is not null) extras.Add("for_each");
        if (step.Skill is not null) extras.Add("skill");
        if (step.Metadata is not null) extras.Add("metadata");
        if (step.Language is not null) extras.Add("language");
        if (step.TimeoutMinutes is not null) extras.Add("timeout_minutes");
        return extras;
    }

    private static string? ValidateValue(JsonElement value, WispStep step, HashSet<string> earlier, int depth)
    {
        if (depth > MaxDepth)
            return "it is nested too deeply.";

        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return WispCondition.ValidateOperand(value, step, earlier);

            case JsonValueKind.Array:
                foreach (var element in value.EnumerateArray())
                {
                    if (ValidateValue(element, step, earlier, depth + 1) is { } problem)
                        return problem;
                }
                return null;

            case JsonValueKind.Object:
                if (IsLiteral(value, out _))
                    return null;
                if (TryReadOperator(value, out var op, out var argument))
                {
                    if (WispCondition.IsOperator(op))
                        return WispCondition.ValidateCondition(value, step, earlier, depth);

                    if (op == "coalesce")
                    {
                        if (argument.ValueKind != JsonValueKind.Array || argument.GetArrayLength() == 0)
                            return "'coalesce' takes a list of one or more values, tried in order.";
                        return ValidateValue(argument, step, earlier, depth + 1);
                    }

                    return WispCondition.TryOneOperand(op, argument, out var operand, out var arity)
                        ? ValidateValue(operand, step, earlier, depth + 1)
                        : arity;
                }

                foreach (var property in value.EnumerateObject())
                {
                    // Only values are computed. A template in a name would stay as written.
                    if (property.Name.Contains("{{", StringComparison.Ordinal))
                        return $"the property name '{property.Name}' holds a template. Only values are computed; write the name out.";
                    if (ValidateValue(property.Value, step, earlier, depth + 1) is { } problem)
                        return problem;
                }
                return null;

            default:
                return null;
        }
    }

    /// <summary>
    /// Marks a value to be used exactly as given: <c>{ "$literal": &lt;value&gt; }</c>. Nothing inside
    /// it is read as an operator or a template. Inputs used whole in a <c>value</c> or a
    /// <c>when</c> are wrapped this way, since an input is data — often another step's output —
    /// and data can hold an object that happens to look like <c>{ "count": 5 }</c>.
    /// </summary>
    internal const string LiteralMarker = "$literal";

    /// <summary>Whether <paramref name="value"/> is <c>{ "$literal": ... }</c>, and what it holds.</summary>
    internal static bool IsLiteral(JsonElement value, out JsonElement literal)
    {
        literal = default;
        if (value.ValueKind != JsonValueKind.Object)
            return false;

        using var members = value.EnumerateObject();
        if (!members.MoveNext() || members.Current.Name != LiteralMarker)
            return false;
        literal = members.Current.Value;
        return !members.MoveNext();
    }

    // An object with exactly one member, named as an operator.
    private static bool TryReadOperator(JsonElement value, out string op, out JsonElement argument)
    {
        op = "";
        argument = default;
        using var members = value.EnumerateObject();
        if (!members.MoveNext())
            return false;
        var only = members.Current;
        if (members.MoveNext())
            return false;

        op = only.Name;
        argument = only.Value;
        return op is "coalesce" or "count" or "first" || WispCondition.IsOperator(op);
    }

    // ── Computed when the step is reached ────────────────────────────────────

    /// <summary>
    /// Computes <paramref name="value"/>. Returns false, with <paramref name="error"/> set, when a
    /// template doesn't resolve or an operator is given something it can't work on.
    /// </summary>
    public static bool TryEvaluate(
        JsonElement value, IReadOnlyDictionary<string, WispStepResult> priorResults, out JsonElement result, out string? error)
    {
        result = default;
        if (!TryCompute(value, priorResults, 0, out var node, out error, out _))
            return false;

        result = JsonSerializer.SerializeToElement(node);
        return true;
    }

    /// <summary>
    /// A computed value as a step's result text, for templates that insert it into params or a
    /// message: a string as itself, null as nothing, anything else as JSON, the way a field read
    /// by path is inserted. Conditions and other Set steps read the value itself
    /// (<see cref="WispStepResult.ComputedValue"/>), so its type is not guessed back from this text.
    /// </summary>
    public static string ToContent(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Null => "",
        _ => value.GetRawText()
    };

    // unresolved: the failure is a template that didn't resolve (a field that isn't there, a step
    // that was skipped), as opposed to an operator given the wrong kind of value. coalesce passes
    // over the first and not the second.
    private static bool TryCompute(
        JsonElement value, IReadOnlyDictionary<string, WispStepResult> prior, int depth,
        out JsonNode? node, out string? error, out bool unresolved)
    {
        node = null;
        error = null;
        unresolved = false;
        if (depth > MaxDepth)
        {
            error = "the value is nested too deeply.";
            return false;
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                if (!WispCondition.TryResolveOperand(value, prior, out var resolved, out error))
                {
                    unresolved = true;
                    return false;
                }
                node = ToNode(resolved);
                return true;

            case JsonValueKind.Array:
                var array = new JsonArray();
                foreach (var element in value.EnumerateArray())
                {
                    if (!TryCompute(element, prior, depth + 1, out var item, out error, out unresolved))
                        return false;
                    array.Add(item);
                }
                node = array;
                return true;

            case JsonValueKind.Object:
                if (IsLiteral(value, out var literal))
                {
                    node = ToNode(literal);
                    return true;
                }
                if (TryReadOperator(value, out var op, out var argument))
                    return TryApply(op, argument, value, prior, depth, out node, out error, out unresolved);

                var obj = new JsonObject();
                foreach (var property in value.EnumerateObject())
                {
                    if (!TryCompute(property.Value, prior, depth + 1, out var member, out error, out unresolved))
                        return false;
                    obj[property.Name] = member;
                }
                node = obj;
                return true;

            default:
                node = ToNode(value);
                return true;
        }
    }

    private static bool TryApply(
        string op, JsonElement argument, JsonElement whole, IReadOnlyDictionary<string, WispStepResult> prior, int depth,
        out JsonNode? node, out string? error, out bool unresolved)
    {
        node = null;
        error = null;
        unresolved = false;

        if (WispCondition.IsOperator(op))
        {
            if (WispCondition.Evaluate(whole, prior, item: null, out error) is not { } verdict)
                return false;
            node = JsonValue.Create(verdict);
            return true;
        }

        if (op == "coalesce")
        {
            if (argument.ValueKind != JsonValueKind.Array)
            {
                error = "'coalesce' takes a list of values, tried in order.";
                return false;
            }
            // The first that resolves and isn't null. A template that doesn't resolve (a field
            // that isn't there, a step that was skipped) is passed over: that is the point. An
            // operator given the wrong kind of value is a mistake, and still fails.
            foreach (var candidate in argument.EnumerateArray())
            {
                if (TryCompute(candidate, prior, depth + 1, out var found, out error, out var missing))
                {
                    if (found is null)
                        continue;
                    node = found;
                    return true;
                }
                if (!missing)
                    return false;
            }
            error = null;
            return true; // none: null
        }

        if (!WispCondition.TryOneOperand(op, argument, out var operand, out error)
            || !TryCompute(operand, prior, depth + 1, out var computed, out error, out unresolved))
            return false;

        switch (op)
        {
            case "count":
                switch (computed)
                {
                    case null:
                        node = JsonValue.Create(0);
                        return true;
                    case JsonArray list:
                        node = JsonValue.Create(list.Count);
                        return true;
                    case JsonObject members:
                        node = JsonValue.Create(members.Count);
                        return true;
                    case JsonValue text when text.TryGetValue<string>(out var s):
                        node = JsonValue.Create(s.Length);
                        return true;
                    default:
                        error = $"'count' needs a list, an object or text; got a JSON {WispCondition.Kind(JsonSerializer.SerializeToElement(computed))}.";
                        return false;
                }

            default: // first
                if (computed is not JsonArray items)
                {
                    error = "'first' needs a list" + (computed is null
                        ? "; got null."
                        : $"; got a JSON {WispCondition.Kind(JsonSerializer.SerializeToElement(computed))}.");
                    return false;
                }
                node = items.Count > 0 ? items[0]?.DeepClone() : null;
                return true;
        }
    }

    private static JsonNode? ToNode(JsonElement element) =>
        element.ValueKind == JsonValueKind.Null ? null : JsonNode.Parse(element.GetRawText());
}
