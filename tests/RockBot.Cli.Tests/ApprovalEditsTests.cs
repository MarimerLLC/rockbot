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

    private static PendingActionNotice Notice(string state, string? editError = null, string? answers = null, string id = "act-1",
        string? editSummary = null, string? decidedBy = null) => new()
    {
        ActionId = id,
        State = state,
        ToolName = "t",
        Target = "x",
        Summary = "s",
        EditError = editError,
        AnswersSession = answers,
        EditSummary = editSummary,
        DecidedBy = decidedBy,
    };

    private static ApprovalEdits.Outcome Classify(PendingActionNotice notice) => ApprovalEdits.Classify(notice, "act-1", "cli", "me");

    [TestMethod]
    public void Classify_ReadsTheAgentsAnswerToThisDecisionOnly()
    {
        Assert.AreEqual(ApprovalEdits.Outcome.Approved,
            Classify(Notice(PendingActionState.Approved, editSummary: "start: 1 → 2", decidedBy: "me")));
        Assert.AreEqual(ApprovalEdits.Outcome.Approved,
            Classify(Notice(PendingActionState.Executed, editSummary: "start: 1 → 2", decidedBy: "me")));
        Assert.AreEqual(ApprovalEdits.Outcome.EditRefused, Classify(Notice(PendingActionState.Pending, "bad", "cli")));
        Assert.AreEqual(ApprovalEdits.Outcome.Unavailable, Classify(Notice(PendingActionState.Unavailable, answers: "cli")));

        Assert.AreEqual(ApprovalEdits.Outcome.None, Classify(Notice(PendingActionState.Pending)), "a plain pending notice isn't an answer");
        Assert.AreEqual(ApprovalEdits.Outcome.None, Classify(Notice(PendingActionState.Pending, "bad", "web")), "another session's");
        Assert.AreEqual(ApprovalEdits.Outcome.None,
            Classify(Notice(PendingActionState.Approved, id: "act-2", editSummary: "x", decidedBy: "me")), "another action");
        Assert.AreEqual(ApprovalEdits.Outcome.None, Classify(Notice(PendingActionState.Approved, decidedBy: "me")),
            "another client's plain approval: this edit didn't apply, so wait for this decision's own answer");
        Assert.AreEqual(ApprovalEdits.Outcome.None,
            Classify(Notice(PendingActionState.Approved, editSummary: "x", decidedBy: "someone-else")), "someone else's edit");
    }

    [TestMethod]
    public void TheEditor_OnWindows_GetsTheQuotedPathAsRawText()
    {
        var start = ApprovalEdits.EditorStartInfo("notepad", @"C:\Temp Dir\a.json", isWindows: true);
        Assert.AreEqual("cmd.exe", start.FileName);
        Assert.AreEqual("/c notepad \"C:\\Temp Dir\\a.json\"", start.Arguments, "cmd /c can't read \\\"-escaped quotes");
        Assert.AreEqual(0, start.ArgumentList.Count);

        var unix = ApprovalEdits.EditorStartInfo("code --wait", "/tmp/a b.json", isWindows: false);
        CollectionAssert.AreEqual(new[] { "-c", "code --wait \"$1\"", "sh", "/tmp/a b.json" }, unix.ArgumentList.ToArray());
    }

    [TestMethod]
    public async Task TheOneLinePrompt_SkipsARefusedEditsNotice()
    {
        var output = new StringWriter();
        var original = Console.Error;
        Console.SetError(output);
        try
        {
            await new PlainConsoleFrontend("cli").OnPendingActionAsync(Notice(PendingActionState.Pending, "bad", "cli"));
        }
        finally
        {
            Console.SetError(original);
        }
        Assert.IsFalse(output.ToString().Contains("approval needed act-1"), "not a new request for approval");
    }
}
