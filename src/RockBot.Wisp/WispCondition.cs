using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RockBot.Wisp;

/// <summary>
/// A step's <c>when</c> guard (#899): a JSON condition the harness evaluates before the step, with
/// no LLM. False skips the step (or, on a <c>for_each</c> step whose condition reads the element,
/// that element). if/else is two steps with opposite guards; a switch is one step per case.
/// <para>
/// A condition is an object with one operator:
/// <c>eq ne gt gte lt lte</c> (two operands), <c>in</c> (value, list), <c>contains</c> (text or
/// list, value), <c>exists</c> and <c>empty</c> (one operand), <c>ran</c> (a step id), and
/// <c>and</c> / <c>or</c> (a list of conditions) / <c>not</c> (one condition). An operand is a
/// literal, or a string holding a <c>{{steps.&lt;id&gt;.result...}}</c> or <c>{{item...}}</c>
/// template; a string that is exactly one template has that value's JSON type.
/// </para>
/// <para>
/// An operand that doesn't resolve is an error, never false: a write skipped because of a typo
/// would otherwise read as a wisp that succeeded. Only <c>exists</c> asks whether something is there.
/// </para>
/// </summary>
internal static partial class WispCondition
{
    /// <summary><see cref="WispStepResult.SkipReason"/> of a step whose <c>when</c> was false.</summary>
    internal const string SkippedByWhen = "when";

    /// <summary><see cref="WispStepResult.SkipReason"/> of a step an earlier step's <c>on_failure: skip_to</c> jumped over.</summary>
    internal const string SkippedByOnFailure = "on_failure";

    private const int MaxDepth = 16;

    private static readonly HashSet<string> Comparisons = new(StringComparer.Ordinal) { "eq", "ne", "gt", "gte", "lt", "lte" };

    private const string Operators = "eq, ne, gt, gte, lt, lte, in, contains, exists, empty, ran, and, or, not";

    // ── Checked before any step runs ─────────────────────────────────────────

    /// <summary>
    /// Checks every step's <c>when</c> for mistakes that don't depend on what the steps return: an
    /// unknown operator, the wrong number of operands, a reference to a step that isn't earlier,
    /// an element template on a step that doesn't iterate.
    /// </summary>
    /// <returns>Null when every condition is well formed; otherwise a Structural error and its step.</returns>
    public static WispStepError? Validate(WispDefinition definition, out int failedStepIndex)
    {
        failedStepIndex = 0;
        for (var i = 0; i < definition.Steps.Count; i++)
        {
            var step = definition.Steps[i];
            if (step.When is not { } when)
                continue;

            var earlier = definition.Steps.Take(i).Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (ValidateCondition(when, step, earlier, depth: 0) is { } problem)
            {
                failedStepIndex = i;
                return new WispStepError
                {
                    Category = FailureCategory.Structural,
                    Message = $"Step '{step.Id}' has an invalid 'when': {problem}"
                };
            }
        }
        return null;
    }

    internal static string? ValidateCondition(JsonElement condition, WispStep step, HashSet<string> earlier, int depth)
    {
        if (depth > MaxDepth)
            return "it is nested too deeply.";
        if (!TryReadOperator(condition, out var op, out var argument, out var shapeError))
            return shapeError;

        switch (op)
        {
            case "and" or "or":
                if (argument.ValueKind != JsonValueKind.Array || argument.GetArrayLength() == 0)
                    return $"'{op}' takes a list of one or more conditions.";
                foreach (var inner in argument.EnumerateArray())
                {
                    if (ValidateCondition(inner, step, earlier, depth + 1) is { } problem)
                        return problem;
                }
                return null;

            case "not":
                return ValidateCondition(argument, step, earlier, depth + 1);

            case "ran":
                if (argument.ValueKind != JsonValueKind.String)
                    return "'ran' takes the id of an earlier step, as a string.";
                return earlier.Contains(argument.GetString()!)
                    ? null
                    : $"'ran' names step '{argument.GetString()}', which is not an earlier step of this wisp.";

            case "exists" or "empty":
                return TryOneOperand(op, argument, out var single, out var arity)
                    ? ValidateOperand(single, step, earlier)
                    : arity;

            default:
                if (argument.ValueKind != JsonValueKind.Array || argument.GetArrayLength() != 2)
                    return $"'{op}' takes a list of exactly two operands, e.g. {{ \"{op}\": [\"{{{{steps.<id>.result.<field>}}}}\", <value>] }}.";
                foreach (var operand in argument.EnumerateArray())
                {
                    if (ValidateOperand(operand, step, earlier) is { } problem)
                        return problem;
                }
                return null;
        }
    }

    internal static string? ValidateOperand(JsonElement operand, WispStep step, HashSet<string> earlier)
    {
        // An operand is a value, not an expression. An object that looks like an operator would
        // be compared as that literal object, and quietly never match.
        if (operand.ValueKind == JsonValueKind.Object)
        {
            if (WispValue.IsLiteral(operand, out _))
                return null; // an input: used as it is
            var members = operand.EnumerateObject().ToList();
            if (members.Count == 1 && (IsOperator(members[0].Name) || members[0].Name is "coalesce" or "count" or "first"))
                return $"'{members[0].Name}' can't be used inside an operand. Compute it in a Set step first " +
                       $"(\"mode\": \"Set\", \"value\": {{ \"{members[0].Name}\": ... }}) and compare {{{{steps.<that id>.result}}}}.";
            return null;
        }
        if (operand.ValueKind != JsonValueKind.String)
            return null;

        var text = operand.GetString()!;
        foreach (Match reference in StepReferencePattern().Matches(text))
        {
            var id = reference.Groups["step"].Value;
            if (!earlier.Contains(id))
                return $"it reads step '{id}', which is not an earlier step of this wisp.";
        }

        if (!step.IsIterated && ElementPattern(step.As).IsMatch(text))
            return "it reads {{item}}, but the step has no 'for_each', so there is no current item.";

        // Anything else in double braces is a template that will never resolve. Left alone it
        // would be compared as the text it was written as, and the step skipped or run on that.
        foreach (Match written in BracedPattern().Matches(text))
        {
            if (GatewayRouter.TryParseForEachSource(written.Value, out _, out _))
                continue;
            if (step.IsIterated && ElementPattern(step.As).Match(written.Value) is { Success: true } element
                && element.Length == written.Length)
                continue;
            return $"{written.Value} is not a template a condition can read. Use {{{{steps.<id>.result}}}} or " +
                   "{{steps.<id>.result.<field>}} of an earlier step" +
                   (step.IsIterated ? ", or {{item.<field>}} of the current item" : "") + ": no spaces, no array indexes.";
        }
        return null;
    }

    private static bool TryReadOperator(JsonElement condition, out string op, out JsonElement argument, out string? error)
    {
        op = "";
        argument = default;
        error = null;

        if (condition.ValueKind != JsonValueKind.Object)
        {
            error = $"a condition is an object with one operator ({Operators}); got a JSON {Kind(condition)}." +
                    (condition.ValueKind is JsonValueKind.String or JsonValueKind.True or JsonValueKind.False
                        ? " To test a value for true, write { \"eq\": [\"{{steps.<id>.result.<field>}}\", true] }."
                        : "");
            return false;
        }

        var properties = condition.EnumerateObject().ToList();
        if (properties.Count != 1)
        {
            error = $"a condition has exactly one operator; got {properties.Count}. Combine conditions with 'and' or 'or'.";
            return false;
        }

        op = properties[0].Name;
        argument = properties[0].Value;
        if (IsOperator(op))
            return true;

        if (op == WispValue.LiteralMarker)
        {
            error = "a condition can't be taken from an input: inputs are literal values. Write the condition in the step " +
                    "and compare the input in it, e.g. { \"eq\": [\"{{inputs.<name>}}\", true] }.";
            return false;
        }

        error = $"'{op}' is not an operator. The operators are: {Operators}.";
        return false;
    }

    // ── Evaluated when the step is reached ───────────────────────────────────

    /// <summary>Whether <paramref name="when"/> reads the current <c>for_each</c> element, so it is evaluated per element.</summary>
    public static bool ReadsElement(JsonElement when, string? alias) => ElementPattern(alias).IsMatch(when.GetRawText());

    /// <summary>
    /// Evaluates <paramref name="condition"/>. Returns null, with <paramref name="error"/> set,
    /// when it can't be decided: an operand that doesn't resolve, or values that can't be compared.
    /// </summary>
    public static bool? Evaluate(
        JsonElement condition,
        IReadOnlyDictionary<string, WispStepResult> priorResults,
        ForEachItem? item,
        out string? error) => Evaluate(condition, new Scope(priorResults, item), 0, out error);

    private sealed record Scope(IReadOnlyDictionary<string, WispStepResult> Prior, ForEachItem? Item);

    /// <summary>Whether <paramref name="name"/> is a condition operator.</summary>
    internal static bool IsOperator(string name) =>
        name is "and" or "or" or "not" or "ran" or "exists" or "empty" or "in" or "contains" || Comparisons.Contains(name);

    /// <summary>
    /// An operand's value outside a <c>for_each</c> element: a literal, or what a template names
    /// (a string that is exactly one template has that value's JSON type). False, with
    /// <paramref name="error"/> set, when a template doesn't resolve.
    /// </summary>
    internal static bool TryResolveOperand(
        JsonElement operand, IReadOnlyDictionary<string, WispStepResult> priorResults, out JsonElement value, out string? error) =>
        Resolve(operand, new Scope(priorResults, null), out value, out error);

    /// <summary>
    /// For a <c>for_each</c> step's guard that reads the element: whether it is already false
    /// whatever the element is, so the whole step is skipped before its source list is resolved.
    /// That is what lets one guard both require the source step to have run and filter the
    /// elements: <c>{ "and": [ { "ran": "list" }, { "eq": ["{{item.unread}}", true] } ] }</c>.
    /// </summary>
    public static bool IsFalseForEveryElement(
        JsonElement when, IReadOnlyDictionary<string, WispStepResult> priorResults, string? alias) =>
        Partial(when, new Scope(priorResults, null), alias, 0) == Known.False;

    private enum Known { True, False, DependsOnElement, Undecided }

    // The condition with every part that reads the element left open. A part that can't be
    // decided for another reason is Undecided, and stops there: the per-element evaluation
    // reports it, in the order it would have been reached.
    private static Known Partial(JsonElement condition, Scope scope, string? alias, int depth)
    {
        if (depth > MaxDepth || !TryReadOperator(condition, out var op, out var argument, out _))
            return Known.Undecided;

        switch (op)
        {
            case "and" or "or" when argument.ValueKind == JsonValueKind.Array:
                var decides = op == "and" ? Known.False : Known.True;
                var open = false;
                foreach (var inner in argument.EnumerateArray())
                {
                    var part = Partial(inner, scope, alias, depth + 1);
                    if (part == decides || part == Known.Undecided)
                        return part;
                    open |= part == Known.DependsOnElement;
                }
                return open ? Known.DependsOnElement : (op == "and" ? Known.True : Known.False);

            case "not":
                return Partial(argument, scope, alias, depth + 1) switch
                {
                    Known.True => Known.False,
                    Known.False => Known.True,
                    var other => other
                };
        }

        if (ElementPattern(alias).IsMatch(argument.GetRawText()))
            return Known.DependsOnElement;
        return Evaluate(condition, scope, depth, out _) switch
        {
            true => Known.True,
            false => Known.False,
            null => Known.Undecided
        };
    }

    private static bool? Evaluate(JsonElement condition, Scope scope, int depth, out string? error)
    {
        if (depth > MaxDepth)
        {
            error = "the condition is nested too deeply.";
            return null;
        }
        if (!TryReadOperator(condition, out var op, out var argument, out error))
            return null;

        switch (op)
        {
            case "and" or "or":
                if (argument.ValueKind != JsonValueKind.Array)
                {
                    error = $"'{op}' takes a list of conditions.";
                    return null;
                }
                // Left to right, stopping once the answer is known, so "that step ran, and its
                // result is X" is false, not an error, when the step didn't run. A mistake in a
                // branch that isn't reached is still caught up front by Validate where it can be.
                foreach (var inner in argument.EnumerateArray())
                {
                    if (Evaluate(inner, scope, depth + 1, out error) is not { } verdict)
                        return null;
                    if (verdict != (op == "and"))
                        return verdict;
                }
                return op == "and";

            case "not":
                return Evaluate(argument, scope, depth + 1, out error) is { } negated ? !negated : null;

            case "ran":
                return argument.ValueKind == JsonValueKind.String
                       && scope.Prior.TryGetValue(argument.GetString()!, out var step)
                       && step is { IsSuccess: true, WasSkipped: false };

            case "exists":
                if (!TryOneOperand(op, argument, out var asked, out error))
                    return null;
                return Resolve(asked, scope, out var existing, out _) && existing.ValueKind != JsonValueKind.Null;

            case "empty":
                if (!TryOneOperand(op, argument, out var tested, out error) || !Resolve(tested, scope, out var value, out error))
                    return null;
                return value.ValueKind switch
                {
                    JsonValueKind.Null => true,
                    JsonValueKind.String => string.IsNullOrWhiteSpace(value.GetString()),
                    JsonValueKind.Array => value.GetArrayLength() == 0,
                    JsonValueKind.Object => !value.EnumerateObject().Any(),
                    _ => false
                };
        }

        if (argument.ValueKind != JsonValueKind.Array || argument.GetArrayLength() != 2)
        {
            error = $"'{op}' takes a list of exactly two operands.";
            return null;
        }
        if (!Resolve(argument[0], scope, out var left, out error) || !Resolve(argument[1], scope, out var right, out error))
            return null;

        switch (op)
        {
            case "eq":
                return LooseEquals(left, right);
            case "ne":
                return !LooseEquals(left, right);

            case "in":
                if (right.ValueKind != JsonValueKind.Array)
                {
                    error = $"'in' needs a list as its second operand; got a JSON {Kind(right)}.";
                    return null;
                }
                return right.EnumerateArray().Any(candidate => LooseEquals(left, candidate));

            case "contains":
                switch (left.ValueKind)
                {
                    case JsonValueKind.Array:
                        return left.EnumerateArray().Any(candidate => LooseEquals(candidate, right));
                    case JsonValueKind.String when right.ValueKind == JsonValueKind.String:
                        return left.GetString()!.Contains(right.GetString()!, StringComparison.Ordinal);
                    default:
                        error = $"'contains' needs a list, or text and the text to find in it; got a JSON {Kind(left)} and a JSON {Kind(right)}.";
                        return null;
                }

            default: // gt gte lt lte
                if (Order(left, right) is not { } order)
                {
                    error = $"'{op}' can't order a JSON {Kind(left)} and a JSON {Kind(right)}: it compares two numbers or two strings.";
                    return null;
                }
                return op switch
                {
                    "gt" => order > 0,
                    "gte" => order >= 0,
                    "lt" => order < 0,
                    _ => order <= 0
                };
        }
    }

    // exists, empty, count and first take one operand. Every other operator takes a list, so a
    // template wrapped in a one-element list is read as that operand; taken as a literal list it
    // would make exists always true.
    internal static bool TryOneOperand(string op, JsonElement argument, out JsonElement operand, out string? error)
    {
        operand = argument;
        error = null;
        if (argument.ValueKind != JsonValueKind.Array)
            return true;

        // A list here is one of two things. Written by the author around a template, it is the
        // operand wrapped the way every other operator takes its operands. Without a template in
        // it, it is a literal list — typically an input that was filled in — and is the operand
        // itself: { "count": "{{inputs.accounts}}" } must count the accounts.
        var templates = argument.EnumerateArray()
            .Count(e => e.ValueKind == JsonValueKind.String && e.GetString()!.Contains("{{", StringComparison.Ordinal));
        if (templates == 0)
            return true;
        if (templates == 1 && argument.GetArrayLength() == 1)
        {
            operand = argument[0];
            return true;
        }
        error = $"'{op}' takes one operand, e.g. {{ \"{op}\": \"{{{{steps.<id>.result.<field>}}}}\" }}; got a list of {argument.GetArrayLength()}.";
        return false;
    }

    // An operand's value: a literal, or what a template names. A string that is exactly one
    // template has that value's own JSON type; one with templates inside other text is text.
    private static bool Resolve(JsonElement operand, Scope scope, out JsonElement value, out string? error)
    {
        value = operand;
        error = null;
        if (WispValue.IsLiteral(operand, out var literal))
        {
            value = literal;
            return true;
        }
        if (operand.ValueKind != JsonValueKind.String)
            return true;

        var text = operand.GetString()!;
        if (GatewayRouter.TryParseForEachSource(text, out var stepId, out var path))
            return ResolveStep(stepId, path, scope, out value, out error);

        if (WholeNamePattern().Match(text) is { Success: true } named && scope.Item is { } item)
        {
            var name = named.Groups["name"].Value;
            var itemPath = named.Groups["path"].Success ? named.Groups["path"].Value : null;
            if (name == GatewayRouter.ItemIndexName && itemPath is null)
            {
                value = JsonSerializer.SerializeToElement(item.Index);
                return true;
            }
            if (item.Matches(name))
            {
                if (GatewayRouter.TryNavigate(item.Value, itemPath, out value))
                    return true;
                error = $"{text} was not found in the current item, which is {Describe(item.Value)}.";
                return false;
            }
        }

        if (!text.Contains("{{", StringComparison.Ordinal))
            return true;

        // Templates inside other text: filled as text. Anything in double braces that is still
        // there as written didn't resolve; text that came from a step's output is not looked at.
        var filled = GatewayRouter.ResolvePlainTextTemplates(text, scope.Prior, scope.Item);
        foreach (Match left in BracedPattern().Matches(text))
        {
            if (filled.Contains(left.Value, StringComparison.Ordinal))
            {
                error = $"{left.Value} did not resolve.";
                return false;
            }
        }
        value = JsonSerializer.SerializeToElement(filled);
        return true;
    }

    private static bool ResolveStep(string stepId, string? path, Scope scope, out JsonElement value, out string? error)
    {
        value = default;
        var reference = path is null ? $"{{{{steps.{stepId}.result}}}}" : $"{{{{steps.{stepId}.result.{path}}}}}";

        if (!scope.Prior.TryGetValue(stepId, out var step))
        {
            error = $"{reference} reads step '{stepId}', which has not run.";
            return false;
        }
        if (step.WasSkipped)
        {
            error = $"{reference} reads step '{stepId}', which was skipped. Test for that first: {{ \"ran\": \"{stepId}\" }}.";
            return false;
        }
        if (!step.IsSuccess)
        {
            error = $"{reference} reads step '{stepId}', which failed. Test for that first: {{ \"ran\": \"{stepId}\" }}.";
            return false;
        }

        // A Set step's value is read as computed, not guessed back from its result text.
        if (step.ComputedValue is { } computed)
        {
            if (GatewayRouter.TryNavigate(computed, path, out value))
            {
                error = null;
                return true;
            }
            error = $"{reference} was not found in step '{stepId}''s value, which is {Describe(computed)}.";
            return false;
        }

        var content = step.Content ?? "";
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(content);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            if (path is null)
            {
                // Plain text output, without the whitespace around it: a script's stdout ends
                // with a newline, and "yes\n" must still equal "yes".
                value = JsonSerializer.SerializeToElement(content.Trim());
                error = null;
                return true;
            }
            error = $"{reference} needs step '{stepId}' to return JSON, but it returned plain text.";
            return false;
        }

        if (GatewayRouter.TryNavigate(root, path, out value))
        {
            error = null;
            return true;
        }
        error = $"{reference} was not found in step '{stepId}''s output, which is {Describe(root)}.";
        return false;
    }

    // Equal as JSON values, except that a number and a numeric string, or a boolean and "true" /
    // "false", compare by value: tools return counts and flags as text often enough.
    private static bool LooseEquals(JsonElement left, JsonElement right)
    {
        if (TryNumber(left, out var a) && TryNumber(right, out var b)
            && (left.ValueKind == JsonValueKind.Number || right.ValueKind == JsonValueKind.Number))
            return a == b;

        if (TryBoolean(left, out var x) && TryBoolean(right, out var y)
            && (left.ValueKind is JsonValueKind.True or JsonValueKind.False || right.ValueKind is JsonValueKind.True or JsonValueKind.False))
            return x == y;

        return JsonElement.DeepEquals(left, right);
    }

    private static int? Order(JsonElement left, JsonElement right)
    {
        if (TryNumber(left, out var a) && TryNumber(right, out var b)
            && (left.ValueKind == JsonValueKind.Number || right.ValueKind == JsonValueKind.Number))
            return a.CompareTo(b);

        if (left.ValueKind == JsonValueKind.String && right.ValueKind == JsonValueKind.String)
            return Math.Sign(string.CompareOrdinal(left.GetString(), right.GetString()));

        return null;
    }

    private static bool TryNumber(JsonElement element, out decimal number)
    {
        number = 0;
        return element.ValueKind switch
        {
            JsonValueKind.Number => element.TryGetDecimal(out number),
            JsonValueKind.String => decimal.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number),
            _ => false
        };
    }

    private static bool TryBoolean(JsonElement element, out bool flag)
    {
        flag = element.ValueKind == JsonValueKind.True;
        return element.ValueKind switch
        {
            JsonValueKind.True or JsonValueKind.False => true,
            JsonValueKind.String => bool.TryParse(element.GetString(), out flag),
            _ => false
        };
    }

    // ── Steps that depend on a skipped step ──────────────────────────────────

    /// <summary>
    /// The error for a step about to run that uses the output of a step its <c>when</c> skipped.
    /// There is nothing to substitute, and running the step on an empty value could do the wrong
    /// thing quietly, so it fails and says how to guard it.
    /// </summary>
    public static WispStepError? SkippedDependency(
        WispStep step, WispDefinition definition, IReadOnlyDictionary<string, WispStepResult> priorResults)
    {
        // input_from can name a step's output_to file directly. With that step skipped, the file
        // is whatever an earlier run left on the shared volume.
        if (!string.IsNullOrWhiteSpace(step.InputFrom))
        {
            var producer = definition.Steps.FirstOrDefault(s =>
                !string.IsNullOrEmpty(s.OutputTo)
                && string.Equals(s.OutputTo, step.InputFrom, StringComparison.OrdinalIgnoreCase)
                && priorResults.TryGetValue(s.Id, out var produced) && produced.SkipReason == SkippedByWhen);
            if (producer is not null)
                return new WispStepError
                {
                    Category = FailureCategory.Structural,
                    Message = $"Step '{step.Id}' reads '{step.InputFrom}', the output file of step '{producer.Id}', but that step was skipped " +
                              $"by its 'when', so the file is not from this run. Give this step a guard too, e.g. \"when\": {{ \"ran\": \"{producer.Id}\" }}."
                };
        }

        var texts = new[]
        {
            step.ResolvedParams?.GetRawText(), step.Metadata?.GetRawText(), step.Message, step.InputFrom, step.ForEach
        };

        foreach (var text in texts)
        {
            foreach (Match reference in StepReferencePattern().Matches(text ?? ""))
            {
                var id = reference.Groups["step"].Value;
                if (priorResults.TryGetValue(id, out var prior) && prior.SkipReason == SkippedByWhen)
                    return new WispStepError
                    {
                        Category = FailureCategory.Structural,
                        Message = $"Step '{step.Id}' uses {reference.Value}...}}}}, but step '{id}' was skipped by its 'when', so there is no result. " +
                                  $"Give this step a guard too, e.g. \"when\": {{ \"ran\": \"{id}\" }}."
                    };
            }
        }
        return null;
    }

    private static string Describe(JsonElement element) => element.ValueKind == JsonValueKind.Object
        ? "an object with fields: " + (string.Join(", ", element.EnumerateObject().Select(p => p.Name).Take(20)) is { Length: > 0 } fields ? fields : "(none)")
        : $"a JSON {Kind(element)}";

    internal static string Kind(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.True or JsonValueKind.False => "boolean",
        _ => element.ValueKind.ToString().ToLowerInvariant()
    };

    // {{item...}}, {{item_index}} or {{<alias>...}}.
    private static Regex ElementPattern(string? alias)
    {
        if (string.IsNullOrEmpty(alias))
            return ItemPattern();

        // Aliases are names a model chooses, so the cache is bounded: past the cap it starts over.
        if (AliasPatterns.Count >= MaxAliasPatterns)
            AliasPatterns.Clear();
        return AliasPatterns.GetOrAdd(alias, static a => new Regex(
            @"\{\{(?:item|item_index|" + Regex.Escape(a) + @")(?:\.[a-zA-Z0-9_\-.]+)?\}\}", RegexOptions.CultureInvariant));
    }

    private const int MaxAliasPatterns = 256;

    // One pattern per alias, not one per element evaluated. Aliases are short identifiers the
    // step validator has already checked, and there are few of them.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Regex> AliasPatterns = new(StringComparer.Ordinal);

    [GeneratedRegex(@"\{\{steps\.(?<step>[a-zA-Z0-9_\-]+)\.(?:result|output_to)")]
    internal static partial Regex StepReferencePattern();

    [GeneratedRegex(@"\{\{(?:item|item_index)(?:\.[a-zA-Z0-9_\-.]+)?\}\}")]
    private static partial Regex ItemPattern();

    // Anything written in double braces, valid template or not.
    [GeneratedRegex(@"\{\{[^{}]*\}\}")]
    private static partial Regex BracedPattern();

    [GeneratedRegex(@"^\s*\{\{(?<name>[a-zA-Z_][a-zA-Z0-9_]*)(?:\.(?<path>[a-zA-Z0-9_\-.]+))?\}\}\s*$")]
    private static partial Regex WholeNamePattern();
}
