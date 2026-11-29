using RockBot.UserProxy;
using RockBot.UserProxy.Cli;

namespace RockBot.Cli.Tests;

/// <summary><c>rockbot approvals approve --args/--edit</c> (#879): reading the edit, picking the editor, reading the agent's answer.</summary>
[TestClass]
public class ApprovalEditsTests
{
    [TestMethod]
    public void Normalize_AcceptsAnObject_ToleratingEditorLeftovers()
    {
        Assert.AreEqual("""{"a":1}""", ApprovalEdits.TryNormalize("""
            // trailing comma from editing
            { "a": 1, }
            """, out var error));
        Assert.IsNull(error);
    }

    [TestMethod]
    [DataRow("", "empty")]
    [DataRow("[1]", "must be a JSON object")]
    [DataRow("{ \"a\": ", "isn't valid JSON")]
    public void Normalize_RefusesAnythingElse(string text, string expected)
    {
        Assert.IsNull(ApprovalEdits.TryNormalize(text, out var error));
        StringAssert.Contains(error, expected);
    }

    [TestMethod]
    public void Same_IgnoresFormatting() =>
        Assert.IsTrue(ApprovalEdits.Same("""{"a":1,"b":2}""", """{ "b": 2, "a": 1 }"""));

    [TestMethod]
    public void Editor_PrefersVisualThenEditor_ThenThePlatformDefault()
    {
        var env = new Dictionary<string, string?> { ["VISUAL"] = " ", ["EDITOR"] = "code --wait" };
        Assert.AreEqual("code --wait", ApprovalEdits.EditorCommand(k => env.GetValueOrDefault(k), isWindows: true));
        env["VISUAL"] = "nvim";
        Assert.AreEqual("nvim", ApprovalEdits.EditorCommand(k => env.GetValueOrDefault(k), isWindows: true));
        Assert.AreEqual("notepad", ApprovalEdits.EditorCommand(_ => null, isWindows: true));
        Assert.AreEqual("vi", ApprovalEdits.EditorCommand(_ => null, isWindows: false));
    }

    private static PendingActionNotice Notice(string state, string? editError = null, string? answers = null, string id = "act-1") => new()
    {
        ActionId = id,
        State = state,
        ToolName = "t",
        Target = "x",
        Summary = "s",
        EditError = editError,
        AnswersSession = answers,
    };

    [TestMethod]
    public void Classify_ReadsTheAgentsAnswerToThisDecisionOnly()
    {
        Assert.AreEqual(ApprovalEdits.Outcome.Approved, ApprovalEdits.Classify(Notice(PendingActionState.Approved), "act-1", "cli"));
        Assert.AreEqual(ApprovalEdits.Outcome.EditRefused,
            ApprovalEdits.Classify(Notice(PendingActionState.Pending, "bad", "cli"), "act-1", "cli"));
        Assert.AreEqual(ApprovalEdits.Outcome.Unavailable,
            ApprovalEdits.Classify(Notice(PendingActionState.Unavailable, answers: "cli"), "act-1", "cli"));

        Assert.AreEqual(ApprovalEdits.Outcome.None, ApprovalEdits.Classify(Notice(PendingActionState.Pending), "act-1", "cli"),
            "a plain pending notice isn't an answer");
        Assert.AreEqual(ApprovalEdits.Outcome.None,
            ApprovalEdits.Classify(Notice(PendingActionState.Pending, "bad", "web"), "act-1", "cli"), "another session's");
        Assert.AreEqual(ApprovalEdits.Outcome.None,
            ApprovalEdits.Classify(Notice(PendingActionState.Approved, id: "act-2"), "act-1", "cli"), "another action");
    }

    [TestMethod]
    public void TheOneLinePrompt_SkipsARefusedEditsNotice()
    {
        var output = new StringWriter();
        var original = Console.Error;
        Console.SetError(output);
        try
        {
            new PlainConsoleFrontend("cli").OnPendingActionAsync(Notice(PendingActionState.Pending, "bad", "cli")).Wait();
        }
        finally
        {
            Console.SetError(original);
        }
        Assert.IsFalse(output.ToString().Contains("approval needed act-1"), "not a new request for approval");
    }
}
