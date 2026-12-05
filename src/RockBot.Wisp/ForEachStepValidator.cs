using System.Text.Json;
using System.Text.RegularExpressions;

namespace RockBot.Wisp;

/// <summary>
/// Structural checks for <c>for_each</c> steps (#779) that the JSON schema in
/// <see cref="WispToolRegistrar"/> can't express. Every failure is
/// <see cref="FailureCategory.Structural"/>: an authoring mistake that no amount of retrying the
/// same definition fixes. Runs before the step does any work, like <see cref="A2AStepValidator"/>.
/// </summary>
internal static partial class ForEachStepValidator
{
    private static readonly HashSet<string> ReservedAliases = new(StringComparer.Ordinal)
    {
        "steps", GatewayRouter.ItemIndexName, WispInputs.Name
    };

    /// <param name="step">The step about to run.</param>
    /// <param name="index">Its position in <paramref name="definition"/>.</param>
    /// <param name="definition">The wisp, so a <c>for_each</c> source can be checked to be an
    /// earlier step.</param>
    public static WispStepError? Validate(WispStep step, int index, WispDefinition definition)
    {
        if (!step.IsIterated)
            return ValidateNonIterated(step);

        if (step.Mode != StepMode.Direct)
            return Error(step.Mode == StepMode.Set
                ? "'for_each' is only supported on Direct steps. A Set step computes one value; to work on a list, " +
                  "use 'count' or 'first', or a for_each Direct step."
                : "'for_each' is only supported on Direct steps. An LLM step can't be fanned out; " +
                  "make the per-item call a Direct step, or let one LLM step handle the whole list.");

        // invoke_agent refuses a dispatch while the session already has an agent task pending, and
        // a dispatch returns before the remote task finishes, so every item after the first would
        // be refused. Each item can't take its own session: the result is routed back by it.
        if (step.Gateway == GatewayType.A2A)
            return Error("'for_each' isn't supported on A2A steps: invoke_agent allows one pending agent task " +
                         "per session, so every item after the first would be refused while the first is still " +
                         "running. Send the agent the whole list in one message, or have the parent agent " +
                         "invoke it once per item, waiting for each result.");

        if (!GatewayRouter.TryParseForEachSource(step.ForEach, out var sourceId, out var sourcePath))
            return Error($"'for_each' must be a single {{{{steps.<id>.result}}}} or {{{{steps.<id>.result.<path>}}}} " +
                         $"template naming the array to iterate; got '{step.ForEach}'.");

        var sourceIndex = -1;
        for (var i = 0; i < definition.Steps.Count; i++)
        {
            if (string.Equals(definition.Steps[i].Id, sourceId, StringComparison.OrdinalIgnoreCase))
            {
                sourceIndex = i;
                break;
            }
        }

        if (sourceIndex < 0)
            return Error($"'for_each' references step '{sourceId}', which is not a step in this wisp.");
        if (sourceIndex >= index)
            return Error($"'for_each' references step '{sourceId}', which does not run before step '{step.Id}'. " +
                         "The source must be an earlier step.");

        // #899: iterating another for_each step's whole result. Its elements are that step's
        // entries, whose shape is known here, so a template that can't match one is caught now.
        if (sourcePath is null && definition.Steps[sourceIndex].IsIterated
            && ChainedTemplateProblem(step, definition.Steps[sourceIndex]) is { } chained)
            return Error(chained);

        if (step.As is { } alias)
        {
            if (!IdentifierPattern().IsMatch(alias))
                return Error($"'as' must be a simple name (letters, digits, underscore; not starting with a digit); got '{alias}'.");
            if (ReservedAliases.Contains(alias))
                return Error($"'as' cannot be '{alias}', which is a reserved template name.");
        }

        if (step.OnItemFailure is { } onItemFailure
            && !string.Equals(onItemFailure, "continue", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(onItemFailure, "abort", StringComparison.OrdinalIgnoreCase))
            return Error($"'on_item_failure' must be 'continue' or 'abort'; got '{onItemFailure}'.");

        if (step.Carry is { } carry && CarryProblem(carry) is { } carryProblem)
            return Error(carryProblem);

        if (step.MaxItems is < 1)
            return Error($"'max_items' must be at least 1; got {step.MaxItems}.");
        if (step.Concurrency is < 1)
            return Error($"'concurrency' must be at least 1; got {step.Concurrency}.");

        return null;
    }

    // A step that doesn't iterate must not carry the iteration settings or reference an element:
    // {{item}} would otherwise reach the tool as literal text.
    private static WispStepError? ValidateNonIterated(WispStep step)
    {
        var stray = new List<string>();
        if (step.As is not null) stray.Add("as");
        if (step.MaxItems is not null) stray.Add("max_items");
        if (step.Concurrency is not null) stray.Add("concurrency");
        if (step.OnItemFailure is not null) stray.Add("on_item_failure");
        if (step.Carry is not null) stray.Add("carry");
        if (stray.Count > 0)
            return Error($"Step '{step.Id}' sets {string.Join(", ", stray)} but has no 'for_each'. " +
                         "Add 'for_each' naming the array to iterate, or remove them.");

        if (ReferencesItem(step))
            return Error($"Step '{step.Id}' uses {{{{item}}}} or {{{{item_index}}}} but has no 'for_each', so there is no " +
                         "current item. Add 'for_each' naming the array to iterate over.");

        return null;
    }

    private static readonly HashSet<string> EntryFields = new(StringComparer.Ordinal)
    {
        "index", "ok", "result", "source", "error", "category", "skipped", "reason"
    };

    // The element templates of a step that iterates another for_each step's entries
    // ({ index, ok, result, source? }), checked against that shape and the first step's carry.
    private static string? ChainedTemplateProblem(WispStep step, WispStep first)
    {
        foreach (var (template, name, path) in ElementTemplates(step))
        {
            if (path is null || name == GatewayRouter.ItemIndexName)
                continue;

            var segments = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
            var field = segments[0];
            if (!EntryFields.Contains(field))
                return $"Step '{step.Id}' uses {template}, but the elements of step '{first.Id}''s result are its entries " +
                       $"({{ index, ok, result }}), not the original items. What its call returned is {{{{{name}.result.<field>}}}}; " +
                       $"to read the original item, add \"carry\" to step '{first.Id}' and use {{{{{name}.source.<field>}}}}.";

            if (field != "source")
                continue;
            if (first.Carry is not { } carry)
                return $"Step '{step.Id}' uses {template}, but step '{first.Id}' doesn't keep its source elements. " +
                       $"Add \"carry\": true (or a list of field names) to step '{first.Id}'.";
            if (carry.ValueKind == JsonValueKind.Array && segments.Length > 1
                && !carry.EnumerateArray().Any(f => f.ValueKind == JsonValueKind.String && f.GetString() == segments[1]))
                return $"Step '{step.Id}' uses {template}, but step '{first.Id}''s \"carry\" doesn't keep '{segments[1]}'. " +
                       $"Add it to that list.";
        }
        return null;
    }

    // Every {{item...}} / {{<alias>...}} / {{item_index}} a for_each step writes, in its params,
    // message and guard. A script's source is skipped: it may use braces for its own templates.
    private static IEnumerable<(string Template, string Name, string? Path)> ElementTemplates(WispStep step)
    {
        var texts = step.Gateway == GatewayType.Script
            ? new[] { step.When?.GetRawText() }
            : [step.ResolvedParams?.GetRawText(), step.Message, step.When?.GetRawText()];

        foreach (var text in texts)
        {
            foreach (Match match in NamedTemplatePattern().Matches(text ?? ""))
            {
                var name = match.Groups["name"].Value;
                if (name is GatewayRouter.ItemName or GatewayRouter.ItemIndexName
                    || (!string.IsNullOrEmpty(step.As) && name == step.As))
                    yield return (match.Value, name, match.Groups["path"].Success ? match.Groups["path"].Value : null);
            }
        }
    }

    /// <summary>
    /// The first element template of <paramref name="step"/> that doesn't resolve for
    /// <paramref name="item"/>, or null. Used for a chained for_each (#899), where every entry
    /// whose first call failed has no <c>result</c>: the template would be left as written and
    /// reach the tool as text, so that element is failed instead of called.
    /// </summary>
    internal static string? UnresolvedForElement(WispStep step, ForEachItem item)
    {
        if (step.Gateway == GatewayType.Script)
            return null;

        foreach (var text in new[] { step.ResolvedParams?.GetRawText(), step.Message })
        {
            foreach (Match match in NamedTemplatePattern().Matches(text ?? ""))
            {
                var name = match.Groups["name"].Value;
                if (name == GatewayRouter.ItemIndexName || !item.Matches(name))
                    continue;
                var path = match.Groups["path"].Success ? match.Groups["path"].Value : null;
                if (!GatewayRouter.TryNavigate(item.Value, path, out _))
                    return match.Value;
            }
        }
        return null;
    }

    // carry is true (the whole element) or a list of field names to keep.
    private static string? CarryProblem(JsonElement carry)
    {
        const string usage = "'carry' is true (keep the whole source element) or a list of its field names to keep, e.g. [\"id\", \"accountId\"]";
        switch (carry.ValueKind)
        {
            case JsonValueKind.True:
                return null;
            case JsonValueKind.Array when carry.GetArrayLength() > 0:
                foreach (var field in carry.EnumerateArray())
                {
                    if (field.ValueKind != JsonValueKind.String || !FieldNamePattern().IsMatch(field.GetString()!))
                        return $"{usage}; got {field.GetRawText()} in the list. Field names are top-level: no paths.";
                }
                return null;
            default:
                return $"{usage}; got {carry.GetRawText()}.";
        }
    }

    /// <summary>
    /// What <paramref name="carry"/> keeps of <paramref name="element"/> for its result entry: the
    /// element itself, or an object of the named fields it has. A field list on an element that
    /// isn't an object keeps the element, since it has no fields to choose from.
    /// </summary>
    internal static JsonElement Carried(JsonElement carry, JsonElement element)
    {
        if (carry.ValueKind != JsonValueKind.Array || element.ValueKind != JsonValueKind.Object)
            return element;

        var kept = new System.Text.Json.Nodes.JsonObject();
        foreach (var field in carry.EnumerateArray())
        {
            if (element.TryGetProperty(field.GetString()!, out var value))
                kept[field.GetString()!] = System.Text.Json.Nodes.JsonNode.Parse(value.GetRawText());
        }
        return JsonSerializer.SerializeToElement(kept);
    }

    private static bool ReferencesItem(WispStep step)
    {
        // A script's source may legitimately hold {{item}} for its own template engine (Jinja,
        // Handlebars), so a script step without for_each is left alone.
        if (step.Gateway == GatewayType.Script)
            return false;

        foreach (var text in new[] { step.ResolvedParams?.GetRawText(), step.Message, step.Prompt })
        {
            if (text is not null && ItemReferencePattern().IsMatch(text))
                return true;
        }
        return false;
    }

    private static WispStepError Error(string message) => new()
    {
        Category = FailureCategory.Structural,
        Message = message
    };

    [GeneratedRegex(@"^[a-zA-Z_][a-zA-Z0-9_]*$")]
    private static partial Regex IdentifierPattern();

    [GeneratedRegex(@"^[a-zA-Z0-9_\-]+$")]
    private static partial Regex FieldNamePattern();

    [GeneratedRegex(@"\{\{(?<name>[a-zA-Z_][a-zA-Z0-9_]*)(?:\.(?<path>[a-zA-Z0-9_\-.]+))?\}\}")]
    private static partial Regex NamedTemplatePattern();

    [GeneratedRegex(@"\{\{item(?:_index)?(?:\.[a-zA-Z0-9_\-.]+)?\}\}")]
    private static partial Regex ItemReferencePattern();
}
