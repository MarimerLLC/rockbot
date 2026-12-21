// Ported from MarimerLLC/rockbot src/RockBot.UserProxy.Blazor/Services/McpQuestionFormModel.cs at ff6c5cc.
// v1's model is built from the form the bus carries and checks the answer against the schema's own
// limits; v2's is built from a question operation's elicitation (its arguments) and builds the
// fields the way the plain client's questionForm does (src/RockBot.Host/ui/app.js at 3d02433, since retired): the same field
// kinds, the same labels, the same reading of the values. The bridge checks the answer against the
// server's schema again; these checks only spare the user a round trip.
using System.Globalization;
using System.Text.Json;

namespace RockBot.Ui.Services;

/// <summary>The control a question field takes, as app.js's questionForm builds it from the
/// server's schema.</summary>
public enum QuestionFieldKind
{
    /// <summary>Free text: an input, or a textarea for the agent's own questions.</summary>
    Text,

    /// <summary>One of the schema's choices: a select.</summary>
    Choices,

    /// <summary>Any of the schema's choices (an array of enums): checkboxes.</summary>
    MultiChoice,

    /// <summary>A checkbox.</summary>
    Boolean,

    /// <summary>A number input.</summary>
    Number,

    /// <summary>A whole-number input.</summary>
    Integer,
}

/// <summary>One field of a question's form: its name as the answer keys it, the label the user
/// reads, whether the schema requires it, and the control it takes.</summary>
public sealed record QuestionField(
    string Name, string Label, bool Required, QuestionFieldKind Kind,
    IReadOnlyList<string>? Options = null, bool IsPassword = false);

/// <summary>
/// The values a user is entering into a question's form: per-field state and the answer the card
/// sends. Built from a question operation's elicitation — its message, a URL-mode link, and the
/// fields of the server's requested schema. One per rendered card, never shared.
/// </summary>
public sealed class QuestionFormModel
{
    private readonly Dictionary<string, string?> _text = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool?> _flags = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _choices = new(StringComparer.Ordinal);

    // Each choice field's options by the text they show, as the schema wrote them: the answer
    // sends those values, a JSON number or boolean enum sending its number or boolean.
    private readonly Dictionary<string, Dictionary<string, JsonElement>> _optionValues = new(StringComparer.Ordinal);

    public QuestionFormModel(JsonElement arguments)
    {
        Message = Str(arguments, "message");
        var url = Str(arguments, "url");
        // app.js: the URL form is the mode "url" with a link; without one there is nothing to open.
        IsUrlMode = Str(arguments, "mode") == "url" && url.Length > 0;
        Url = url.Length > 0 ? url : null;
        Fields = BuildFields(arguments);
    }

    /// <summary>The question's message, from the server or the agent.</summary>
    public string Message { get; }

    /// <summary>Whether the question is a link to open rather than a form to fill.</summary>
    public bool IsUrlMode { get; }

    /// <summary>The link a URL-mode question asks the user to open.</summary>
    public string? Url { get; }

    /// <summary>The form's fields, in the schema's order.</summary>
    public IReadOnlyList<QuestionField> Fields { get; }

    // ── Field values ─────────────────────────────────────────────────────────

    /// <summary>A text, number or single-select field's value as entered.</summary>
    public string? GetText(string name) => _text.GetValueOrDefault(name);

    public void SetText(string name, string? value) => _text[name] = value;

    /// <summary>A boolean field's value; null until the user touches it (an untouched checkbox is
    /// off, which app.js reads as false and sends).</summary>
    public bool? GetFlag(string name) => _flags.GetValueOrDefault(name);

    public void SetFlag(string name, bool? value) => _flags[name] = value;

    /// <summary>Whether a multi-select field has <paramref name="value"/> chosen.</summary>
    public bool IsChosen(string name, string value) =>
        _choices.TryGetValue(name, out var set) && set.Contains(value);

    public void SetChosen(string name, string value, bool chosen)
    {
        if (!_choices.TryGetValue(name, out var set))
            _choices[name] = set = new HashSet<string>(StringComparer.Ordinal);
        if (chosen)
            set.Add(value);
        else
            set.Remove(value);
    }

    // ── The answer ───────────────────────────────────────────────────────────

    /// <summary>
    /// The answer as app.js's questionForm reads it: a JSON object keyed by the field names, each
    /// value typed as the field takes (string, number, boolean or an array; the choices go as the
    /// schema wrote them, a number or boolean enum sending its number or boolean). An empty
    /// optional field is left out; a required one left empty is an error — "{name} is required.",
    /// the first found — and nothing is sent. Null content with the error when there is one.
    /// </summary>
    public (Dictionary<string, JsonElement>? Content, string? Error) BuildContent()
    {
        var content = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in Fields)
        {
            switch (field.Kind)
            {
                case QuestionFieldKind.Boolean:
                    // app.js reads the checkbox as it stands: always sent, on or off.
                    content[field.Name] = JsonSerializer.SerializeToElement(GetFlag(field.Name) ?? false);
                    break;

                case QuestionFieldKind.MultiChoice:
                    // app.js sends the checked values as they are — an empty selection included:
                    // each checked option goes as the schema wrote it, not as the text it shows.
                    content[field.Name] = JsonSerializer.SerializeToElement(
                        (field.Options ?? []).Where(option => IsChosen(field.Name, option))
                            .Select(option => OptionValue(field.Name, option)));
                    break;

                case QuestionFieldKind.Choices:
                    // The chosen option goes as the schema wrote it: a number or boolean enum
                    // sends a JSON number or boolean, not its text.
                    var choice = GetText(field.Name);
                    if (string.IsNullOrEmpty(choice))
                    {
                        if (field.Required)
                            return (null, $"{field.Name} is required.");
                        break;
                    }
                    content[field.Name] = OptionValue(field.Name, choice);
                    break;

                case QuestionFieldKind.Number:
                case QuestionFieldKind.Integer:
                    var number = GetText(field.Name)?.Trim();
                    if (string.IsNullOrEmpty(number)
                        || !double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                        || double.IsInfinity(value))
                    {
                        if (field.Required)
                            return (null, $"{field.Name} is required.");
                        break;
                    }
                    // app.js sends the number as JSON.stringify reads it: a whole number stays whole
                    // ("3", not "3.0"), so an integer field's answer is a whole number too.
                    content[field.Name] = field.Kind == QuestionFieldKind.Integer && value == Math.Floor(value)
                        ? JsonSerializer.SerializeToElement((long)value)
                        : JsonSerializer.SerializeToElement(value);
                    break;

                default:
                    var text = GetText(field.Name);
                    if (string.IsNullOrEmpty(text))
                    {
                        if (field.Required)
                            return (null, $"{field.Name} is required.");
                        break;
                    }
                    content[field.Name] = JsonSerializer.SerializeToElement(text);
                    break;
            }
        }
        return (content, null);
    }

    // ── The fields from the schema ───────────────────────────────────────────

    private IReadOnlyList<QuestionField> BuildFields(JsonElement arguments)
    {
        var schema = arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty("requestedSchema", out var found)
            && found.ValueKind == JsonValueKind.Object
                ? found
                : default;
        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("required", out var names)
            && names.ValueKind == JsonValueKind.Array)
        {
            foreach (var name in names.EnumerateArray())
                if (name.ValueKind == JsonValueKind.String)
                    required.Add(name.GetString()!);
        }

        var fields = new List<QuestionField>();
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object)
            return fields;

        foreach (var property in properties.EnumerateObject())
        {
            var name = property.Name;
            var definition = property.Value;
            var isRequired = required.Contains(name);
            // app.js's label: "name (title or description)", or just the name.
            var about = Str(definition, "title");
            if (about.Length == 0)
                about = Str(definition, "description");
            var label = about.Length > 0 ? $"{name} ({about})" : name;
            var type = Str(definition, "type");

            if (type == "array")
            {
                var items = definition.ValueKind == JsonValueKind.Object
                    && definition.TryGetProperty("items", out var foundItems) && foundItems.ValueKind == JsonValueKind.Object
                        ? foundItems
                        : default;
                var entries = ChoiceValues(items);
                fields.Add(new QuestionField(name, label, isRequired, QuestionFieldKind.MultiChoice,
                    [.. entries.Select(entry => entry.Text)]));
                SetOptionValues(name, entries);
                _choices[name] = new HashSet<string>(StringComparer.Ordinal);
            }
            else if (ChoiceValues(definition) is { Count: > 0 } entries)
            {
                fields.Add(new QuestionField(name, label, isRequired, QuestionFieldKind.Choices,
                    [.. entries.Select(entry => entry.Text)]));
                SetOptionValues(name, entries);
                _text[name] = null;
            }
            else if (type == "boolean")
            {
                fields.Add(new QuestionField(name, label, isRequired, QuestionFieldKind.Boolean));
                _flags[name] = null;
            }
            else if (type is "number" or "integer")
            {
                fields.Add(new QuestionField(name, label, isRequired,
                    type == "integer" ? QuestionFieldKind.Integer : QuestionFieldKind.Number));
                _text[name] = null;
            }
            else
            {
                fields.Add(new QuestionField(name, label, isRequired, QuestionFieldKind.Text,
                    IsPassword: Str(definition, "format") == "password"));
                _text[name] = null;
            }
        }
        return fields;
    }

    /// <summary>A field's choices: its <c>enum</c> when it has one (even an empty one, as app.js's
    /// <c>||</c> takes it), else the <c>const</c> of each <c>oneOf</c>/<c>anyOf</c> option. Each
    /// choice carries the text it shows (app.js's reading of the value) and the schema's own
    /// value, which the answer sends as it is written.</summary>
    private static IReadOnlyList<(string Text, JsonElement Value)> ChoiceValues(JsonElement definition)
    {
        if (definition.ValueKind == JsonValueKind.Object && definition.TryGetProperty("enum", out var values)
            && values.ValueKind == JsonValueKind.Array)
            return Entries(values.EnumerateArray());

        var options = default(JsonElement);
        if (definition.ValueKind == JsonValueKind.Object)
        {
            if (definition.TryGetProperty("oneOf", out var oneOf) && oneOf.ValueKind == JsonValueKind.Array)
                options = oneOf;
            else if (definition.TryGetProperty("anyOf", out var anyOf) && anyOf.ValueKind == JsonValueKind.Array)
                options = anyOf;
        }
        return options.ValueKind == JsonValueKind.Array
            ? Entries(options.EnumerateArray().Where(option => option.ValueKind == JsonValueKind.Object
                && option.TryGetProperty("const", out _)))
            : [];

        static IReadOnlyList<(string Text, JsonElement Value)> Entries(IEnumerable<JsonElement> options)
        {
            var entries = new List<(string Text, JsonElement Value)>();
            foreach (var option in options)
            {
                var constant = option.ValueKind == JsonValueKind.Object && option.TryGetProperty("const", out var found)
                    ? found
                    : option;
                if (ConstOf(constant) is { } text)
                    entries.Add((text, constant.Clone())); // kept beyond the schema: a copy of its own
            }
            return entries;
        }
    }

    /// <summary>A choice field's options by the text they show, as the schema wrote them.</summary>
    private void SetOptionValues(string name, IReadOnlyList<(string Text, JsonElement Value)> entries)
    {
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (text, value) in entries)
            values[text] = value;
        _optionValues[name] = values;
    }

    /// <summary>An option's value as the schema wrote it: its <c>enum</c> entry or <c>const</c>
    /// itself — a number or boolean goes as a JSON number or boolean, not as the text it shows.
    /// A field the schema gave no choices for sends its text.</summary>
    private JsonElement OptionValue(string name, string option) =>
        _optionValues.TryGetValue(name, out var values) && values.TryGetValue(option, out var value)
            ? value
            : JsonSerializer.SerializeToElement(option);

    /// <summary>A schema value as the label or option app.js would show it.</summary>
    private static string? ConstOf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.TryGetDouble(out var number)
            ? number.ToString(CultureInfo.InvariantCulture)
            : value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => value.GetRawText(),
    };

    private static string Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
}
