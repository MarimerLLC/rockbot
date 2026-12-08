namespace RockBot.Host.Tests;

/// <summary>
/// #848: the deterministic half of a schedule's gate: empty detection, Changed mode, the
/// forced run after too many skips, and the date placeholders.
/// </summary>
[TestClass]
public sealed class ScheduleGateRunnerTests
{
    private static readonly ScheduleGate Gate = new("mail", "new.json");

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    [DataRow("null")]
    [DataRow("[]")]
    [DataRow("{}")]
    [DataRow("""{"messages":[]}""")]
    [DataRow("""{"value":[],"@odata.context":"x"}""")]
    [DataRow("""{"results":null}""")]
    [DataRow("""{"resultSizeEstimate":0,"nextPageToken":null}""")]
    [DataRow("""{"count":0}""")]
    [DataRow("""{"content":[{"type":"text","text":"[]"}]}""")]
    [DataRow("""{"content":[{"type":"text","text":"No messages found."}]}""")]
    [DataRow("No results found.")]
    [DataRow("0 new emails")]
    [DataRow("\"no matches\"")]
    public void IsEmpty_True(string? output) => Assert.IsTrue(ScheduleGateRunner.IsEmpty(output), output);

    [TestMethod]
    [DataRow("""[{"id":"m1"}]""")]
    [DataRow("""{"messages":[{"id":"m1"}]}""")]
    [DataRow("""{"count":2}""")]
    [DataRow("""{"total":5,"messages":[]}""")]
    [DataRow("""{"id":"m1","subject":"Tickets"}""")]
    [DataRow("""{"content":[{"type":"text","text":"[{\"id\":\"m1\"}]"}]}""")]
    [DataRow("Found 2 new emails from Ticketmaster.")]
    [DataRow("No new mail today, but one calendar invite arrived from the venue about your Saturday show, which may need a reply before the end of the week, and the promoter also wrote.")]
    [DataRow("{not json")]
    public void IsEmpty_False(string output) => Assert.IsFalse(ScheduleGateRunner.IsEmpty(output), output);

    // ── structuredContent (#877) ─────────────────────────────────────────────

    /// <summary>What a step's text looks like for a server that sends a summary plus structured content.</summary>
    private const string SummaryAndRendering = "Searched the inbox.\nStructured result (JSON):\n{\"messages\":[]}";

    private static SavedWispStepOutput Output(string content, object? structured = null) =>
        new("search", content, "wisp/w1/search/output",
            structured is null ? null : System.Text.Json.JsonSerializer.SerializeToElement(structured));

    [TestMethod]
    public void Evaluate_StructuredContentWithNoResults_Skips_ThoughTheTextIsASummary()
    {
        var decision = ScheduleGateRunner.Evaluate(Gate, [Output(SummaryAndRendering, new { messages = Array.Empty<object>() })]);

        Assert.IsFalse(decision.RunLlm, decision.Reason);
        Assert.AreEqual(ScheduleRunGateResult.Skipped, decision.Result);
    }

    [TestMethod]
    public void Evaluate_SameTextWithoutStructuredContent_PassesAsBefore()
    {
        var decision = ScheduleGateRunner.Evaluate(Gate, [Output(SummaryAndRendering)]);

        Assert.IsTrue(decision.RunLlm, decision.Reason);
    }

    [TestMethod]
    public void Evaluate_StructuredContentWithResults_Passes_ThoughTheTextSaysNone()
    {
        // The typed value is the data; a stale or generic sentence doesn't overrule it.
        var decision = ScheduleGateRunner.Evaluate(Gate, [Output("No new messages.", new { messages = new[] { new { id = "m1" } } })]);

        Assert.IsTrue(decision.RunLlm, decision.Reason);
        Assert.AreEqual(ScheduleRunGateResult.Passed, decision.Result);
    }

    [TestMethod]
    public void Evaluate_Hash_CoversTheStructuredData_WhenTheSummaryStaysTheSame()
    {
        // A server with structuredContent: false shows the model only the summary; the data differs.
        var first = ScheduleGateRunner.Evaluate(Gate with { Mode = ScheduleGateMode.Changed },
            [Output("2 new messages.", new { messages = new[] { new { id = "m1" }, new { id = "m2" } } })]);
        var second = ScheduleGateRunner.Evaluate(Gate with { Mode = ScheduleGateMode.Changed, LastResultHash = first.LastResultHash },
            [Output("2 new messages.", new { messages = new[] { new { id = "m3" }, new { id = "m4" } } })]);
        var repeat = ScheduleGateRunner.Evaluate(Gate with { Mode = ScheduleGateMode.Changed, LastResultHash = second.LastResultHash },
            [Output("2 new messages.", new { messages = new[] { new { id = "m3" }, new { id = "m4" } } })]);

        Assert.AreNotEqual(first.LastResultHash, second.LastResultHash);
        Assert.IsTrue(second.RunLlm, second.Reason);
        Assert.IsFalse(repeat.RunLlm, repeat.Reason);
    }

    [TestMethod]
    public void Evaluate_WithoutStructuredContent_HashesTheTextAsBefore()
    {
        var decision = ScheduleGateRunner.Evaluate(Gate, [Output("""[{"id":"m1"}]""")]);

        Assert.AreEqual(ScheduleGateRunner.OutputHash("""[{"id":"m1"}]"""), decision.LastResultHash);
    }

    [TestMethod]
    [DataRow("""{"result":[]}""")]
    [DataRow("""{"result":"[]"}""")]
    [DataRow("""{"result":"No messages found."}""")]
    [DataRow("""{"result":{"messages":[]}}""")]
    public void Evaluate_SdkResultWrapperAroundNothing_Skips(string structured)
    {
        var decision = ScheduleGateRunner.Evaluate(Gate,
            [new SavedWispStepOutput("search", "[]", "wisp/w1/search/output",
                System.Text.Json.JsonDocument.Parse(structured).RootElement.Clone())]);

        Assert.IsFalse(decision.RunLlm, $"{structured}: {decision.Reason}");
    }

    [TestMethod]
    [DataRow("""{"result":[{"id":"m1"}]}""")]
    [DataRow("""{"result":"Found 2 new emails."}""")]
    public void Evaluate_SdkResultWrapperAroundResults_Passes(string structured)
    {
        var decision = ScheduleGateRunner.Evaluate(Gate,
            [new SavedWispStepOutput("search", "x", "wisp/w1/search/output",
                System.Text.Json.JsonDocument.Parse(structured).RootElement.Clone())]);

        Assert.IsTrue(decision.RunLlm, $"{structured}: {decision.Reason}");
    }

    [TestMethod]
    public void Evaluate_Outputs_AreJudgedEachOnTheirOwnTerms()
    {
        // An empty structured step and a text step with results: the wisp found something.
        var decision = ScheduleGateRunner.Evaluate(Gate,
        [
            Output(SummaryAndRendering, new { messages = Array.Empty<object>() }),
            Output("""[{"id":"e1"}]"""),
        ]);

        Assert.IsTrue(decision.RunLlm, decision.Reason);
        Assert.AreEqual(ScheduleGateRunner.OutputHash("""[{"id":"e1"}]"""), decision.LastResultHash,
            "an empty step does not enter the hash");
    }

    [TestMethod]
    public void Evaluate_Results_Pass_AndResetSkips()
    {
        var decision = ScheduleGateRunner.Evaluate(Gate with { ConsecutiveSkips = 3 }, """[{"id":"m1"}]""");

        Assert.IsTrue(decision.RunLlm);
        Assert.AreEqual(ScheduleRunGateResult.Passed, decision.Result);
        Assert.AreEqual(0, decision.ConsecutiveSkips);
        Assert.AreEqual(ScheduleGateRunner.OutputHash("""[{"id":"m1"}]"""), decision.LastResultHash);
    }

    [TestMethod]
    public void Evaluate_Empty_Skips_AndKeepsTheLastHash()
    {
        var decision = ScheduleGateRunner.Evaluate(Gate with { LastResultHash = "prev", ConsecutiveSkips = 1 }, "[]");

        Assert.IsFalse(decision.RunLlm);
        Assert.AreEqual(ScheduleRunGateResult.Skipped, decision.Result);
        Assert.AreEqual(2, decision.ConsecutiveSkips);
        Assert.AreEqual("prev", decision.LastResultHash);
    }

    [TestMethod]
    public void Evaluate_ChangedMode_SameResultsSkip_NewResultsPass()
    {
        const string output = """[{"id":"m1"}]""";
        var gate = Gate with { Mode = ScheduleGateMode.Changed, LastResultHash = ScheduleGateRunner.OutputHash(output) };

        var same = ScheduleGateRunner.Evaluate(gate, "[{\"id\":\"m1\"}]\n");
        var changed = ScheduleGateRunner.Evaluate(gate, """[{"id":"m1"},{"id":"m2"}]""");
        var nonEmptyMode = ScheduleGateRunner.Evaluate(gate with { Mode = ScheduleGateMode.NonEmpty }, output);

        Assert.IsFalse(same.RunLlm, "whitespace is folded");
        Assert.IsTrue(changed.RunLlm);
        Assert.IsTrue(nonEmptyMode.RunLlm, "NonEmpty mode runs on any results");
    }

    [TestMethod]
    public void Evaluate_ManySteps_EmptyOnlyWhenEveryStepIs()
    {
        // A mail search that found 3 messages, then a calendar step that found none.
        var found = ScheduleGateRunner.Evaluate(Gate, ["""[{"id":"m1"},{"id":"m2"},{"id":"m3"}]""", "[]"]);
        var nothing = ScheduleGateRunner.Evaluate(Gate, ["[]", """{"messages":[]}"""]);
        var none = ScheduleGateRunner.Evaluate(Gate, Array.Empty<string>());

        Assert.IsTrue(found.RunLlm, "an earlier step's results count");
        Assert.IsFalse(nothing.RunLlm);
        Assert.IsFalse(none.RunLlm);
    }

    [TestMethod]
    public void Evaluate_OneOutput_HashesAsBefore()
    {
        Assert.AreEqual(
            ScheduleGateRunner.Evaluate(Gate, """[{"id":"m1"}]""").LastResultHash,
            ScheduleGateRunner.Evaluate(Gate, ["""[{"id":"m1"}]""", "[]"]).LastResultHash,
            "empty steps don't move the hash");
    }

    [TestMethod]
    public void Evaluate_ChangedMode_FirstRun_Passes()
    {
        Assert.IsTrue(ScheduleGateRunner.Evaluate(Gate with { Mode = ScheduleGateMode.Changed }, """[{"id":"m1"}]""").RunLlm);
    }

    [TestMethod]
    public void Evaluate_AfterMaxSkips_ForcesARun()
    {
        var atLimit = ScheduleGateRunner.Evaluate(Gate with { MaxConsecutiveSkips = 2, ConsecutiveSkips = 1 }, "[]");
        var overLimit = ScheduleGateRunner.Evaluate(Gate with { MaxConsecutiveSkips = 2, ConsecutiveSkips = 2 }, "[]");
        var never = ScheduleGateRunner.Evaluate(Gate with { MaxConsecutiveSkips = 0, ConsecutiveSkips = 50 }, "[]");

        Assert.IsFalse(atLimit.RunLlm);
        Assert.AreEqual(2, atLimit.ConsecutiveSkips);
        Assert.IsTrue(overLimit.RunLlm);
        Assert.AreEqual(ScheduleRunGateResult.ForcedRun, overLimit.Result);
        Assert.AreEqual(0, overLimit.ConsecutiveSkips);
        Assert.IsFalse(never.RunLlm, "zero never forces a run");
    }

    [TestMethod]
    public void FillPlaceholders_UsesTheLastFire_InUtc()
    {
        var body = """{"q":"after:{{last_run_date}}","since":"{{LAST_RUN_AT}}"}""";
        var lastFired = new DateTimeOffset(2026, 11, 9, 23, 30, 0, TimeSpan.FromHours(-6));

        var filled = ScheduleGateRunner.FillPlaceholders(body, lastFired, DateTimeOffset.UtcNow);

        Assert.AreEqual("""{"q":"after:2026/11/10","since":"2026-11-10T05:30:00Z"}""", filled);
    }

    [TestMethod]
    public void FillPlaceholders_NeverFired_LooksBackThirtyDays_AndLeavesOtherTemplates()
    {
        var now = new DateTimeOffset(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);

        var filled = ScheduleGateRunner.FillPlaceholders("{{last_run_date}} {{steps.a.result}}", null, now);

        Assert.AreEqual("2026/10/22 {{steps.a.result}}", filled);
        Assert.AreEqual("plain", ScheduleGateRunner.FillPlaceholders("plain", null, now));
    }
}
