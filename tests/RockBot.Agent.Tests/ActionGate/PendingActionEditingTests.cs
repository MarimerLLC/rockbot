using RockBot.Agent.ActionGate;
using RockBot.UserProxy;

namespace RockBot.Agent.Tests.ActionGate;

/// <summary>#879: what of a pending call is editable, the form built for it, and what an edit changed.</summary>
[TestClass]
public class PendingActionEditingTests
{
    [TestMethod]
    public void Editable_IsTheInnerArgumentsForTheProxy_AndTheWholeObjectOtherwise()
    {
        Assert.AreEqual("""{"a":1}""",
            PendingActionEditing.TryGetEditable("mcp_invoke_tool", """{"server_name":"s","tool_name":"t","arguments":{"a":1}}"""));
        Assert.AreEqual("""{"a":1}""",
            PendingActionEditing.TryGetEditable("mcp_invoke_tool", """{"server_name":"s","tool_name":"t","arguments":"{\"a\":1}"}"""));
        Assert.AreEqual("{}", PendingActionEditing.TryGetEditable("mcp_invoke_tool", """{"server_name":"s","tool_name":"t"}"""));
        Assert.AreEqual("""{"name":"n","cron":"* * * * *"}""",
            PendingActionEditing.TryGetEditable("schedule_task", """{ "name": "n", "cron": "* * * * *" }"""));
    }

    [TestMethod]
    public void Editable_IsNullForACallTooLargeOrNotAnObject()
    {
        var big = $$"""{"body":"{{new string('x', PendingActionEditing.EditableMaxChars)}}"}""";
        Assert.IsNull(PendingActionEditing.TryGetEditable("mail__send", big));
        Assert.IsNull(PendingActionEditing.TryGetEditable("mail__send", "[1]"));
        Assert.IsNull(PendingActionEditing.TryGetEditable("mcp_invoke_tool", """{"tool_name":"t","arguments":"not json"}"""));
    }

    [TestMethod]
    public void Rewrap_KeepsTheEnvelopeAndItsOrder()
    {
        var (full, error) = PendingActionEditing.Rewrap("mcp_invoke_tool",
            """{"server_name":"s","arguments":{"a":1},"tool_name":"t"}""", """{ "a": 2 }""");
        Assert.IsNull(error);
        Assert.AreEqual("""{"server_name":"s","arguments":{"a":2},"tool_name":"t"}""", full);

        Assert.AreEqual("""{"b":true}""", PendingActionEditing.Rewrap("todo__add", """{"b":false}""", """{"b": true}""").ArgumentsJson);
        Assert.IsNotNull(PendingActionEditing.Rewrap("todo__add", "{}", "\"text\"").Error);
    }

    [TestMethod]
    public void Fields_CoverEveryFlatKind()
    {
        const string schema = """
            {"type":"object","properties":{
              "title":{"type":"string","maxLength":80,"description":"What it's called"},
              "count":{"type":"integer","minimum":1},
              "ratio":{"type":["number","null"]},
              "done":{"type":"boolean"},
              "color":{"enum":["red","blue"]},
              "tags":{"type":"array","items":{"type":"string","enum":["a","b","c"]},"maxItems":2}
            },"required":["title"]}
            """;
        var fields = PendingActionEditing.BuildFields(schema,
            """{"title":"T","count":3,"done":false,"color":"red","tags":["a"]}""")!;

        Assert.AreEqual(6, fields.Count);
        Assert.AreEqual(McpQuestionFieldKind.String, fields[0].Kind);
        Assert.AreEqual(80, fields[0].MaxLength);
        Assert.AreEqual("What it's called", fields[0].Description);
        Assert.IsTrue(fields[0].Required);
        Assert.AreEqual(McpQuestionFieldKind.Integer, fields[1].Kind);
        Assert.AreEqual(1, fields[1].Minimum);
        Assert.AreEqual("3", fields[1].Default);
        Assert.AreEqual(McpQuestionFieldKind.Number, fields[2].Kind, "a nullable number is still a number");
        Assert.AreEqual(McpQuestionFieldKind.Boolean, fields[3].Kind);
        Assert.AreEqual("false", fields[3].Default);
        Assert.AreEqual(McpQuestionFieldKind.SingleSelect, fields[4].Kind);
        CollectionAssert.AreEqual(new[] { "red", "blue" }, fields[4].Options!.Select(o => o.Value).ToArray());
        Assert.AreEqual(McpQuestionFieldKind.MultiSelect, fields[5].Kind);
        Assert.AreEqual(2, fields[5].MaxItems);
        Assert.AreEqual("""["a"]""", fields[5].Default);
        Assert.IsFalse(fields.Any(f => f.IsDecision));
    }

    [TestMethod]
    [DataRow("""{"type":"object","properties":{"when":{"type":"object","properties":{"at":{"type":"string"}}}}}""", """{}""", DisplayName = "nested object")]
    [DataRow("""{"type":"object","properties":{"ids":{"type":"array","items":{"type":"string"}}}}""", """{}""", DisplayName = "free-form array")]
    [DataRow("""{"type":"object","properties":{"a":{"type":"string"}}}""", """{"a":"x","b":"y"}""", DisplayName = "argument not in schema")]
    [DataRow("""{"type":"object","properties":{"a":{"type":"string"}}}""", """{"a":5}""", DisplayName = "value of another type")]
    [DataRow("""{"type":"object","properties":{"a":{"type":"string"}}}""", """{"a":null}""", DisplayName = "null value")]
    [DataRow("""{"type":"object","properties":{"a":{"type":"string"}}}""", """{"a":"line one\nline two"}""", DisplayName = "multi-line text")]
    [DataRow("""{"type":"object","properties":{"a":{"enum":["x"]}}}""", """{"a":"y"}""", DisplayName = "value outside enum")]
    [DataRow("""{"type":"object"}""", """{}""", DisplayName = "no properties")]
    [DataRow(null, """{}""", DisplayName = "no schema")]
    public void Fields_AreNull_WhenTheFormCantShowTheCall(string? schema, string args) =>
        Assert.IsNull(PendingActionEditing.BuildFields(schema, args));

    [TestMethod]
    public void Diff_ListsChangedAddedAndRemovedArguments()
    {
        var lines = PendingActionEditing.Diff(
            """{"start":"12:00","title":"Lunch","notes":"x"}""",
            """{"start":"12:30","title":"Lunch","room":4}""");
        CollectionAssert.AreEqual(new[] { "start: 12:00 → 12:30", "removed notes", "added room: 4" }, lines.ToArray());
    }

    [TestMethod]
    public void SameArguments_IgnoresFormattingAndOrder()
    {
        Assert.IsTrue(PendingActionEditing.SameArguments("""{"a":1,"b":"x"}""", """{ "b": "x", "a": 1 }"""));
        Assert.IsFalse(PendingActionEditing.SameArguments("""{"a":1}""", """{"a":2}"""));
    }

    [TestMethod]
    public void Fingerprint_IsShortAndStable()
    {
        var f = PendingActionEditing.Fingerprint("""{"a":1}""");
        Assert.AreEqual(16, f.Length);
        Assert.AreEqual(f, PendingActionEditing.Fingerprint("""{"a":1}"""));
        Assert.AreNotEqual(f, PendingActionEditing.Fingerprint("""{"a":2}"""));
    }
}
