using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Tools;
using RockBot.Wisp;

namespace RockBot.Wisp.Tests;

/// <summary>
/// <c>Set</c> steps (#899): a value computed from earlier steps, with no tool call.
/// </summary>
[TestClass]
public class WispValueTests
{
    private const string Search = """{"status":"open","messages":[{"id":"m1","from":"bob"},{"id":"m2","from":"amy"}],"empty":[],"owner":null,"total":"2"}""";

    // ── Evaluation ───────────────────────────────────────────────────────────

    [TestMethod]
    [DataRow("42", "42")]
    [DataRow("\"plain\"", "\"plain\"")]
    [DataRow("null", "null")]
    [DataRow("\"{{steps.search.result.status}}\"", "\"open\"")]
    [DataRow("\"{{steps.search.result.messages}}\"", """[{"id":"m1","from":"bob"},{"id":"m2","from":"amy"}]""")]
    [DataRow("\"status: {{steps.search.result.status}}\"", "\"status: open\"")]
    [DataRow("""{"count":"{{steps.search.result.messages}}"}""", "2")]
    [DataRow("""{"count":["{{steps.search.result.empty}}"]}""", "0")]
    [DataRow("""{"count":["a","b","c"]}""", "3")]
    [DataRow("""{"count":[{"id":"only"}]}""", "1")]
    [DataRow("""{"first":[{"id":"only"}]}""", """{"id":"only"}""")]
    [DataRow("""{"first":[]}""", "null")]
    [DataRow("""{"count":"{{steps.search.result.owner}}"}""", "0")]
    [DataRow("""{"count":"{{steps.search.result.status}}"}""", "4")]
    [DataRow("""{"count":"{{steps.search.result}}"}""", "5")]
    [DataRow("""{"first":"{{steps.search.result.messages}}"}""", """{"id":"m1","from":"bob"}""")]
    [DataRow("""{"first":"{{steps.search.result.empty}}"}""", "null")]
    [DataRow("""{"coalesce":["{{steps.search.result.owner}}","{{steps.search.result.missing}}","nobody"]}""", "\"nobody\"")]
    [DataRow("""{"coalesce":["{{steps.skipped.result}}","{{steps.search.result.status}}"]}""", "\"open\"")]
    [DataRow("""{"coalesce":["{{steps.search.result.missing}}"]}""", "null")]
    [DataRow("""{"coalesce":[{"first":"{{steps.search.result.missing}}"},{"id":"{{steps.skipped.result}}"},"none"]}""", "\"none\"")]
    [DataRow("""{"eq":["{{steps.search.result.status}}","closed"]}""", "false")]
    [DataRow("""{"id":{"first":"{{steps.search.result.messages}}"},"n":{"count":"{{steps.search.result.messages}}"},"tags":["{{steps.search.result.status}}","x"],"count":3}""",
        """{"id":{"id":"m1","from":"bob"},"n":2,"tags":["open","x"],"count":3}""")]
    public void TryEvaluate_Computes(string value, string expected)
    {
        Assert.IsTrue(WispValue.TryEvaluate(Json(value), Prior(), out var result, out var error), error);
        Assert.IsTrue(JsonElement.DeepEquals(Json(expected), result), result.GetRawText());
    }

    [TestMethod]
    [DataRow("\"{{steps.search.result.missing}}\"", "was not found")]
    [DataRow("\"{{steps.skipped.result}}\"", "was skipped")]
    [DataRow("""{"id":"{{steps.search.result.missing}}"}""", "was not found")]
    [DataRow("""{"count":42}""", "'count' needs a list, an object or text")]
    [DataRow("""{"first":"{{steps.search.result.status}}"}""", "'first' needs a list")]
    [DataRow("""{"first":"{{steps.search.result.owner}}"}""", "got null")]
    [DataRow("""{"gt":["{{steps.search.result.status}}",1]}""", "can't order")]
    [DataRow("""{"coalesce":[{"first":"{{steps.search.result.status}}"},"none"]}""", "'first' needs a list")]
    [DataRow("""{"coalesce":[{"gt":["{{steps.search.result.status}}",1]},false]}""", "can't order")]
    public void TryEvaluate_ThatCannotBeComputed_IsAnError(string value, string expected)
    {
        Assert.IsFalse(WispValue.TryEvaluate(Json(value), Prior(), out _, out var error));
        StringAssert.Contains(error!, expected);
    }

    [TestMethod]
    public void ToContent_IsBareTextForAString_AndJsonOtherwise()
    {
        Assert.AreEqual("open", WispValue.ToContent(Json("\"open\"")));
        Assert.AreEqual("2", WispValue.ToContent(Json("2")));
        Assert.AreEqual("", WispValue.ToContent(Json("null")));
        Assert.AreEqual("""{"a":1}""", WispValue.ToContent(Json("""{"a":1}""")));
    }

    // ── Validation before any step runs ──────────────────────────────────────

    [TestMethod]
    public async Task MalformedSetStep_FailsTheWispBeforeAnyStepRuns()
    {
        var cases = new (WispStep Step, string Expected)[]
        {
            (new WispStep { Id = "v", Mode = StepMode.Set }, "is a Set step with no 'value'"),
            (Set("v", "1") with { Gateway = GatewayType.Web, Tool = "web_search" }, "remove 'gateway', 'tool'"),
            (Set("v", "1") with { Params = Json("""{"a":1}""") }, "remove 'params'"),
            (Set("v", "1") with { ForEach = "{{steps.search.result.messages}}" }, "remove 'for_each'"),
            (Set("v", "1") with { Skill = "s", TimeoutMinutes = 2 }, "remove 'skill', 'timeout_minutes'"),
            (Set("v", "\"{{steps.later.result}}\""), "reads step 'later'"),
            (Set("v", "\"{{steps.search.results.x}}\""), "is not a template"),
            (Set("v", """{"coalesce":[]}"""), "'coalesce' takes a list of one or more"),
            (Set("v", """{"{{steps.search.result.status}}":1,"b":2}"""), "holds a template"),
            (Set("v", """{"count":["{{steps.search.result.a}}","{{steps.search.result.b}}"]}"""), "'count' takes one operand"),
            (Set("v", """{"eq":["a"]}"""), "exactly two operands"),
            (Set("v", "\"{{item.id}}\""), "has no 'for_each'"),
            (Set("v", """{"gt":[{"count":"{{steps.search.result.messages}}"},1]}"""), "'count' can't be used inside an operand"),
            (Step("search2") with { Value = Json("1") }, "which only a Set step takes"),
        };

        foreach (var (step, expected) in cases)
        {
            var (executor, registry) = Create();
            var search = Register(registry, "web_search", Search);

            var result = await executor.ExecuteAsync(Wisp(Step("search"), step, Step("later")), "wisp-v", CancellationToken.None);

            Assert.IsFalse(result.IsSuccess, expected);
            Assert.AreEqual(0, search.Calls.Count, expected);
            Assert.AreEqual(FailureCategory.Structural, result.StepResults.Single().Error!.Category, expected);
            StringAssert.Contains(result.StepResults.Single().Error!.Message, expected);
        }
    }

    [TestMethod]
    public async Task InputShapedLikeAnOperator_IsUsedAsData_NotRun()
    {
        var (executor, registry) = Create();
        Register(registry, "web_search", Search);

        var result = await executor.ExecuteAsync(Wisp(
            Set("whole", "\"{{inputs.stats}}\""),
            Set("inside", """{"s":"{{inputs.deep}}","n":{"count":"{{inputs.stats}}"}}"""),
            Set("text", "\"{{inputs.braces}}\""),
            Step("search") with { When = Json("""{"and":[{"eq":["{{inputs.stats}}",{"$literal":{"count":[1,2,3]}}]},{"contains":["{{inputs.braces}}",{"$literal":"{{name}}"}]}]}""") })
            with { Inputs = Json("""{"stats":{"count":[1,2,3]},"deep":{"list":[{"first":[1]},{"not":true}]},"braces":"Hi {{name}}"}""") },
            "wisp-v", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        Assert.AreEqual("""{"count":[1,2,3]}""", result.StepResults[0].Content);
        Assert.AreEqual("""{"s":{"list":[{"first":[1]},{"not":true}]},"n":1}""", result.StepResults[1].Content);
        Assert.AreEqual("Hi {{name}}", result.StepResults[2].Content);
        Assert.IsNull(result.StepResults[3].SkipReason);
    }

    [TestMethod]
    public async Task WholeConditionFromAnInput_IsRefused()
    {
        var (executor, registry) = Create();
        var search = Register(registry, "web_search", Search);

        var result = await executor.ExecuteAsync(
            Wisp(Step("search") with { When = Json("\"{{inputs.cond}}\"") }) with { Inputs = Json("""{"cond":{"eq":[1,1]}}""") },
            "wisp-v", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(0, search.Calls.Count);
        StringAssert.Contains(result.StepResults.Single().Error!.Message, "a condition can't be taken from an input");
    }

    [TestMethod]
    public async Task SetStep_WritesItsValueToOutputTo()
    {
        var volume = Path.Combine(Path.GetTempPath(), $"rockbot-set-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(volume, "taken"));
        try
        {
            var registry = new FakeToolRegistry();
            var executor = new WispExecutor(registry, new ConcurrentWorkingMemory(), agentLoopRunner: null!,
                new WispOptions { SharedVolumePath = volume }, NullLogger<WispExecutor>.Instance);
            Register(registry, "web_search", Search);

            var written = await executor.ExecuteAsync(Wisp(
                Step("search"),
                Set("pick", """{"first":"{{steps.search.result.messages}}"}""") with { OutputTo = "out/pick.json" }), "wisp-v", CancellationToken.None);
            var blocked = await executor.ExecuteAsync(Wisp(
                Step("search"),
                Set("pick", "1") with { OutputTo = "taken" }), "wisp-v2", CancellationToken.None);

            Assert.IsTrue(written.IsSuccess, written.FailedStep?.Error?.Message);
            Assert.AreEqual("""{"id":"m1","from":"bob"}""", File.ReadAllText(Path.Combine(volume, "out", "pick.json")));
            Assert.IsFalse(blocked.IsSuccess);
            Assert.AreEqual("pick", blocked.FailedStep!.StepId);
        }
        finally
        {
            try { Directory.Delete(volume, recursive: true); } catch { /* best-effort */ }
        }
    }

    // ── In the executor ──────────────────────────────────────────────────────

    [TestMethod]
    public async Task SetStep_MakesNoCall_AndItsResultIsReadLikeAnyOther()
    {
        var (executor, registry, memory) = CreateWithMemory();
        var search = Register(registry, "web_search", Search);
        var browse = Register(registry, "web_browse", "page");

        var result = await executor.ExecuteAsync(Wisp(
            Step("search"),
            Set("n", """{"count":"{{steps.search.result.messages}}"}"""),
            Set("pick", """{"first":"{{steps.search.result.messages}}"}"""),
            Browse("notify", "https://post?n={{steps.n.result}}&from={{steps.pick.result.from}}")
                with { When = Json("""{"gt":["{{steps.n.result}}",0]}""") }), "wisp-v", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        Assert.AreEqual(1, search.Calls.Count);
        Assert.AreEqual("https://post?n=2&from=bob", Arg(browse.Calls.Single(), "url"));
        Assert.AreEqual("2", result.StepResults[1].Content);
        Assert.IsNull(result.StepResults[1].ToolCalls);
        Assert.AreEqual("2", memory.Store["wisp/wisp-v/n/output"]);
    }

    [TestMethod]
    public async Task Switch_ComputesTheValueOnce_ThenGuardsEachCase()
    {
        foreach (var (status, expected) in new[] { ("open", "https://nudge"), ("resolved", "https://close"), ("other", "https://default") })
        {
            var (executor, registry) = Create();
            Register(registry, "web_search", $$"""{"status":"{{status}}"}""");
            var browse = Register(registry, "web_browse", "page");

            var result = await executor.ExecuteAsync(Wisp(
                Step("check"),
                Set("kind", "\"{{steps.check.result.status}}\""),
                Browse("nudge", "https://nudge") with { When = Json("""{"eq":["{{steps.kind.result}}","open"]}""") },
                Browse("close", "https://close") with { When = Json("""{"eq":["{{steps.kind.result}}","resolved"]}""") },
                Browse("default", "https://default") with { When = Json("""{"not":{"in":["{{steps.kind.result}}",["open","resolved"]]}}""") }),
                "wisp-v", CancellationToken.None);

            Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
            Assert.AreEqual(expected, Arg(browse.Calls.Single(), "url"), status);
        }
    }

    [TestMethod]
    public async Task Coalesce_RejoinsTheBranchesOfAnIfElse()
    {
        foreach (var (status, expected) in new[] { ("resolved", "then-page"), ("open", "else-page") })
        {
            var (executor, registry) = Create();
            Register(registry, "web_search", $$"""{"status":"{{status}}"}""");
            var browse = new DelegateToolExecutor(r => Task.FromResult(new ToolInvokeResponse
            {
                ToolCallId = "c", ToolName = "web_browse",
                Content = Arg(r, "url").Contains("then", StringComparison.Ordinal) ? "then-page" : Arg(r, "url").Contains("else", StringComparison.Ordinal) ? "else-page" : "used"
            }));
            registry.Register(new ToolRegistration { Name = "web_browse", Description = "Browse", Source = "web" }, browse);

            var result = await executor.ExecuteAsync(Wisp(
                Step("check"),
                Browse("then", "https://then") with { When = Json("""{"eq":["{{steps.check.result.status}}","resolved"]}""") },
                Browse("else", "https://else") with { When = Json("""{"ne":["{{steps.check.result.status}}","resolved"]}""") },
                Set("page", """{"coalesce":["{{steps.then.result}}","{{steps.else.result}}"]}"""),
                Browse("use", "https://use?p={{steps.page.result}}")), "wisp-v", CancellationToken.None);

            Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
            Assert.AreEqual($"https://use?p={expected}", Arg(browse.Calls.Last(), "url"));
        }
    }

    [TestMethod]
    public async Task SetStep_ThatCannotBeComputed_FailsAsData_AndStopsTheWisp()
    {
        var (executor, registry) = Create();
        Register(registry, "web_search", Search);
        var browse = Register(registry, "web_browse", "page");

        var result = await executor.ExecuteAsync(Wisp(
            Step("search"),
            Set("n", """{"count":"{{steps.search.result.mesages}}"}"""),
            Browse("notify", "https://post")), "wisp-v", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(0, browse.Calls.Count);
        Assert.AreEqual(FailureCategory.Data, result.FailedStep!.Error!.Category);
        StringAssert.Contains(result.FailedStep.Error.Message, "could not compute its 'value'");
        StringAssert.Contains(result.FailedStep.Error.Message, "messages");
    }

    [TestMethod]
    public async Task SetStep_HonoursWhen_AndFillsInputs()
    {
        var (executor, registry) = Create();
        Register(registry, "web_search", Search);

        var definition = Wisp(
            Step("search"),
            Set("label", """{"account":"{{inputs.account}}","n":{"count":"{{steps.search.result.messages}}"}}""")
                with { When = Json("""{"eq":["{{inputs.enabled}}",true]}""") })
            with { Inputs = Json("""{"account":"work","enabled":true}""") };

        var ran = await executor.ExecuteAsync(definition, "wisp-v", CancellationToken.None);
        var skipped = await executor.ExecuteAsync(definition with { Inputs = Json("""{"account":"work","enabled":false}""") }, "wisp-v2", CancellationToken.None);

        Assert.IsTrue(ran.IsSuccess, ran.FailedStep?.Error?.Message);
        Assert.AreEqual("""{"account":"work","n":2}""", ran.StepResults[1].Content);
        Assert.AreEqual("when", skipped.StepResults[1].SkipReason);
    }

    [TestMethod]
    public async Task SetValue_KeepsItsType_ForLaterSetStepsAndConditions()
    {
        var (executor, registry) = Create();
        Register(registry, "web_search", """{"accountId":"12345","flag":"true","none":"null","empty":[]}""");
        var browse = Register(registry, "web_browse", "page");

        var result = await executor.ExecuteAsync(Wisp(
            Step("lookup"),
            Set("acct", "\"{{steps.lookup.result.accountId}}\""),
            Set("wrapped", """{"id":"{{steps.acct.result}}","len":{"count":"{{steps.acct.result}}"}}"""),
            Set("word", "\"{{steps.lookup.result.none}}\""),
            Set("nothing", """{"first":"{{steps.lookup.result.empty}}"}"""),
            Browse("use", "https://use?id={{steps.acct.result}}&n=[{{steps.nothing.result}}]")
                with { When = Json("""{"and":[{"exists":"{{steps.word.result}}"},{"not":{"exists":"{{steps.nothing.result}}"}},{"eq":["{{steps.wrapped.result.id}}","12345"]}]}""") }),
            "wisp-v", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        Assert.AreEqual("""{"id":"12345","len":5}""", result.StepResults[2].Content);
        Assert.AreEqual(JsonValueKind.String, result.StepResults[3].ComputedValue!.Value.ValueKind);
        Assert.AreEqual("", result.StepResults[4].Content);
        Assert.AreEqual("https://use?id=12345&n=[]", Arg(browse.Calls.Single(), "url"));
    }

    [TestMethod]
    public async Task ListValuedInput_IsCountedAndRead_WhateverItsLength()
    {
        foreach (var (accounts, count, first) in new[] { ("""["work","home"]""", "2", "work"), ("""["solo"]""", "1", "solo"), ("[]", "0", "") })
        {
            var (executor, registry) = Create();
            Register(registry, "web_search", Search);

            var result = await executor.ExecuteAsync(Wisp(
                Set("n", """{"count":"{{inputs.accounts}}"}"""),
                Set("lead", """{"first":"{{inputs.accounts}}"}"""),
                Step("search") with { When = Json("""{"not":{"empty":"{{inputs.accounts}}"}}""") })
                with { Inputs = Json($$"""{"accounts":{{accounts}}}""") }, "wisp-v", CancellationToken.None);

            Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
            Assert.AreEqual(count, result.StepResults[0].Content, accounts);
            Assert.AreEqual(first, result.StepResults[1].Content, accounts);
            Assert.AreEqual(count == "0" ? "when" : null, result.StepResults[2].SkipReason, accounts);
        }
    }

    // ── Hashes, parsing, gates ───────────────────────────────────────────────

    [TestMethod]
    public void Value_IsParsed_AndPartOfBothHashes()
    {
        var definition = SpawnWispsExecutor.ParseDefinition("""
            {"description":"d","steps":[
              {"id":"search","mode":"Direct","gateway":"Web","tool":"web_search","params":{"query":"q"}},
              {"id":"n","mode":"Set","value":{"count":"{{steps.search.result.messages}}"}}]}
            """, out var error);

        Assert.IsNull(error);
        Assert.AreEqual(StepMode.Set, definition!.Steps[1].Mode);
        var other = definition with { Steps = [definition.Steps[0], definition.Steps[1] with { Value = Json("""{"first":"{{steps.search.result.messages}}"}""") }] };
        var respaced = definition with { Steps = [definition.Steps[0], definition.Steps[1] with { Value = Json("""{ "count" : "{{steps.search.result.messages}}" }""") }] };

        Assert.AreNotEqual(SpawnWispsExecutor.ComputeShapeHash(definition), SpawnWispsExecutor.ComputeShapeHash(other));
        Assert.AreEqual(SpawnWispsExecutor.ComputeShapeHash(definition), SpawnWispsExecutor.ComputeShapeHash(respaced));
        Assert.IsFalse(JsonSerializer.Serialize(Wisp(Step("search")), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })
            .Contains("\"value\"", StringComparison.Ordinal));
    }

    [TestMethod]
    public void SpawnWispsSchema_IsValidJson_AndDeclaresTheStepFields()
    {
        // The schema is hand-written text with escaped quotes in its descriptions: a wrong
        // escape would break the tool for every caller, and nothing else parses it.
        using var schema = JsonDocument.Parse(WispToolRegistrar.SpawnWispsSchema);

        var definition = schema.RootElement.GetProperty("properties").GetProperty("definitions").GetProperty("items").GetProperty("properties");
        var step = definition.GetProperty("steps").GetProperty("items").GetProperty("properties");
        foreach (var name in new[] { "wisp", "inputs", "description", "steps", "retry_of" })
            Assert.IsTrue(definition.TryGetProperty(name, out _), name);
        foreach (var name in new[] { "id", "mode", "when", "value", "for_each", "params" })
            Assert.IsTrue(step.TryGetProperty(name, out _), name);
        CollectionAssert.AreEqual(new[] { "Direct", "Llm", "Set" },
            step.GetProperty("mode").GetProperty("enum").EnumerateArray().Select(e => e.GetString()).ToArray());
    }

    [TestMethod]
    public void SetStep_IsReadOnly_ForAGateWisp()
    {
        var check = SavedWispRunner.InspectDefinition(Wisp(
            new WispStep { Id = "search", Mode = StepMode.Direct, Gateway = GatewayType.Mcp, Server = "mail", Tool = "search_messages" },
            Set("n", """{"count":"{{steps.search.result.messages}}"}""")));

        Assert.IsTrue(check.ReadOnly, check.Reason);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static Dictionary<string, WispStepResult> Prior() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["search"] = new WispStepResult { StepId = "search", StepIndex = 0, IsSuccess = true, Content = Search, Duration = TimeSpan.Zero },
        ["skipped"] = new WispStepResult { StepId = "skipped", StepIndex = 1, IsSuccess = true, WasSkipped = true, SkipReason = "when", Duration = TimeSpan.Zero }
    };

    private static (WispExecutor Executor, FakeToolRegistry Registry) Create()
    {
        var (executor, registry, _) = CreateWithMemory();
        return (executor, registry);
    }

    private static (WispExecutor Executor, FakeToolRegistry Registry, ConcurrentWorkingMemory Memory) CreateWithMemory()
    {
        var registry = new FakeToolRegistry();
        var memory = new ConcurrentWorkingMemory();
        var executor = new WispExecutor(registry, memory, agentLoopRunner: null!, new WispOptions(), NullLogger<WispExecutor>.Instance);
        return (executor, registry, memory);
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

    private static WispStep Set(string id, string valueJson) => new() { Id = id, Mode = StepMode.Set, Value = Json(valueJson) };

    private static WispStep Browse(string id, string url) => new()
    {
        Id = id, Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_browse",
        Params = Json(JsonSerializer.Serialize(new { url }))
    };

    private static WispDefinition Wisp(params WispStep[] steps) => new() { Description = "set test", Steps = steps };
}
