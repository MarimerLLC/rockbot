using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Host;
using RockBot.Tools;
using RockBot.Wisp;

namespace RockBot.Wisp.Tests;

/// <summary>
/// <c>when</c> guards on wisp steps (#899): a condition the harness evaluates before a step.
/// </summary>
[TestClass]
public class WispConditionTests
{
    private const string Ticket = """{"status":"open","count":3,"countText":"3","urgent":true,"tags":["a","b"],"owner":null,"note":"","due":"2026-12-10"}""";

    // ── Evaluation ───────────────────────────────────────────────────────────

    [TestMethod]
    [DataRow("""{"eq":["{{steps.check.result.status}}","open"]}""", true)]
    [DataRow("""{"eq":["{{steps.check.result.status}}","closed"]}""", false)]
    [DataRow("""{"ne":["{{steps.check.result.status}}","closed"]}""", true)]
    [DataRow("""{"eq":["{{steps.check.result.count}}",3]}""", true)]
    [DataRow("""{"eq":["{{steps.check.result.countText}}",3]}""", true)]
    [DataRow("""{"eq":["{{steps.check.result.count}}","3.0"]}""", true)]
    [DataRow("""{"eq":["{{steps.check.result.urgent}}","true"]}""", true)]
    [DataRow("""{"eq":["{{steps.check.result.urgent}}",false]}""", false)]
    [DataRow("""{"eq":["{{steps.check.result.tags}}",["a","b"]]}""", true)]
    [DataRow("""{"eq":["{{steps.check.result.owner}}",null]}""", true)]
    [DataRow("""{"gt":["{{steps.check.result.count}}",2]}""", true)]
    [DataRow("""{"gte":["{{steps.check.result.countText}}",3]}""", true)]
    [DataRow("""{"lt":["{{steps.check.result.count}}",3]}""", false)]
    [DataRow("""{"lte":["{{steps.check.result.due}}","2026-12-31"]}""", true)]
    [DataRow("""{"in":["{{steps.check.result.status}}",["open","pending"]]}""", true)]
    [DataRow("""{"in":["b","{{steps.check.result.tags}}"]}""", true)]
    [DataRow("""{"contains":["{{steps.check.result.tags}}","c"]}""", false)]
    [DataRow("""{"contains":["{{steps.check.result.status}}","pe"]}""", true)]
    [DataRow("""{"exists":"{{steps.check.result.status}}"}""", true)]
    [DataRow("""{"exists":"{{steps.check.result.missing}}"}""", false)]
    [DataRow("""{"exists":"{{steps.check.result.owner}}"}""", false)]
    [DataRow("""{"empty":"{{steps.check.result.note}}"}""", true)]
    [DataRow("""{"empty":"{{steps.check.result.owner}}"}""", true)]
    [DataRow("""{"empty":"{{steps.check.result.tags}}"}""", false)]
    [DataRow("""{"exists":["{{steps.check.result.missing}}"]}""", false)]
    [DataRow("""{"empty":["{{steps.check.result.note}}"]}""", true)]
    [DataRow("""{"empty":[]}""", true)]
    [DataRow("""{"empty":[1]}""", false)]
    [DataRow("""{"exists":[1,2]}""", true)]
    [DataRow("""{"ran":"check"}""", true)]
    [DataRow("""{"not":{"eq":["{{steps.check.result.status}}","open"]}}""", false)]
    [DataRow("""{"and":[{"eq":["{{steps.check.result.status}}","open"]},{"gt":["{{steps.check.result.count}}",5]}]}""", false)]
    [DataRow("""{"or":[{"eq":["{{steps.check.result.status}}","closed"]},{"gt":["{{steps.check.result.count}}",1]}]}""", true)]
    [DataRow("""{"eq":["status is {{steps.check.result.status}}","status is open"]}""", true)]
    public void Evaluate_Decides(string condition, bool expected)
    {
        var verdict = WispCondition.Evaluate(Json(condition), Prior(("check", Ticket)), item: null, out var error);

        Assert.IsNull(error);
        Assert.AreEqual(expected, verdict);
    }

    [TestMethod]
    [DataRow("""{"eq":["{{steps.check.result.missing}}","x"]}""", "was not found")]
    [DataRow("""{"eq":["{{steps.other.result.status}}","x"]}""", "has not run")]
    [DataRow("""{"eq":["{{steps.plain.result.status}}","x"]}""", "returned plain text")]
    [DataRow("""{"eq":["{{steps.skipped.result}}","x"]}""", "was skipped")]
    [DataRow("""{"eq":["{{steps.failed.result}}","x"]}""", "failed")]
    [DataRow("""{"empty":"{{steps.check.result.missing}}"}""", "was not found")]
    [DataRow("""{"gt":["{{steps.check.result.status}}",2]}""", "can't order")]
    [DataRow("""{"in":["a","{{steps.check.result.status}}"]}""", "needs a list")]
    [DataRow("""{"contains":["{{steps.check.result.count}}",3]}""", "needs a list, or text")]
    [DataRow("""{"and":[{"eq":[1,1]},{"eq":["{{steps.check.result.missing}}",1]}]}""", "was not found")]
    [DataRow("""{"eq":["a {{steps.check.result.missing}} b","x"]}""", "did not resolve")]
    public void Evaluate_ThatCannotBeDecided_IsAnError_NotFalse(string condition, string expected)
    {
        var prior = Prior(("check", Ticket), ("plain", "three results"));
        prior["skipped"] = new WispStepResult { StepId = "skipped", StepIndex = 2, IsSuccess = true, WasSkipped = true, SkipReason = "when", Duration = TimeSpan.Zero };
        prior["failed"] = new WispStepResult { StepId = "failed", StepIndex = 3, IsSuccess = false, FailureHandled = true, Duration = TimeSpan.Zero };

        var verdict = WispCondition.Evaluate(Json(condition), prior, item: null, out var error);

        Assert.IsNull(verdict);
        StringAssert.Contains(error!, expected);
    }

    [TestMethod]
    public void Evaluate_PlainTextOutput_IsItsText_AndRanIsFalseForSkippedOrFailedSteps()
    {
        var prior = Prior(("plain", "DONE\r\n"));
        prior["skipped"] = new WispStepResult { StepId = "skipped", StepIndex = 1, IsSuccess = true, WasSkipped = true, Duration = TimeSpan.Zero };
        prior["failed"] = new WispStepResult { StepId = "failed", StepIndex = 2, IsSuccess = false, FailureHandled = true, Duration = TimeSpan.Zero };

        Assert.AreEqual(true, WispCondition.Evaluate(Json("""{"eq":["{{steps.plain.result}}","DONE"]}"""), prior, null, out _));
        Assert.AreEqual(false, WispCondition.Evaluate(Json("""{"ran":"skipped"}"""), prior, null, out _));
        Assert.AreEqual(false, WispCondition.Evaluate(Json("""{"ran":"failed"}"""), prior, null, out _));
        Assert.AreEqual(false, WispCondition.Evaluate(Json("""{"exists":"{{steps.skipped.result}}"}"""), prior, null, out _));
    }

    [TestMethod]
    public void AndOr_StopAtTheFirstDecidingBranch()
    {
        var prior = Prior(("check", Ticket));
        prior["close"] = new WispStepResult { StepId = "close", StepIndex = 1, IsSuccess = true, WasSkipped = true, SkipReason = "when", Duration = TimeSpan.Zero };

        var ranThenRead = Json("""{"and":[{"ran":"close"},{"eq":["{{steps.close.result.ok}}",true]}]}""");
        Assert.AreEqual(false, WispCondition.Evaluate(ranThenRead, prior, null, out var error));
        Assert.IsNull(error);

        var notRanOrRead = Json("""{"or":[{"not":{"ran":"close"}},{"eq":["{{steps.close.result.ok}}",false]}]}""");
        Assert.AreEqual(true, WispCondition.Evaluate(notRanOrRead, prior, null, out error));
        Assert.IsNull(error);

        // The other order reaches the broken read first.
        var readThenRan = Json("""{"and":[{"eq":["{{steps.close.result.ok}}",true]},{"ran":"close"}]}""");
        Assert.IsNull(WispCondition.Evaluate(readThenRan, prior, null, out error));
        StringAssert.Contains(error!, "was skipped");
    }

    [TestMethod]
    public void Evaluate_ReadsTheForEachElement()
    {
        var item = new ForEachItem(Json("""{"id":"m2","unread":true,"size":12}"""), 4, "msg");
        var prior = Prior();

        Assert.AreEqual(true, WispCondition.Evaluate(Json("""{"eq":["{{item.unread}}",true]}"""), prior, item, out _));
        Assert.AreEqual(true, WispCondition.Evaluate(Json("""{"gt":["{{msg.size}}",10]}"""), prior, item, out _));
        Assert.AreEqual(true, WispCondition.Evaluate(Json("""{"eq":["{{item_index}}",4]}"""), prior, item, out _));
        Assert.IsNull(WispCondition.Evaluate(Json("""{"eq":["{{item.missing}}",1]}"""), prior, item, out var error));
        StringAssert.Contains(error!, "was not found in the current item");
    }

    // ── Validation before any step runs ──────────────────────────────────────

    [TestMethod]
    [DataRow("""{"equals":["a","b"]}""", "'equals' is not an operator")]
    [DataRow("""{"eq":["a"]}""", "exactly two operands")]
    [DataRow("""{"eq":"a"}""", "exactly two operands")]
    [DataRow("""{"eq":[1,1],"ne":[1,2]}""", "exactly one operator")]
    [DataRow("""true""", "a condition is an object")]
    [DataRow("\"{{steps.check.result.urgent}}\"", "To test a value for true")]
    [DataRow("""{"and":[]}""", "one or more conditions")]
    [DataRow("""{"not":{"eq":["a"]}}""", "exactly two operands")]
    [DataRow("""{"ran":"later"}""", "not an earlier step")]
    [DataRow("""{"ran":5}""", "takes the id of an earlier step")]
    [DataRow("""{"eq":[{"count":"{{steps.check.result.tags}}"},2]}""", "'count' can't be used inside an operand")]
    [DataRow("""{"eq":[{"not":{"ran":"check"}},true]}""", "'not' can't be used inside an operand")]
    [DataRow("""{"exists":["{{steps.check.result.a}}","{{steps.check.result.b}}"]}""", "'exists' takes one operand")]
    [DataRow("""{"eq":["{{steps.later.result.x}}",1]}""", "reads step 'later'")]
    [DataRow("""{"eq":["{{steps.nope.result}}",1]}""", "reads step 'nope'")]
    [DataRow("""{"eq":["{{item.id}}",1]}""", "has no 'for_each'")]
    [DataRow("""{"eq":["{{steps.check.results.status}}","open"]}""", "is not a template a condition can read")]
    [DataRow("""{"eq":["{{ steps.check.result.status }}","open"]}""", "is not a template a condition can read")]
    [DataRow("""{"eq":["{{steps.check.result.items[0]}}","open"]}""", "is not a template a condition can read")]
    [DataRow("""{"eq":["{{steps.check.output_to}}","x"]}""", "is not a template a condition can read")]
    [DataRow("""{"eq":["state: {{status}}","state: open"]}""", "{{status}} is not a template")]
    public async Task MalformedWhen_FailsTheWispBeforeAnyStepRuns(string when, string expected)
    {
        var (executor, registry) = Create();
        var search = Register(registry, "web_search", "{}");

        var result = await executor.ExecuteAsync(Wisp(
            Step("check"),
            Step("act") with { When = Json(when) },
            Step("later")), "wisp-w", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(0, search.Calls.Count);
        var failed = result.StepResults.Single();
        Assert.AreEqual("act", failed.StepId);
        Assert.AreEqual(FailureCategory.Structural, failed.Error!.Category);
        StringAssert.Contains(failed.Error.Message, expected);
    }

    // ── In the executor ──────────────────────────────────────────────────────

    [TestMethod]
    public async Task IfElse_RunsTheBranchWhoseConditionHolds_AndReportsTheOtherAsSkipped()
    {
        var (executor, registry) = Create();
        Register(registry, "web_search", Ticket);
        var browse = Register(registry, "web_browse", "page");

        var result = await executor.ExecuteAsync(Wisp(
            Step("check"),
            Browse("close", "https://close") with { When = Json("""{"eq":["{{steps.check.result.status}}","resolved"]}""") },
            Browse("nudge", "https://nudge") with { When = Json("""{"ne":["{{steps.check.result.status}}","resolved"]}""") }),
            "wisp-w", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        Assert.AreEqual("https://nudge", Arg(browse.Calls.Single(), "url"));
        var close = result.StepResults[1];
        Assert.IsTrue(close.WasSkipped);
        Assert.AreEqual("when", close.SkipReason);
        Assert.IsNull(result.StepResults[2].SkipReason);
        CollectionAssert.AreEqual(new[] { "close" }, SpawnWispsExecutor.GuardSkippedSteps(result)!.ToArray());

        var text = SpawnWispsExecutor.FormatBatchResult(Batch(result));
        StringAssert.Contains(text, "Skipped by 'when' (condition was false, so this step did NOT run): close");
    }

    [TestMethod]
    public async Task ConditionThatCannotBeEvaluated_FailsTheStep_AndRunsNothingAfter()
    {
        var (executor, registry) = Create();
        Register(registry, "web_search", Ticket);
        var browse = Register(registry, "web_browse", "page");

        var result = await executor.ExecuteAsync(Wisp(
            Step("check"),
            Browse("close", "https://close") with { When = Json("""{"eq":["{{steps.check.result.state}}","resolved"]}""") }),
            "wisp-w", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(0, browse.Calls.Count);
        var error = result.FailedStep!.Error!;
        Assert.AreEqual(FailureCategory.Data, error.Category);
        StringAssert.Contains(error.Message, "could not evaluate its 'when'");
        StringAssert.Contains(error.Message, "status");
    }

    [TestMethod]
    public async Task StepUsingASkippedStepsResult_Fails_NamingTheGuardToAdd()
    {
        var (executor, registry) = Create();
        Register(registry, "web_search", Ticket);
        var browse = Register(registry, "web_browse", "page");

        var result = await executor.ExecuteAsync(Wisp(
            Step("check"),
            Browse("close", "https://close") with { When = Json("""{"eq":["{{steps.check.result.status}}","resolved"]}""") },
            Browse("report", "https://report?r={{steps.close.result}}")),
            "wisp-w", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(0, browse.Calls.Count);
        var error = result.FailedStep!.Error!;
        Assert.AreEqual("report", result.FailedStep.StepId);
        Assert.AreEqual(FailureCategory.Structural, error.Category);
        StringAssert.Contains(error.Message, "step 'close' was skipped by its 'when'");
        StringAssert.Contains(error.Message, """{ "ran": "close" }""");
    }

    [TestMethod]
    public async Task GuardedDependents_AreSkippedTogether_AndTheWispSucceeds()
    {
        var (executor, registry) = Create();
        Register(registry, "web_search", Ticket);
        var browse = Register(registry, "web_browse", "page");

        var result = await executor.ExecuteAsync(Wisp(
            Step("check"),
            Browse("close", "https://close") with { When = Json("""{"eq":["{{steps.check.result.status}}","resolved"]}""") },
            Browse("report", "https://report?r={{steps.close.result}}") with { When = Json("""{"ran":"close"}""") },
            Browse("always", "https://always")),
            "wisp-w", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        Assert.AreEqual("https://always", Arg(browse.Calls.Single(), "url"));
        CollectionAssert.AreEqual(new[] { "close", "report" }, SpawnWispsExecutor.GuardSkippedSteps(result)!.ToArray());
    }

    [TestMethod]
    public async Task InputsAreFilledInWhen_WithTheirType()
    {
        var (executor, registry) = Create();
        var search = Register(registry, "web_search", "{}");

        var definition = Wisp(Step("act") with { When = Json("""{"and":[{"eq":["{{inputs.enabled}}",true]},{"gt":["{{inputs.max}}",5]}]}""") })
            with { Inputs = Json("""{"enabled":true,"max":10}""") };
        var disabled = definition with { Inputs = Json("""{"enabled":false,"max":10}""") };

        Assert.IsTrue((await executor.ExecuteAsync(definition, "wisp-w", CancellationToken.None)).IsSuccess);
        Assert.AreEqual(1, search.Calls.Count);
        var skipped = await executor.ExecuteAsync(disabled, "wisp-w2", CancellationToken.None);
        Assert.IsTrue(skipped.IsSuccess);
        Assert.AreEqual("when", skipped.StepResults[0].SkipReason);
        Assert.AreEqual(1, search.Calls.Count);
    }

    [TestMethod]
    public async Task OnFailure_AppliesToAGuardThatCannotBeEvaluated_AndSkipToTargetsAreStillGuarded()
    {
        var (executor, registry) = Create();
        Register(registry, "web_search", Ticket);
        var browse = Register(registry, "web_browse", "page");

        var result = await executor.ExecuteAsync(Wisp(
            Step("check"),
            Browse("close", "https://close") with
            {
                When = Json("""{"eq":["{{steps.check.result.state}}","resolved"]}"""),
                OnFailure = new OnFailureAction { Action = "skip_to", SkipTo = "cleanup" }
            },
            Browse("middle", "https://middle"),
            Browse("cleanup", "https://cleanup") with { When = Json("""{"eq":["{{steps.check.result.status}}","closed"]}""") },
            Browse("last", "https://last")),
            "wisp-w", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual("https://last", Arg(browse.Calls.Single(), "url"));
        Assert.IsTrue(result.StepResults[1].FailureHandled);
        Assert.AreEqual("on_failure", result.StepResults[2].SkipReason);
        Assert.AreEqual("when", result.StepResults[3].SkipReason);
    }

    // ── for_each ─────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task ForEach_GuardThatReadsTheElement_FiltersIt()
    {
        var (executor, registry) = Create();
        Register(registry, "web_search", """{"items":[{"id":"a","unread":true},{"id":"b","unread":false},{"id":"c","unread":true}]}""");
        var browse = Register(registry, "web_browse", "page");

        var result = await executor.ExecuteAsync(Wisp(
            Step("search"),
            Fetch() with { When = Json("""{"eq":["{{item.unread}}",true]}""") }), "wisp-w", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        CollectionAssert.AreEquivalent(new[] { "a", "c" }, browse.Calls.Select(c => Arg(c, "url")).ToArray());
        var step = result.StepResults[1];
        Assert.AreEqual(3, step.ItemOutcome!.Total);
        Assert.AreEqual(2, step.ItemOutcome.Succeeded);
        Assert.AreEqual(1, step.ItemOutcome.Filtered);
        Assert.AreEqual(0, step.ItemOutcome.Skipped);
        var entries = JsonDocument.Parse(step.Content!).RootElement;
        Assert.AreEqual("""{"index":1,"ok":false,"skipped":true,"reason":"when"}""", entries[1].GetRawText());
        Assert.IsTrue(entries[0].GetProperty("ok").GetBoolean());

        StringAssert.Contains(SpawnWispsExecutor.FormatBatchResult(Batch(result)), "Step fetch: 1 of 3 items skipped by 'when'");
        Assert.AreEqual(1, SpawnWispsExecutor.SummarizeIteratedSteps(result)!.Single().Filtered);
    }

    [TestMethod]
    public async Task ForEach_GuardThatKeepsNothing_Succeeds_UnderEitherFailureMode()
    {
        foreach (var mode in new[] { "abort", "continue" })
        {
            var (executor, registry) = Create();
            Register(registry, "web_search", """{"items":[{"id":"a","unread":false},{"id":"b","unread":false}]}""");
            var browse = Register(registry, "web_browse", "page");

            var result = await executor.ExecuteAsync(Wisp(
                Step("search"),
                Fetch() with { OnItemFailure = mode, When = Json("""{"eq":["{{item.unread}}",true]}""") }), "wisp-w", CancellationToken.None);

            Assert.IsTrue(result.IsSuccess, mode);
            Assert.AreEqual(0, browse.Calls.Count);
            Assert.AreEqual(2, result.StepResults[1].ItemOutcome!.Filtered);
        }
    }

    [TestMethod]
    public async Task ForEach_ElementGuardThatCannotBeEvaluated_FailsThatElement()
    {
        var (executor, registry) = Create();
        Register(registry, "web_search", """{"items":[{"id":"a","unread":true},{"id":"b"}]}""");
        var browse = Register(registry, "web_browse", "page");

        var result = await executor.ExecuteAsync(Wisp(
            Step("search"),
            Fetch() with { When = Json("""{"eq":["{{item.unread}}",true]}""") }), "wisp-w", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(1, browse.Calls.Count);
        StringAssert.Contains(result.FailedStep!.Error!.Message, "Item 1 of 2 failed");
        StringAssert.Contains(result.FailedStep.Error.Message, "could not evaluate 'when'");
    }

    [TestMethod]
    public async Task ForEach_StepLevelGuard_IsDecidedBeforeTheSourceIsResolved()
    {
        var (executor, registry) = Create();
        Register(registry, "web_search", Ticket);
        var browse = Register(registry, "web_browse", "page");

        var result = await executor.ExecuteAsync(Wisp(
            Step("check"),
            Step("list") with { When = Json("""{"eq":["{{steps.check.result.status}}","resolved"]}""") },
            Fetch("{{steps.list.result.items}}") with { When = Json("""{"ran":"list"}""") }), "wisp-w", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        Assert.AreEqual(0, browse.Calls.Count);
        Assert.AreEqual("when", result.StepResults[2].SkipReason);
        Assert.IsNull(result.StepResults[2].ItemOutcome);
    }

    [TestMethod]
    public async Task ForEach_OneGuardCanRequireTheSourceStepAndFilterTheElements()
    {
        var guard = """{"and":[{"ran":"list"},{"eq":["{{item.unread}}",true]}]}""";
        foreach (var (status, expectedCalls) in new[] { ("open", 0), ("resolved", 1) })
        {
            var (executor, registry) = Create();
            Register(registry, "web_search", $$"""{"status":"{{status}}","items":[{"id":"a","unread":true},{"id":"b","unread":false}]}""");
            var browse = Register(registry, "web_browse", "page");

            var result = await executor.ExecuteAsync(Wisp(
                Step("check"),
                Step("list") with { When = Json("""{"eq":["{{steps.check.result.status}}","resolved"]}""") },
                Fetch("{{steps.list.result.items}}") with { When = Json(guard) }), "wisp-w", CancellationToken.None);

            Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
            Assert.AreEqual(expectedCalls, browse.Calls.Count, status);
            Assert.AreEqual(expectedCalls == 0 ? "when" : null, result.StepResults[2].SkipReason, status);
        }
    }

    [TestMethod]
    public void IsFalseForEveryElement_OnlyWhenNoElementCouldChangeIt()
    {
        var prior = Prior(("check", Ticket));
        prior["list"] = new WispStepResult { StepId = "list", StepIndex = 1, IsSuccess = true, WasSkipped = true, SkipReason = "when", Duration = TimeSpan.Zero };

        bool Decided(string condition) => WispCondition.IsFalseForEveryElement(Json(condition), prior, "msg");

        Assert.IsTrue(Decided("""{"and":[{"ran":"list"},{"eq":["{{item.unread}}",true]}]}"""));
        Assert.IsTrue(Decided("""{"and":[{"eq":["{{msg.unread}}",true]},{"ran":"list"}]}"""));
        Assert.IsFalse(Decided("""{"or":[{"ran":"list"},{"eq":["{{item.unread}}",true]}]}"""));
        Assert.IsFalse(Decided("""{"and":[{"ran":"check"},{"eq":["{{item.unread}}",true]}]}"""));
        Assert.IsTrue(Decided("""{"not":{"or":[{"not":{"ran":"list"}},{"eq":["{{item_index}}",0]}]}}"""));
        // A part that can't be decided is left for the per-element evaluation to report.
        Assert.IsFalse(Decided("""{"and":[{"eq":["{{steps.list.result.x}}",1]},{"ran":"list"},{"eq":["{{item.unread}}",true]}]}"""));
    }

    [TestMethod]
    public async Task LlmStep_WhoseGuardIsFalse_IsSkippedWithoutRunningTheModel()
    {
        var (executor, registry) = Create(); // no LLM runner: running the step would fail
        Register(registry, "web_search", Ticket);

        var result = await executor.ExecuteAsync(Wisp(
            Step("check"),
            new WispStep
            {
                Id = "summarize", Mode = StepMode.Llm, Prompt = "Summarize the ticket.",
                When = Json("""{"eq":["{{steps.check.result.status}}","resolved"]}""")
            }), "wisp-w", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        Assert.AreEqual("when", result.StepResults[1].SkipReason);
    }

    [TestMethod]
    public async Task ForEach_OverASkippedStep_Fails_NamingTheGuardToAdd()
    {
        var (executor, registry) = Create();
        Register(registry, "web_search", Ticket);
        Register(registry, "web_browse", "page");

        var result = await executor.ExecuteAsync(Wisp(
            Step("check"),
            Step("list") with { When = Json("""{"eq":["{{steps.check.result.status}}","resolved"]}""") },
            Fetch("{{steps.list.result.items}}")), "wisp-w", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        StringAssert.Contains(result.FailedStep!.Error!.Message, "skipped by its 'when'");
        StringAssert.Contains(result.FailedStep.Error.Message, """{ "ran": "list" }""");
    }

    [TestMethod]
    public async Task ForEach_MistypedElementTemplate_IsRefusedUpFront()
    {
        var (executor, registry) = Create();
        var search = Register(registry, "web_search", """{"items":[{"id":"a"}]}""");

        var result = await executor.ExecuteAsync(Wisp(
            Step("search"),
            Fetch() with { As = "msg", When = Json("""{"eq":["{{mgs.unread}}",true]}""") }), "wisp-w", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(0, search.Calls.Count);
        StringAssert.Contains(result.FailedStep!.Error!.Message, "{{mgs.unread}} is not a template");
    }

    [TestMethod]
    public async Task StepReadingASkippedStepsOutputFile_Fails_InsteadOfReadingAStaleFile()
    {
        var (executor, registry) = Create();
        Register(registry, "web_search", Ticket);
        var browse = Register(registry, "web_browse", "page");

        var result = await executor.ExecuteAsync(Wisp(
            Step("check"),
            Browse("fetch", "https://fetch") with
            {
                OutputTo = "wisp-data/mail.json",
                When = Json("""{"eq":["{{steps.check.result.status}}","resolved"]}""")
            },
            Browse("use", "https://use") with { InputFrom = "wisp-data/mail.json" }),
            "wisp-w", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(0, browse.Calls.Count);
        Assert.AreEqual("use", result.FailedStep!.StepId);
        StringAssert.Contains(result.FailedStep.Error!.Message, "the output file of step 'fetch'");
        StringAssert.Contains(result.FailedStep.Error.Message, """{ "ran": "fetch" }""");
    }

    [TestMethod]
    public async Task BatchSummary_NamesTheStepsSkippedByWhen()
    {
        var registry = new FakeToolRegistry();
        var memory = new ConcurrentWorkingMemory();
        var options = new WispOptions();
        Register(registry, "web_search", Ticket);
        var spawn = new SpawnWispsExecutor(
            new WispExecutor(registry, memory, agentLoopRunner: null!, options, NullLogger<WispExecutor>.Instance),
            executionLog: null, feedbackStore: null, memory, options, NullLogger<SpawnWispsExecutor>.Instance);

        var response = await spawn.ExecuteAsync(new ToolInvokeRequest
        {
            ToolCallId = "tc", ToolName = "spawn_wisps", SessionId = "s1",
            Arguments = """
                {"definitions":[{"description":"guarded","steps":[
                  {"id":"check","mode":"Direct","gateway":"Web","tool":"web_search","params":{"query":"q"}},
                  {"id":"act","mode":"Direct","gateway":"Web","tool":"web_search","params":{"query":"q"},
                   "when":{"eq":["{{steps.check.result.status}}","resolved"]}}]}]}
                """
        }, CancellationToken.None);

        Assert.IsFalse(response.IsError, response.Content);
        StringAssert.Contains(response.Content!, "Skipped by 'when'");
        var summary = JsonDocument.Parse(memory.Store.Single(e => e.Key.EndsWith("/summary", StringComparison.Ordinal)).Value).RootElement;
        var wisp = summary.GetProperty("wisps")[0];
        Assert.AreEqual("act", wisp.GetProperty("skippedByWhen")[0].GetString());
    }

    // ── Hashes ───────────────────────────────────────────────────────────────

    [TestMethod]
    public void When_IsPartOfBothHashes_AndAbsentFromThemWhenUnset()
    {
        var plain = Wisp(Step("check"));
        var guarded = Wisp(Step("check") with { When = Json("""{"eq":[1,1]}""") });
        var otherGuard = Wisp(Step("check") with { When = Json("""{"eq":[1,2]}""") });
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        Assert.IsFalse(JsonSerializer.Serialize(plain, options).Contains("\"when\"", StringComparison.Ordinal));
        Assert.AreNotEqual(SpawnWispsExecutor.ComputeShapeHash(plain), SpawnWispsExecutor.ComputeShapeHash(guarded));
        Assert.AreNotEqual(SpawnWispsExecutor.ComputeShapeHash(guarded), SpawnWispsExecutor.ComputeShapeHash(otherGuard));
        Assert.AreEqual(SpawnWispsExecutor.ComputeShapeHash(guarded),
            SpawnWispsExecutor.ComputeShapeHash(Wisp(Step("check") with { When = Json("""
                { "eq" : [ 1,
                           1 ] }
                """) })), "spacing is not part of the shape");
    }

    [TestMethod]
    public void When_IsParsedFromTheDefinitionJson()
    {
        var definition = SpawnWispsExecutor.ParseDefinition("""
            {"description":"d","steps":[
              {"id":"check","mode":"Direct","gateway":"Web","tool":"web_search","params":{"query":"q"}},
              {"id":"act","mode":"Direct","gateway":"Web","tool":"web_search","params":{"query":"q"},
               "when":{"eq":["{{steps.check.result.status}}","open"]}}]}
            """, out var error);

        Assert.IsNull(error);
        Assert.IsNull(definition!.Steps[0].When);
        Assert.AreEqual(JsonValueKind.Object, definition.Steps[1].When!.Value.ValueKind);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static Dictionary<string, WispStepResult> Prior(params (string Id, string Content)[] steps)
    {
        var prior = new Dictionary<string, WispStepResult>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < steps.Length; i++)
            prior[steps[i].Id] = new WispStepResult
            {
                StepId = steps[i].Id, StepIndex = i, IsSuccess = true, Content = steps[i].Content, Duration = TimeSpan.Zero
            };
        return prior;
    }

    private static (WispExecutor Executor, FakeToolRegistry Registry) Create()
    {
        var registry = new FakeToolRegistry();
        var executor = new WispExecutor(registry, new ConcurrentWorkingMemory(), agentLoopRunner: null!,
            new WispOptions(), NullLogger<WispExecutor>.Instance);
        return (executor, registry);
    }

    private static DelegateToolExecutor Register(FakeToolRegistry registry, string name, string content)
    {
        var executor = new DelegateToolExecutor(_ => Task.FromResult(
            new ToolInvokeResponse { ToolCallId = "c", ToolName = name, Content = content }));
        registry.Register(new ToolRegistration { Name = name, Description = name, Source = "web" }, executor);
        return executor;
    }

    private static string Arg(ToolInvokeRequest request, string name) =>
        JsonDocument.Parse(request.Arguments!).RootElement.GetProperty(name).GetString()!;

    private static WispStep Step(string id) => new()
    {
        Id = id, Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_search", Params = Json("""{"query":"q"}""")
    };

    private static WispStep Browse(string id, string url) => new()
    {
        Id = id, Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_browse",
        Params = Json(JsonSerializer.Serialize(new { url }))
    };

    private static WispStep Fetch(string source = "{{steps.search.result.items}}") => new()
    {
        Id = "fetch", Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_browse",
        ForEach = source, Params = Json("""{"url":"{{item.id}}"}""")
    };

    private static WispDefinition Wisp(params WispStep[] steps) => new() { Description = "when test", Steps = steps };

    private static WispBatchResult Batch(WispExecutionResult result) => new()
    {
        BatchId = "batch-test",
        Results = [result],
        TotalDuration = result.Duration
    };
}
