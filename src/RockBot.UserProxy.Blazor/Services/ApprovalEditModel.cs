using System.Text.Encodings.Web;
using System.Text.Json;

namespace RockBot.UserProxy.Blazor.Services;

/// <summary>
/// The arguments a user is editing on an approval card before approving it (#879): a form when
/// the agent sent one (<see cref="PendingActionNotice.EditFields"/>), otherwise the JSON itself.
/// The agent checks the edit against the tool's schema again; these checks only spare a round trip.
/// One per card (per browser tab), never shared.
/// </summary>
public sealed class ApprovalEditModel
{
    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        // Shown in a textarea as text: keep accents and punctuation readable rather than \u-escaped.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private ApprovalEditModel(PendingActionNotice action, McpQuestionFormModel? form, string? json)
    {
        Action = action;
        Form = form;
        Json = json;
    }

    /// <summary>The action being edited, as it was when editing began.</summary>
    public PendingActionNotice Action { get; }

    /// <summary>The form, or null while the JSON is being edited.</summary>
    public McpQuestionFormModel? Form { get; private set; }

    /// <summary>The JSON text, while it is being edited instead of a form.</summary>
    public string? Json { get; set; }

    /// <summary>What's wrong with the form's values, by field name, after <see cref="TryBuild"/>.</summary>
    public IReadOnlyDictionary<string, string> FieldErrors { get; private set; } = new Dictionary<string, string>();

    /// <summary>What's wrong with the JSON, after <see cref="TryBuild"/>.</summary>
    public string? JsonError { get; private set; }

    /// <summary>A model for <paramref name="action"/>, or null when it can't be edited.</summary>
    public static ApprovalEditModel? Start(PendingActionNotice action)
    {
        if (string.IsNullOrEmpty(action.EditableArguments))
            return null;
        if (action.EditFields is { Count: > 0 } fields)
        {
            var form = new McpQuestionForm
            {
                QuestionId = action.ActionId,
                ServerName = action.Target,
                ToolName = action.ToolName,
                Message = action.Summary,
                ExpiresAt = action.ExpiresAt,
                Fields = fields,
            };
            return new ApprovalEditModel(action, new McpQuestionFormModel(form), null);
        }
        return new ApprovalEditModel(action, null, Indent(action.EditableArguments));
    }

    /// <summary>Switches from the form to the JSON, carrying over what was entered.</summary>
    public void SwitchToJson()
    {
        if (Form is null) return;
        Json = Indent(Form.BuildAnswersJson());
        Form = null;
        FieldErrors = new Dictionary<string, string>();
    }

    /// <summary>
    /// The edited arguments as a JSON object, ready for <see cref="PendingActionDecision.ArgumentsJson"/>,
    /// or null with <see cref="FieldErrors"/> or <see cref="JsonError"/> set.
    /// </summary>
    public string? TryBuild()
    {
        FieldErrors = new Dictionary<string, string>();
        JsonError = null;

        if (Form is not null)
        {
            FieldErrors = Form.Validate();
            return FieldErrors.Count > 0 ? null : Form.BuildAnswersJson();
        }

        if (string.IsNullOrWhiteSpace(Json))
        {
            JsonError = "Enter the arguments as a JSON object.";
            return null;
        }
        try
        {
            using var document = JsonDocument.Parse(Json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                JsonError = "The arguments must be a JSON object: { \"name\": value, … }.";
                return null;
            }
            return JsonSerializer.Serialize(document.RootElement);
        }
        catch (JsonException ex)
        {
            JsonError = $"That isn't valid JSON: {ex.Message}";
            return null;
        }
    }

    private static string Indent(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return JsonSerializer.Serialize(document.RootElement, Pretty);
        }
        catch (JsonException)
        {
            return json;
        }
    }
}
