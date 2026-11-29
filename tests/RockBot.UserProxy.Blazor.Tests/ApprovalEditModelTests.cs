using System.Text.Json;
using RockBot.UserProxy.Blazor.Services;

namespace RockBot.UserProxy.Blazor.Tests;

/// <summary>Editing a pending action's arguments on its approval card (#879): a form when the agent sent one, else JSON.</summary>
[TestClass]
public class ApprovalEditModelTests
{
    private static PendingActionNotice Notice(string? editable, IReadOnlyList<McpQuestionField>? fields = null) => new()
    {
        ActionId = "act-1",
        State = PendingActionState.Pending,
        ToolName = "create_event (via mcp_invoke_tool)",
        Target = "calendar",
        Summary = "create_event on calendar: title=Lunch",
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        EditableArguments = editable,
        EditFields = fields,
    };

    private static readonly McpQuestionField[] Fields =
    [
        new() { Name = "title", Kind = McpQuestionFieldKind.String, Required = true, Default = "\"Lunch\"" },
        new() { Name = "minutes", Kind = McpQuestionFieldKind.Integer, Default = "60" },
    ];

    [TestMethod]
    public void ACallThatCantBeEdited_HasNoModel() =>
        Assert.IsNull(ApprovalEditModel.Start(Notice(editable: null)));

    [TestMethod]
    public void TheForm_StartsFromTheCurrentValues_AndBuildsTypedArguments()
    {
        var edit = ApprovalEditModel.Start(Notice("""{"title":"Lunch","minutes":60}""", Fields))!;
        Assert.IsNotNull(edit.Form);
        Assert.AreEqual("Lunch", edit.Form.GetText("title"));

        edit.Form.SetText("minutes", "90");
        using var built = JsonDocument.Parse(edit.TryBuild()!);
        Assert.AreEqual("Lunch", built.RootElement.GetProperty("title").GetString());
        Assert.AreEqual(90, built.RootElement.GetProperty("minutes").GetInt32(), "a number, not text");
    }

    [TestMethod]
    public void TheForm_RefusesARequiredFieldLeftEmpty()
    {
        var edit = ApprovalEditModel.Start(Notice("""{"title":"Lunch"}""", Fields))!;
        edit.Form!.SetText("title", "");
        Assert.IsNull(edit.TryBuild());
        Assert.IsTrue(edit.FieldErrors.ContainsKey("title"));
    }

    [TestMethod]
    public void WithoutAForm_TheJsonIsEdited_AndMustBeAnObject()
    {
        var edit = ApprovalEditModel.Start(Notice("""{"when":{"at":"12:00"}}"""))!;
        Assert.IsNull(edit.Form);
        StringAssert.Contains(edit.Json, "\n", "indented for editing");

        edit.Json = "{ \"when\": ";
        Assert.IsNull(edit.TryBuild());
        StringAssert.Contains(edit.JsonError, "isn't valid JSON");

        edit.Json = "[1]";
        Assert.IsNull(edit.TryBuild());
        StringAssert.Contains(edit.JsonError, "must be a JSON object");

        edit.Json = """{ "when": { "at": "12:30" } }""";
        Assert.AreEqual("""{"when":{"at":"12:30"}}""", edit.TryBuild());
        Assert.IsNull(edit.JsonError);
    }

    [TestMethod]
    public void SwitchingToJson_CarriesOverWhatWasEntered()
    {
        var edit = ApprovalEditModel.Start(Notice("""{"title":"Lunch","minutes":60}""", Fields))!;
        edit.Form!.SetText("title", "Dinner");
        edit.SwitchToJson();

        Assert.IsNull(edit.Form);
        StringAssert.Contains(edit.Json, "\"Dinner\"");
        StringAssert.Contains(edit.Json, "60");
    }
}
