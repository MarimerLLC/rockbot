using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Tools;
using RockBot.Wisp;

namespace RockBot.Wisp.Tests;

/// <summary>
/// Chained fan-out (#899): a <c>for_each</c> step over an earlier <c>for_each</c> step's result,
/// which is how a loop body of several steps is written.
/// </summary>
[TestClass]
public class WispChainedForEachTests
{
    private const string Messages = """{"messages":[{"id":"m1","thread":"t1","size":10},{"id":"m2","thread":"t2","size":20},{"id":"m3","thread":"t3","size":30}]}""";

    [TestMethod]
    public async Task SecondForEach_RunsOverTheFirstOnesEntries_ReadingResultAndCarriedSource()
    {
        var (executor, registry) = Create();
        Register(registry, "web_search", _ => Ok(Messages));
        Register(registry, "web_browse", r => Ok($$"""{"category":"cat-{{Arg(r, "url")}}"}"""));
        var label = Register(registry, "label", _ => Ok("labelled"));

        var result = await executor.ExecuteAsync(Wisp(
            Search(),
            Fetch() with { Carry = Json("""["id","thread","missing"]""") },
            new WispStep
            {
                Id = "file", Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_browse",
                ForEach = "{{steps.fetch.result}}", As = "got",
                When = Json("""{"eq":["{{got.ok}}",true]}"""),
                Params = Json("""{"url":"{{got.source.id}}/{{got.source.thread}}/{{got.result.category}}/{{item_index}}"}""")
            }), "wisp-c", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        var first = JsonDocument.Parse(result.StepResults[1].Content!).RootElement;
        Assert.AreEqual("""{"id":"m1","thread":"t1"}""", first[0].GetProperty("source").GetRawText());
        Assert.AreEqual(3, result.StepResults[2].ItemOutcome!.Succeeded);
        var second = JsonDocument.Parse(result.StepResults[2].Content!).RootElement;
        Assert.AreEqual(3, second.GetArrayLength());
        Assert.IsFalse(second[0].TryGetProperty("source", out _), "the second step didn't ask to carry");
        Assert.AreEqual(0, label.Calls.Count);
    }

    [TestMethod]
    public async Task ThreeStages_CarryTheOriginalElementThrough()
    {
        var (executor, registry) = Create();
        Register(registry, "web_search", _ => Ok(Messages));
        var browse = Register(registry, "web_browse", r => Ok($$"""{"seen":"{{Arg(r, "url")}}"}"""));

        var result = await executor.ExecuteAsync(Wisp(
            Search(),
            Fetch() with { Carry = Json("""["id"]""") },
            new WispStep
            {
                Id = "classify", Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_browse",
                ForEach = "{{steps.fetch.result}}", Carry = Json("""["source"]"""),
                Params = Json("""{"url":"classify:{{item.source.id}}"}""")
            },
            new WispStep
            {
                Id = "file", Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_browse",
                ForEach = "{{steps.classify.result}}",
                Params = Json("""{"url":"file:{{item.source.source.id}}:{{item.result.seen}}"}""")
            }), "wisp-c", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        CollectionAssert.AreEquivalent(
            new[] { "file:m1:classify:m1", "file:m2:classify:m2", "file:m3:classify:m3" },
            browse.Calls.Select(c => Arg(c, "url")).Where(u => u.StartsWith("file:", StringComparison.Ordinal)).ToArray());
    }

    [TestMethod]
    public async Task MistakeInALaterStage_FailsTheWispBeforeTheFirstStageRuns()
    {
        var (executor, registry) = Create();
        var search = Register(registry, "web_search", _ => Ok(Messages));
        var browse = Register(registry, "web_browse", _ => Ok("page"));

        var result = await executor.ExecuteAsync(Wisp(
            Search(),
            Fetch(),
            new WispStep
            {
                Id = "file", Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_browse",
                ForEach = "{{steps.fetch.result}}", Params = Json("""{"url":"{{item.id}}"}""")
            }), "wisp-c", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(0, search.Calls.Count);
        Assert.AreEqual(0, browse.Calls.Count);
        var failed = result.StepResults.Single();
        Assert.AreEqual("file", failed.StepId);
        Assert.AreEqual(2, failed.StepIndex);
        StringAssert.Contains(failed.Error!.Message, "are its entries");
    }

    [TestMethod]
    public async Task MalformedForEachStep_BehindAFalseGuard_StillFailsTheWispUpFront()
    {
        var (executor, registry) = Create();
        var search = Register(registry, "web_search", _ => Ok(Messages));

        var result = await executor.ExecuteAsync(Wisp(
            Search(),
            Fetch() with { MaxItems = 0, When = Json("""{"eq":[1,2]}""") }), "wisp-c", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(0, search.Calls.Count);
        StringAssert.Contains(result.StepResults.Single().Error!.Message, "'max_items' must be at least 1");
    }

    [TestMethod]
    public async Task GuardOnOk_PassesOnlyTheElementsWhoseFirstCallSucceeded()
    {
        var (executor, registry) = Create();
        Register(registry, "web_search", _ => Ok(Messages));
        var browse = Register(registry, "web_browse", r =>
            Arg(r, "url") == "m2" ? new ToolInvokeResponse { ToolCallId = "c", ToolName = "t", Content = "not found", IsError = true }
            : Ok($$"""{"fetched":"{{Arg(r, "url")}}"}"""));

        var result = await executor.ExecuteAsync(Wisp(
            Search(),
            Fetch() with { Carry = Json("true"), OnItemFailure = "continue" },
            new WispStep
            {
                Id = "file", Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_browse",
                ForEach = "{{steps.fetch.result}}", As = "got",
                When = Json("""{"eq":["{{got.ok}}",true]}"""),
                Params = Json("""{"url":"file:{{got.source.id}}:{{got.source.size}}:{{got.result.fetched}}"}""")
            }), "wisp-c", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        CollectionAssert.AreEquivalent(
            new[] { "file:m1:10:m1", "file:m3:30:m3" },
            browse.Calls.Select(c => Arg(c, "url")).Where(u => u.StartsWith("file:", StringComparison.Ordinal)).ToArray());

        var fetched = JsonDocument.Parse(result.StepResults[1].Content!).RootElement;
        Assert.AreEqual("""{"id":"m2","thread":"t2","size":20}""", fetched[1].GetProperty("source").GetRawText(), "a failed entry keeps its source");
        Assert.IsFalse(fetched[1].GetProperty("ok").GetBoolean());

        var filed = result.StepResults[2].ItemOutcome!;
        Assert.AreEqual(2, filed.Succeeded);
        Assert.AreEqual(1, filed.Filtered);
        Assert.AreEqual(0, filed.Failed);
    }

    [TestMethod]
    public async Task WithoutAGuard_AnEntryWithNoResult_FailsAsAnElement_AndIsNotSentToTheTool()
    {
        var (executor, registry) = Create();
        Register(registry, "web_search", _ => Ok(Messages));
        var browse = Register(registry, "web_browse", r =>
            Arg(r, "url") == "m1" ? new ToolInvokeResponse { ToolCallId = "c", ToolName = "t", Content = "boom", IsError = true }
            : Ok($$"""{"fetched":"{{Arg(r, "url")}}"}"""));

        var result = await executor.ExecuteAsync(Wisp(
            Search(),
            Fetch() with { OnItemFailure = "continue" },
            new WispStep
            {
                Id = "file", Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_browse",
                ForEach = "{{steps.fetch.result}}", OnItemFailure = "continue",
                Params = Json("""{"url":"file:{{item.result.fetched}}"}""")
            }), "wisp-c", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        var filed = browse.Calls.Select(c => Arg(c, "url")).Where(u => u.StartsWith("file:", StringComparison.Ordinal)).ToList();
        CollectionAssert.AreEquivalent(new[] { "file:m2", "file:m3" }, filed, "no call carried a literal template");
        var entries = JsonDocument.Parse(result.StepResults[2].Content!).RootElement;
        Assert.IsFalse(entries[0].GetProperty("ok").GetBoolean());
        StringAssert.Contains(entries[0].GetProperty("error").GetString()!, "{{item.result.fetched}} did not resolve for this element");
        StringAssert.Contains(entries[0].GetProperty("error").GetString()!, "index, ok, error");
        Assert.AreEqual(1, result.StepResults[2].ItemOutcome!.Failed);
    }

    [TestMethod]
    public async Task PlainForEach_KeepsLeavingAnUnresolvedTemplateLiteral_AndScriptsAreLeftAlone()
    {
        var (executor, registry) = Create();
        Register(registry, "web_search", _ => Ok("""{"messages":[{"id":"m1"},{"name":"no id"}]}"""));
        var browse = Register(registry, "web_browse", _ => Ok("page"));

        var result = await executor.ExecuteAsync(Wisp(Search(), Fetch()), "wisp-c", CancellationToken.None);

        // #779's rule for a for_each over an ordinary list is unchanged.
        Assert.IsTrue(result.IsSuccess);
        CollectionAssert.AreEqual(new[] { "m1", "{{item.id}}" }, browse.Calls.Select(c => Arg(c, "url")).ToArray());

        var script = new WispStep
        {
            Id = "s", Mode = StepMode.Direct, Gateway = GatewayType.Script, ForEach = "{{steps.search.result.messages}}",
            Params = Json("""{"script":"print('{{item.nope}}')"}""")
        };
        Assert.IsNull(ForEachStepValidator.UnresolvedForElement(script, new ForEachItem(Json("""{"id":"m1"}"""), 0)));
    }

    [TestMethod]
    [DataRow("""{"url":"{{got.id}}"}""", null, "are its entries")]
    [DataRow("""{"url":"{{got.source.id}}"}""", null, "doesn't keep its source elements")]
    [DataRow("""{"url":"{{got.source.thread}}"}""", """["id"]""", "doesn't keep 'thread'")]
    [DataRow("""{"url":"{{item.messageId}}"}""", "true", "are its entries")]
    public void ChainedStep_ReadingWhatAnEntryDoesNotHave_IsRefused(string paramsJson, string? carry, string expected)
    {
        var second = new WispStep
        {
            Id = "file", Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_browse",
            ForEach = "{{steps.fetch.result}}", As = "got", Params = Json(paramsJson)
        };
        var definition = Wisp(Search(), Fetch() with { Carry = carry is null ? null : Json(carry) }, second);

        var error = ForEachStepValidator.Validate(second, 2, definition);

        Assert.AreEqual(FailureCategory.Structural, error!.Category);
        StringAssert.Contains(error.Message, expected);
    }

    [TestMethod]
    public void ChainedStep_ReadingEntryFields_OrAPathIntoTheFirstResult_IsAccepted()
    {
        var entryFields = new WispStep
        {
            Id = "file", Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_browse",
            ForEach = "{{steps.fetch.result}}", As = "got",
            When = Json("""{"eq":["{{got.ok}}",true]}"""),
            Params = Json("""{"url":"{{got.source.id}}/{{got.result.any.thing}}/{{got.index}}/{{item_index}}/{{got}}"}""")
        };
        // A path into the first step's result is some other list: nothing is known about its elements.
        var intoResult = entryFields with { ForEach = "{{steps.search.result.messages}}", Params = Json("""{"url":"{{got.id}}"}"""), When = null };

        Assert.IsNull(ForEachStepValidator.Validate(entryFields, 2, Wisp(Search(), Fetch() with { Carry = Json("true") }, entryFields)));
        Assert.IsNull(ForEachStepValidator.Validate(intoResult, 2, Wisp(Search(), Fetch(), intoResult)));
    }

    [TestMethod]
    public async Task Carry_OfAScalarElement_KeepsTheElement_AndTrueKeepsEverything()
    {
        var (executor, registry) = Create();
        Register(registry, "web_search", _ => Ok("""["https://a","https://b"]"""));
        Register(registry, "web_browse", _ => Ok("page"));

        var result = await executor.ExecuteAsync(Wisp(
            Search(),
            Fetch("{{steps.search.result}}") with { Params = Json("""{"url":"{{item}}"}"""), Carry = Json("""["id"]""") }),
            "wisp-c", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        var entries = JsonDocument.Parse(result.StepResults[1].Content!).RootElement;
        Assert.AreEqual("https://b", entries[1].GetProperty("source").GetString());
    }

    [TestMethod]
    [DataRow("false", "'carry' is true")]
    [DataRow("[]", "'carry' is true")]
    [DataRow("\"id\"", "'carry' is true")]
    [DataRow("""["id",3]""", "got 3 in the list")]
    [DataRow("""["a.b"]""", "no paths")]
    public async Task Carry_ThatIsMalformed_FailsTheStep(string carry, string expected)
    {
        var (executor, registry) = Create();
        Register(registry, "web_search", _ => Ok(Messages));
        var browse = Register(registry, "web_browse", _ => Ok("page"));

        var result = await executor.ExecuteAsync(Wisp(Search(), Fetch() with { Carry = Json(carry) }), "wisp-c", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(0, browse.Calls.Count);
        Assert.AreEqual(FailureCategory.Structural, result.FailedStep!.Error!.Category);
        StringAssert.Contains(result.FailedStep.Error.Message, expected);
    }

    [TestMethod]
    public void Carry_OnAStepWithoutForEach_IsRefused_AndItIsPartOfTheShape()
    {
        var stray = Search() with { Carry = Json("true") };
        var definition = Wisp(stray);

        StringAssert.Contains(ForEachStepValidator.Validate(stray, 0, definition)!.Message, "sets carry but has no 'for_each'");

        var plain = Wisp(Search(), Fetch());
        var carrying = Wisp(Search(), Fetch() with { Carry = Json("""["id"]""") });
        var respaced = Wisp(Search(), Fetch() with { Carry = Json("""[ "id" ]""") });
        Assert.AreNotEqual(SpawnWispsExecutor.ComputeShapeHash(plain), SpawnWispsExecutor.ComputeShapeHash(carrying));
        Assert.AreEqual(SpawnWispsExecutor.ComputeShapeHash(carrying), SpawnWispsExecutor.ComputeShapeHash(respaced));
        Assert.IsFalse(JsonSerializer.Serialize(plain, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })
            .Contains("\"carry\"", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Carry_IsParsedFromTheDefinitionJson()
    {
        var definition = SpawnWispsExecutor.ParseDefinition("""
            {"description":"d","steps":[
              {"id":"search","mode":"Direct","gateway":"Web","tool":"web_search","params":{"query":"q"}},
              {"id":"fetch","mode":"Direct","gateway":"Web","tool":"web_browse","for_each":"{{steps.search.result.messages}}",
               "params":{"url":"{{item.id}}"},"carry":["id"]}]}
            """, out var error);

        Assert.IsNull(error);
        Assert.AreEqual("""["id"]""", definition!.Steps[1].Carry!.Value.GetRawText());
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static ToolInvokeResponse Ok(string content) => new() { ToolCallId = "c", ToolName = "t", Content = content };

    private static string Arg(ToolInvokeRequest request, string name) =>
        JsonDocument.Parse(request.Arguments!).RootElement.GetProperty(name).GetString()!;

    private static (WispExecutor Executor, FakeToolRegistry Registry) Create()
    {
        var registry = new FakeToolRegistry();
        var executor = new WispExecutor(registry, new ConcurrentWorkingMemory(), agentLoopRunner: null!,
            new WispOptions(), NullLogger<WispExecutor>.Instance);
        return (executor, registry);
    }

    private static DelegateToolExecutor Register(FakeToolRegistry registry, string name, Func<ToolInvokeRequest, ToolInvokeResponse> respond)
    {
        var executor = new DelegateToolExecutor(r => Task.FromResult(respond(r)));
        registry.Register(new ToolRegistration { Name = name, Description = name, Source = "web" }, executor);
        return executor;
    }

    private static WispStep Search() => new()
    {
        Id = "search", Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_search", Params = Json("""{"query":"q"}""")
    };

    private static WispStep Fetch(string source = "{{steps.search.result.messages}}") => new()
    {
        Id = "fetch", Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_browse",
        ForEach = source, Params = Json("""{"url":"{{item.id}}"}""")
    };

    private static WispDefinition Wisp(params WispStep[] steps) => new() { Description = "chain test", Steps = steps };
}
