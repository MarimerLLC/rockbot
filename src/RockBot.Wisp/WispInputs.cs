using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RockBot.Wisp;

/// <summary>
/// A wisp's <c>inputs</c> (#899): named values supplied with the definition and referenced from
/// its steps as <c>{{inputs.name}}</c> / <c>{{inputs.name.a.b}}</c>. A saved wisp keeps the values
/// that change between runs in that one block, so reusing it means changing <c>inputs</c>, not
/// re-authoring step params.
/// <para>
/// Inputs are known before anything runs, so they are filled in once, up front, and a reference
/// that doesn't resolve fails the wisp before its first step. Step and <c>for_each</c> templates
/// are resolved later, per step, by <see cref="GatewayRouter"/>.
/// </para>
/// </summary>
internal static partial class WispInputs
{
    /// <summary>The template name of a wisp's inputs.</summary>
    internal const string Name = "inputs";

    /// <summary>
    /// Fills every input reference in <paramref name="definition"/>'s steps.
    /// </summary>
    /// <param name="expanded">The definition to run: a copy with the references filled, or
    /// <paramref name="definition"/> itself when it has none.</param>
    /// <param name="failedStepIndex">On failure, the step the error belongs to (the first step
    /// when it is about the <c>inputs</c> block itself).</param>
    /// <returns>Null on success; otherwise a <see cref="FailureCategory.Structural"/> error.</returns>
    public static WispStepError? TryExpand(
        WispDefinition definition, out WispDefinition expanded, out int failedStepIndex)
    {
        expanded = definition;
        failedStepIndex = 0;

        if (definition.Inputs is not { } inputs || inputs.ValueKind == JsonValueKind.Null)
            return CheckNoReferences(definition, out failedStepIndex);

        if (inputs.ValueKind != JsonValueKind.Object)
            return Error($"'inputs' must be a JSON object of name → value; got a JSON {Kind(inputs)}.");

        foreach (var input in inputs.EnumerateObject())
        {
            if (!InputNamePattern().IsMatch(input.Name))
                return Error($"Input name '{input.Name}' can't be referenced: use letters, digits, '_' or '-' only.");
            if (FindTemplate(input.Value) is { } template)
                return Error($"Input '{input.Name}' contains the template {template}. Input values are literal: " +
                             "they are never read as templates. Put the template in the step that needs it.");
        }

        var steps = new List<WispStep>(definition.Steps.Count);
        var changed = false;
        for (var i = 0; i < definition.Steps.Count; i++)
        {
            var step = definition.Steps[i];
            var context = new Expansion(inputs);
            var filled = step with
            {
                Params = context.Json(step.Params),
                Input = context.Json(step.Input),
                Arguments = context.Json(step.Arguments),
                Metadata = context.Json(step.Metadata),
                Message = context.Text(step.Message),
                Prompt = context.Text(step.Prompt),
                InputFrom = context.Text(step.InputFrom),
                OutputTo = context.Text(step.OutputTo)
            };

            if (context.Unresolved is { } reference)
            {
                failedStepIndex = i;
                return Error($"Step '{step.Id}' references {reference}, which is not in this wisp's inputs. " +
                             $"The inputs are: {Describe(inputs)}.");
            }

            changed |= context.Changed;
            steps.Add(context.Changed ? filled : step);
        }

        if (changed)
            expanded = definition with { Steps = steps };
        return null;
    }

    /// <summary>The sorted input names, or null when the wisp has none: its part of the shape hash.</summary>
    public static IReadOnlyList<string>? Names(WispDefinition definition)
    {
        if (definition.Inputs is not { ValueKind: JsonValueKind.Object } inputs)
            return null;

        var names = inputs.EnumerateObject().Select(p => p.Name).ToList();
        if (names.Count == 0)
            return null;
        names.Sort(StringComparer.Ordinal);
        return names;
    }

    // A wisp without inputs must not reference one: the reference would reach the tool as literal
    // text. A script's source is left alone, since it may hold {{...}} for its own template engine
    // (Jinja, Handlebars), as ForEachStepValidator does for {{item}}.
    private static WispStepError? CheckNoReferences(WispDefinition definition, out int failedStepIndex)
    {
        failedStepIndex = 0;
        for (var i = 0; i < definition.Steps.Count; i++)
        {
            var step = definition.Steps[i];
            var texts = new List<string?> { step.Metadata?.GetRawText(), step.Message, step.Prompt, step.InputFrom, step.OutputTo };
            if (step.Gateway != GatewayType.Script)
            {
                texts.Add(step.Params?.GetRawText());
                texts.Add(step.Input?.GetRawText());
                texts.Add(step.Arguments?.GetRawText());
            }

            foreach (var text in texts)
            {
                if (text is not null && ReferencePattern().Match(text) is { Success: true } match)
                {
                    failedStepIndex = i;
                    return Error($"Step '{step.Id}' references {match.Value}, but this wisp has no 'inputs'. " +
                                 "Add a top-level \"inputs\": { ... } object with that value, or write the value in the step.");
                }
            }
        }
        return null;
    }

    /// <summary>One step's expansion: what it filled, and the first reference it couldn't.</summary>
    private sealed class Expansion(JsonElement inputs)
    {
        public bool Changed { get; private set; }
        public string? Unresolved { get; private set; }

        public string? Text(string? text)
        {
            if (text is null || !text.Contains("{{" + Name, StringComparison.Ordinal))
                return text;

            var result = ReferencePattern().Replace(text, match =>
                TryResolve(match, out var value) ? GatewayRouter.ElementText(value) : match.Value);
            Changed |= result != text;
            return result;
        }

        public JsonElement? Json(JsonElement? element)
        {
            // Left as it is when it holds no reference, so an untouched step keeps its exact JSON.
            if (element is not { } value || !value.GetRawText().Contains("{{" + Name, StringComparison.Ordinal))
                return element;

            var before = Changed;
            Changed = false;
            var node = Node(JsonNode.Parse(value.GetRawText()));
            var touched = Changed;
            Changed |= before;
            return touched ? JsonSerializer.SerializeToElement(node) : element;
        }

        private JsonNode? Node(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    var filledObject = new JsonObject();
                    foreach (var (key, child) in obj)
                        filledObject[key] = Node(child);
                    return filledObject;

                case JsonArray array:
                    var filledArray = new JsonArray();
                    foreach (var child in array)
                        filledArray.Add(Node(child));
                    return filledArray;

                case JsonValue scalar when scalar.TryGetValue<string>(out var text):
                    // A string that is exactly one reference takes the input's own JSON type, so a
                    // number stays a number and a list stays a list.
                    if (WholeReferencePattern().Match(text) is { Success: true } whole)
                    {
                        if (!TryResolve(whole, out var typed))
                            return JsonValue.Create(text);
                        Changed = true;
                        return typed.ValueKind == JsonValueKind.Null ? null : JsonNode.Parse(typed.GetRawText());
                    }
                    return JsonValue.Create(Text(text));

                default:
                    return node?.DeepClone();
            }
        }

        private bool TryResolve(Match match, out JsonElement value)
        {
            var path = match.Groups["path"].Success ? match.Groups["path"].Value : null;
            if (GatewayRouter.TryNavigate(inputs, path, out value))
                return true;

            Unresolved ??= match.Value;
            return false;
        }
    }

    // The first wisp template inside an input value, searching strings at any depth.
    private static string? FindTemplate(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return TemplateInValuePattern().Match(value.GetString() ?? "") is { Success: true } match
                    ? match.Value
                    : null;
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                {
                    if (FindTemplate(property.Value) is { } found)
                        return found;
                }
                return null;
            case JsonValueKind.Array:
                foreach (var element in value.EnumerateArray())
                {
                    if (FindTemplate(element) is { } found)
                        return found;
                }
                return null;
            default:
                return null;
        }
    }

    private static string Describe(JsonElement inputs)
    {
        var names = inputs.EnumerateObject().Select(p => $"{p.Name} ({Kind(p.Value)})").Take(20).ToList();
        return names.Count > 0 ? string.Join(", ", names) : "(none)";
    }

    private static string Kind(JsonElement element) => element.ValueKind.ToString().ToLowerInvariant();

    private static WispStepError Error(string message) => new()
    {
        Category = FailureCategory.Structural,
        Message = message
    };

    [GeneratedRegex(@"\{\{inputs(?:\.(?<path>[a-zA-Z0-9_\-.]+))?\}\}")]
    private static partial Regex ReferencePattern();

    [GeneratedRegex(@"^\{\{inputs(?:\.(?<path>[a-zA-Z0-9_\-.]+))?\}\}$")]
    private static partial Regex WholeReferencePattern();

    [GeneratedRegex(@"^[a-zA-Z0-9_\-]+$")]
    private static partial Regex InputNamePattern();

    // What the step resolver would act on: a step result, an input, or a for_each element.
    [GeneratedRegex(@"\{\{(?:steps\.[a-zA-Z0-9_\-]+\.(?:result|output_to)|inputs|item|item_index)(?:\.[a-zA-Z0-9_\-.]+)?\}\}")]
    private static partial Regex TemplateInValuePattern();
}
