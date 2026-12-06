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

    /// <summary>The Script gateway's source param. It is never filled: see <see cref="TryExpand"/>.</summary>
    private const string ScriptSourceParam = "script";

    /// <summary>
    /// Fills every input reference in <paramref name="definition"/>'s steps. A Script step's
    /// <c>script</c> source is left as written: it may hold <c>{{...}}</c> for its own template
    /// engine, and a value spliced into code would not be escaped for it.
    /// </summary>
    /// <param name="expanded">The definition to run: a copy with the references filled, or
    /// <paramref name="definition"/> itself when it has none.</param>
    /// <param name="failedStepIndex">On failure, the step the error belongs to (the first step
    /// when it is about the <c>inputs</c> block itself).</param>
    /// <returns>Null on success; otherwise a <see cref="FailureCategory.Structural"/> error.</returns>
    public static WispStepError? TryExpand(
        WispDefinition definition, out WispDefinition expanded, out int failedStepIndex)
    {
        try
        {
            return Expand(definition, out expanded, out failedStepIndex);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            // Params JSON the node model refuses (a duplicate property name, nesting too deep).
            // This runs outside the per-step catch, so an escape would fail the whole batch.
            expanded = definition;
            failedStepIndex = 0;
            return Error($"The wisp's inputs could not be filled: {ex.Message}");
        }
    }

    private static WispStepError? Expand(
        WispDefinition definition, out WispDefinition expanded, out int failedStepIndex)
    {
        expanded = definition;
        failedStepIndex = 0;

        // The fields that are a wisp's shape are never filled. A reference there is refused now,
        // not when its step is reached, so no earlier step has run.
        foreach (var tool in definition.Tools ?? [])
        {
            if (tool is not null && LooseReferencePattern().Match(tool) is { Success: true } inTools)
                return Error($"The wisp's 'tools' list uses {inTools.Value}, which can't be filled from inputs. Write the tool name out.");
        }

        for (var i = 0; i < definition.Steps.Count; i++)
        {
            var step = definition.Steps[i];
            failedStepIndex = i;
            foreach (var (field, text) in ShapeFields(step))
            {
                if (text is not null && LooseReferencePattern().Match(text) is { Success: true } match)
                    return Error($"Step '{step.Id}' uses {match.Value} in '{field}', which can't be filled from inputs. " +
                                 (field == "for_each"
                                     ? "for_each iterates an earlier step's result: {{steps.<id>.result.<path>}}."
                                     : "Write the value out."));
            }

            // A script's source is never filled, so one that is nothing but a reference would run
            // the placeholder as code.
            if (ScriptSourceReference(step) is { } source)
                return Error($"Step '{step.Id}' takes its 'script' from {source}, but a script's source is never filled from inputs. " +
                             "Write the script out and pass it data through \"input_data\".");

            // A near miss ({{ inputs.x }}, {{inputs.list[0]}}) is not a reference, so it would
            // reach the tool as literal text.
            foreach (var text in FillableTexts(step))
            {
                foreach (Match loose in LooseReferencePattern().Matches(text ?? ""))
                {
                    if (!WholeReferencePattern().IsMatch(loose.Value))
                        return Error($"Step '{step.Id}' has {loose.Value}, which is not a valid input reference. " +
                                     "Write {{inputs.<name>}} or {{inputs.<name>.<field>}}: no spaces, no array indexes.");
                }
            }
        }
        failedStepIndex = 0;

        if (definition.Inputs is not { } inputs || inputs.ValueKind == JsonValueKind.Null)
            return CheckNoReferences(definition, out failedStepIndex);

        if (inputs.ValueKind != JsonValueKind.Object)
            return Error($"'inputs' must be a JSON object of name → value; got a JSON {Kind(inputs)}.");

        var aliases = definition.Steps
            .Select(s => s.As)
            .Where(a => !string.IsNullOrEmpty(a))
            .ToHashSet(StringComparer.Ordinal);

        var steps = new List<WispStep>(definition.Steps.Count);
        var changed = false;
        for (var i = 0; i < definition.Steps.Count; i++)
        {
            var step = definition.Steps[i];
            var context = new Expansion(inputs, aliases,
                skipProperty: step.Gateway == GatewayType.Script ? ScriptSourceParam : null);
            WispStep filled;
            try
            {
                filled = step with
                {
                    Params = context.Params(step.Params, "params"),
                    Input = context.Params(step.Input, "input"),
                    Arguments = context.Params(step.Arguments, "arguments"),
                    Metadata = context.Json(step.Metadata),
                    When = context.Expression(step.When),
                    Value = context.Expression(step.Value),
                    Message = context.Text(step.Message),
                    Prompt = context.Text(step.Prompt),
                    InputFrom = context.JsonOrText(step.InputFrom),
                    OutputTo = context.Text(step.OutputTo),
                    SaveAs = context.Text(step.SaveAs)
                };
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
            {
                // JSON the node model refuses: a duplicate property name, nesting too deep.
                failedStepIndex = i;
                return Error($"Step '{step.Id}' has JSON that could not be filled from inputs: {ex.Message}");
            }

            if (context.Failure is { } failure)
            {
                failedStepIndex = i;
                return Error($"Step '{step.Id}' {failure}");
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
    // text. A script's params are left alone, since its source may hold {{...}} for its own
    // template engine (Jinja, Handlebars), as ForEachStepValidator does for {{item}}.
    private static WispStepError? CheckNoReferences(WispDefinition definition, out int failedStepIndex)
    {
        failedStepIndex = 0;
        for (var i = 0; i < definition.Steps.Count; i++)
        {
            var step = definition.Steps[i];
            foreach (var text in FillableTexts(step))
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

    // The text of every field of a step that inputs fill.
    private static IReadOnlyList<string?> FillableTexts(WispStep step)
    {
        var isScript = step.Gateway == GatewayType.Script;
        return
        [
            step.Metadata?.GetRawText(), step.When?.GetRawText(), step.Value?.GetRawText(), step.Message, step.Prompt, step.InputFrom, step.OutputTo, step.SaveAs,
            RawParams(step.Params, isScript), RawParams(step.Input, isScript), RawParams(step.Arguments, isScript)
        ];
    }

    // The reference a Script step's whole source consists of, if it is nothing else.
    private static string? ScriptSourceReference(WispStep step)
    {
        if (step.Gateway != GatewayType.Script)
            return null;

        foreach (var element in new[] { step.Params, step.Input, step.Arguments })
        {
            if (element is { ValueKind: JsonValueKind.Object } value
                && value.TryGetProperty(ScriptSourceParam, out var script)
                && script.ValueKind == JsonValueKind.String
                && script.GetString()!.Trim() is var source
                && LooseReferencePattern().Match(source) is { Success: true } match
                && match.Length == source.Length)
                return match.Value;
        }
        return null;
    }

    // A step's params as text to search, without a Script step's source.
    private static string? RawParams(JsonElement? element, bool isScript)
    {
        if (element is not { } value)
            return null;
        if (!isScript || value.ValueKind != JsonValueKind.Object)
            return value.GetRawText();
        return string.Concat(value.EnumerateObject()
            .Where(p => p.Name != ScriptSourceParam)
            .Select(p => p.Name + p.Value.GetRawText()));
    }

    // The fields that name what a step is and where it goes: never filled from inputs.
    private static IEnumerable<(string Field, string? Text)> ShapeFields(WispStep step) =>
    [
        ("for_each", step.ForEach), ("tool", step.Tool), ("server", step.Server), ("agent", step.Agent),
        ("skill", step.Skill), ("language", step.Language), ("as", step.As), ("on_failure.skip_to", step.OnFailure?.SkipTo),
        ("parallel", step.Parallel)
    ];

    // Every template in text that the step resolver would act on in this wisp.
    private static IEnumerable<string> Templates(string text, IReadOnlySet<string?> aliases) =>
        TemplateInValuePattern().Matches(text).Select(m => m.Value)
            .Concat(NamedTemplatePattern().Matches(text)
                .Where(m => aliases.Contains(m.Groups["name"].Value))
                .Select(m => m.Value));

    /// <summary>One step's expansion: what it filled, and the first thing it couldn't.</summary>
    private sealed class Expansion(JsonElement inputs, IReadOnlySet<string?> aliases, string? skipProperty)
    {
        public bool Changed { get; private set; }

        /// <summary>The rest of a "Step 'x' ..." error sentence, or null when everything resolved.</summary>
        public string? Failure { get; private set; }

        public string? Text(string? text)
        {
            if (text is null || !text.Contains("{{" + Name, StringComparison.Ordinal))
                return text;

            var result = ReferencePattern().Replace(text, match =>
                TryResolve(match, out var value) ? GatewayRouter.ElementText(value) : match.Value);
            Changed |= result != text;

            // A value is literal on its own, but the text around it could close a template over it
            // ("{{steps.{{inputs.id}}.result}}"). That would be read again by the step resolver.
            if (result != text)
            {
                var written = Templates(text, aliases).ToList();
                foreach (var template in Templates(result, aliases))
                {
                    if (!written.Remove(template))
                    {
                        Failure ??= $"builds the template {template} out of an input. Inputs fill values, not template names; " +
                                    "write the template out in the step.";
                        break;
                    }
                }
            }
            return result;
        }

        /// <summary>
        /// A step's params. Written as one reference (<c>"params": "{{inputs.args}}"</c>) they take
        /// the input's type, which has to be an object for the tool call to have arguments.
        /// </summary>
        public JsonElement? Params(JsonElement? element, string field)
        {
            var filled = Json(element);
            if (element is { ValueKind: JsonValueKind.String } && filled is { } value
                && WholeReferencePattern().IsMatch(element.Value.GetString() ?? "")
                && value.ValueKind != JsonValueKind.Object)
                Failure ??= $"fills '{field}' from {element.Value.GetString()}, which is a JSON {Kind(value)}. " +
                            $"'{field}' must be an object of tool arguments.";
            return filled;
        }

        /// <summary>
        /// A <c>when</c> or a Set step's <c>value</c>: evaluated later, where an object with one
        /// member named as an operator is that operator. An input is a literal, so one used whole
        /// there is wrapped as <c>{ "$literal": ... }</c>, which the evaluators take as it is.
        /// </summary>
        public JsonElement? Expression(JsonElement? element)
        {
            _inExpression = true;
            try
            {
                return Json(element);
            }
            finally
            {
                _inExpression = false;
            }
        }

        private bool _inExpression;

        public JsonElement? Json(JsonElement? element)
        {
            // Left as it is when it holds no reference, so an untouched step keeps its exact JSON.
            if (element is not { } value || !value.GetRawText().Contains("{{" + Name, StringComparison.Ordinal))
                return element;

            var before = Changed;
            Changed = false;
            var node = Node(JsonNode.Parse(value.GetRawText()), topLevel: true);
            var touched = Changed;
            Changed |= before;
            return touched ? JsonSerializer.SerializeToElement(node) : element;
        }

        /// <summary>
        /// For <c>input_from</c>: a JSON object there is params an LLM put in the wrong field
        /// (<see cref="WispStep.ResolvedParams"/>), so it is filled as JSON and stays valid JSON.
        /// Anything else is a path or a template, filled as text.
        /// </summary>
        public string? JsonOrText(string? text)
        {
            if (text is null || !text.TrimStart().StartsWith('{') || text.TrimStart().StartsWith("{{", StringComparison.Ordinal))
                return Text(text);

            JsonElement element;
            try
            {
                using var doc = JsonDocument.Parse(text);
                element = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                return Text(text);
            }

            var filled = Json(element);
            return filled is { } json && json.GetRawText() != element.GetRawText() ? json.GetRawText() : text;
        }

        private JsonNode? Node(JsonNode? node, bool topLevel = false)
        {
            switch (node)
            {
                case JsonObject obj:
                    var filledObject = new JsonObject();
                    foreach (var (key, child) in obj)
                    {
                        // Only values are filled. A reference in a name would reach the tool as
                        // literal text, so it is refused rather than passed through.
                        if (ReferencePattern().Match(key) is { Success: true } inKey)
                            Failure ??= $"uses {inKey.Value} in a property name. Inputs fill values only; write the name out.";

                        filledObject[key] = topLevel && skipProperty is not null && key == skipProperty
                            ? child?.DeepClone()
                            : Node(child);
                    }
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
                        // Wrapped as a literal below, an input in a 'when' or 'value' is never
                        // read as a template again, so text in it that looks like one is harmless.
                        if (!TryResolve(whole, out var typed, checkTemplates: !_inExpression))
                            return JsonValue.Create(text);
                        Changed = true;

                        // In a 'when' or a Set 'value' an object with one member named as an
                        // operator is that operator, and a string may hold a template. An input
                        // is neither: it is marked as a literal, and used exactly as given.
                        if (_inExpression)
                            return new JsonObject
                            {
                                [WispValue.LiteralMarker] = typed.ValueKind == JsonValueKind.Null ? null : JsonNode.Parse(typed.GetRawText())
                            };

                        return typed.ValueKind == JsonValueKind.Null ? null : JsonNode.Parse(typed.GetRawText());
                    }
                    return JsonValue.Create(Text(text));

                default:
                    return node?.DeepClone();
            }
        }

        private bool TryResolve(Match match, out JsonElement value, bool checkTemplates = true)
        {
            var path = match.Groups["path"].Success ? match.Groups["path"].Value : null;
            if (!GatewayRouter.TryNavigate(inputs, path, out value))
            {
                Failure ??= $"references {match.Value}, {DescribeMiss(inputs, path ?? "")}";
                return false;
            }

            // Checked on what is actually used, so an input no step references can hold anything.
            if (checkTemplates && FindTemplate(value, aliases) is { } template)
            {
                Failure ??= $"references {match.Value}, whose value contains the template {template}. Input values are literal: " +
                            "they are never read as templates. Put the template in the step that needs it.";
                return false;
            }
            return true;
        }
    }

    // Says which part of a reference's path was not found, and what is there instead.
    private static string DescribeMiss(JsonElement inputs, string path)
    {
        var current = inputs;
        var found = Name;
        foreach (var segment in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(segment, out var next))
            {
                current = next;
                found += "." + segment;
                continue;
            }

            if (found == Name)
                return $"which is not in this wisp's inputs. The inputs are: {Describe(current)}.";
            return current.ValueKind == JsonValueKind.Object
                ? $"but '{segment}' was not found in {found}. Its fields are: {Describe(current)}."
                : $"but {found} is a JSON {Kind(current)}, so it has no '{segment}'.";
        }
        return "which could not be resolved.";
    }

    // The first wisp template inside an input value, searching strings at any depth.
    private static string? FindTemplate(JsonElement value, IReadOnlySet<string?> aliases)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                var text = value.GetString() ?? "";
                if (TemplateInValuePattern().Match(text) is { Success: true } match)
                    return match.Value;
                // A for_each step's `as` alias is a template name too, in this wisp.
                foreach (Match named in NamedTemplatePattern().Matches(text))
                {
                    if (aliases.Contains(named.Groups["name"].Value))
                        return named.Value;
                }
                return null;
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                {
                    if (FindTemplate(property.Value, aliases) is { } found)
                        return found;
                }
                return null;
            case JsonValueKind.Array:
                foreach (var element in value.EnumerateArray())
                {
                    if (FindTemplate(element, aliases) is { } found)
                        return found;
                }
                return null;
            default:
                return null;
        }
    }

    private static string Describe(JsonElement obj)
    {
        var names = obj.EnumerateObject().Select(p => $"{p.Name} ({Kind(p.Value)})").Take(20).ToList();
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

    // Anything written as a reference to inputs, valid or not.
    [GeneratedRegex(@"\{\{\s*inputs\b[^}]*\}\}")]
    private static partial Regex LooseReferencePattern();

    // What the step resolver would act on in any wisp: a step result, an input, or a for_each element.
    [GeneratedRegex(@"\{\{(?:steps\.[a-zA-Z0-9_\-]+\.(?:result|output_to)|inputs|item|item_index)(?:\.[a-zA-Z0-9_\-.]+)?\}\}")]
    private static partial Regex TemplateInValuePattern();

    [GeneratedRegex(@"\{\{(?<name>[a-zA-Z_][a-zA-Z0-9_]*)(?:\.[a-zA-Z0-9_\-.]+)?\}\}")]
    private static partial Regex NamedTemplatePattern();
}
