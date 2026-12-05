using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Host;
using RockBot.Tools;
using RockBot.Wisp;

namespace RockBot.Wisp.Tests;

/// <summary>
/// A wisp's <c>inputs</c> (#899): named values filled into its steps before the first one runs.
/// </summary>
[TestClass]
public class WispInputsTests
{
    private static readonly JsonSerializerOptions CamelCase = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    // ── Substitution ─────────────────────────────────────────────────────────

    [TestMethod]
    public async Task WholeValueReference_KeepsTheInputsJsonType_EmbeddedReferenceIsText()
    {
        var (executor, registry) = Create();
        var search = Register(registry, "web_search");

        var result = await executor.ExecuteAsync(Wisp(
            """{"account":"work","max":10,"unread":true,"labels":["INBOX","UNREAD"],"filter":{"from":"bob"}}""",
            SearchStep("""
                {"query":"to:{{inputs.account}}@example.com max {{inputs.max}}","limit":"{{inputs.max}}",
                 "unread":"{{inputs.unread}}","labels":"{{inputs.labels}}","from":"{{inputs.filter.from}}",
                 "filter":"{{inputs.filter}}","nested":{"list":["{{inputs.account}}",1]}}
                """)), "wisp-in", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        var args = JsonDocument.Parse(search.Calls.Single().Arguments!).RootElement;
        Assert.AreEqual("to:work@example.com max 10", args.GetProperty("query").GetString());
        Assert.AreEqual(JsonValueKind.Number, args.GetProperty("limit").ValueKind);
        Assert.AreEqual(10, args.GetProperty("limit").GetInt32());
        Assert.AreEqual(JsonValueKind.True, args.GetProperty("unread").ValueKind);
        Assert.AreEqual("""["INBOX","UNREAD"]""", args.GetProperty("labels").GetRawText());
        Assert.AreEqual("bob", args.GetProperty("from").GetString());
        Assert.AreEqual("bob", args.GetProperty("filter").GetProperty("from").GetString());
        Assert.AreEqual("work", args.GetProperty("nested").GetProperty("list")[0].GetString());
    }

    [TestMethod]
    public void EmbeddedObjectAndNull_AreInsertedAsJsonTextAndNothing()
    {
        var definition = Wisp("""{"filter":{"from":"bob"},"none":null}""",
            SearchStep("""{"query":"f={{inputs.filter}} n=[{{inputs.none}}]","whole":"{{inputs.none}}","all":"{{inputs}}"}"""));

        Assert.IsNull(WispInputs.TryExpand(definition, out var expanded, out _));

        var args = expanded.Steps[0].Params!.Value;
        Assert.AreEqual("""f={"from":"bob"} n=[]""", args.GetProperty("query").GetString());
        Assert.AreEqual(JsonValueKind.Null, args.GetProperty("whole").ValueKind);
        Assert.AreEqual("bob", args.GetProperty("all").GetProperty("filter").GetProperty("from").GetString());
    }

    [TestMethod]
    public void TextFields_AndMetadata_AreFilled()
    {
        var definition = Wisp("""{"who":"Bob \"B\" Smith","dir":"out","count":3}""",
            new WispStep
            {
                Id = "ask", Mode = StepMode.Direct, Gateway = GatewayType.A2A, Agent = "helper", Skill = "s",
                Message = "Write to {{inputs.who}}",
                Metadata = Json("""{"count":"{{inputs.count}}"}""")
            },
            new WispStep
            {
                Id = "sum", Mode = StepMode.Llm, Prompt = "Summarize for {{inputs.who}}",
                InputFrom = "{{inputs.dir}}/in.json", OutputTo = "{{inputs.dir}}/summary.md"
            });

        Assert.IsNull(WispInputs.TryExpand(definition, out var expanded, out _));

        Assert.AreEqual("Write to Bob \"B\" Smith", expanded.Steps[0].Message);
        Assert.AreEqual(3, expanded.Steps[0].Metadata!.Value.GetProperty("count").GetInt32());
        Assert.AreEqual("Summarize for Bob \"B\" Smith", expanded.Steps[1].Prompt);
        Assert.AreEqual("out/in.json", expanded.Steps[1].InputFrom);
        Assert.AreEqual("out/summary.md", expanded.Steps[1].OutputTo);
    }

    [TestMethod]
    public void ParamsAliases_AreFilled()
    {
        var definition = Wisp("""{"q":"x"}""",
            new WispStep { Id = "a", Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_search", Input = Json("""{"query":"{{inputs.q}}"}""") },
            new WispStep { Id = "b", Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_search", Arguments = Json("""{"query":"{{inputs.q}}"}""") });

        Assert.IsNull(WispInputs.TryExpand(definition, out var expanded, out _));

        Assert.AreEqual("x", expanded.Steps[0].ResolvedParams!.Value.GetProperty("query").GetString());
        Assert.AreEqual("x", expanded.Steps[1].ResolvedParams!.Value.GetProperty("query").GetString());
    }

    [TestMethod]
    public void StepsWithoutReferences_AreLeftAsTheyAre()
    {
        var untouched = SearchStep("""{"query":"{{steps.other.result}}"}""");
        var definition = Wisp("""{"q":"x"}""", untouched, SearchStep("""{"query":"{{inputs.q}}"}""") with { Id = "second" });

        Assert.IsNull(WispInputs.TryExpand(definition, out var expanded, out _));

        Assert.AreSame(untouched, expanded.Steps[0]);
        Assert.AreNotSame(definition, expanded);

        var noReferences = Wisp("""{"q":"x"}""", untouched);
        Assert.IsNull(WispInputs.TryExpand(noReferences, out var same, out _));
        Assert.AreSame(noReferences, same);
    }

    [TestMethod]
    public async Task ForEachStep_UsesItemAndInputsTogether()
    {
        var (executor, registry) = Create();
        registry.Register(new ToolRegistration { Name = "web_search", Description = "Search", Source = "web" },
            new FakeToolExecutor("""{"items":[{"id":"a"},{"id":"b"}]}"""));
        var browse = Register(registry, "web_browse");

        var result = await executor.ExecuteAsync(Wisp("""{"base":"https://example.com"}""",
            SearchStep("""{"query":"q"}"""),
            new WispStep
            {
                Id = "fetch", Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_browse",
                ForEach = "{{steps.search.result.items}}",
                Params = Json("""{"url":"{{inputs.base}}/{{item.id}}"}""")
            }), "wisp-in", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        CollectionAssert.AreEqual(
            new[] { "https://example.com/a", "https://example.com/b" },
            browse.Calls.Select(c => JsonDocument.Parse(c.Arguments!).RootElement.GetProperty("url").GetString()).ToArray());
    }

    [TestMethod]
    public async Task Result_KeepsTheDefinitionAsAuthored()
    {
        var (executor, registry) = Create();
        Register(registry, "web_search");
        var definition = Wisp("""{"q":"x"}""", SearchStep("""{"query":"{{inputs.q}}"}"""));

        var result = await executor.ExecuteAsync(definition, "wisp-in", CancellationToken.None);

        Assert.AreSame(definition, result.Definition);
    }

    // ── Failures: nothing runs ───────────────────────────────────────────────

    [TestMethod]
    public async Task UnknownInput_FailsTheWispBeforeAnyStepRuns_NamingTheInputs()
    {
        var (executor, registry) = Create();
        var search = Register(registry, "web_search");

        var result = await executor.ExecuteAsync(Wisp("""{"account":"work","max":10}""",
            SearchStep("""{"query":"{{inputs.account}}"}"""),
            SearchStep("""{"query":"{{inputs.acount}}"}""") with { Id = "second" }), "wisp-in", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(0, search.Calls.Count);
        var failed = result.StepResults.Single();
        Assert.AreEqual("second", failed.StepId);
        Assert.AreEqual(1, failed.StepIndex);
        Assert.AreEqual(FailureCategory.Structural, failed.Error!.Category);
        StringAssert.Contains(failed.Error.Message, "{{inputs.acount}}");
        StringAssert.Contains(failed.Error.Message, "account (string), max (number)");
    }

    [TestMethod]
    public void UnknownPath_Fails_NamingTheMissingFieldAndWhatIsThere()
    {
        var definition = Wisp("""{"filter":{"from":"bob"},"max":10}""", SearchStep("""{"query":"{{inputs.filter.to}}"}"""));

        var error = WispInputs.TryExpand(definition, out _, out _);

        Assert.AreEqual(FailureCategory.Structural, error!.Category);
        StringAssert.Contains(error.Message, "{{inputs.filter.to}}");
        StringAssert.Contains(error.Message, "'to' was not found in inputs.filter");
        StringAssert.Contains(error.Message, "from (string)");

        var intoScalar = WispInputs.TryExpand(
            Wisp("""{"max":10}""", SearchStep("""{"query":"{{inputs.max.value}}"}""")), out _, out _);
        StringAssert.Contains(intoScalar!.Message, "inputs.max is a JSON number");
    }

    [TestMethod]
    public void ReferenceInAPropertyName_IsRefused()
    {
        var definition = Wisp("""{"field":"subject"}""", SearchStep("""{"{{inputs.field}}":"hello"}"""));

        var error = WispInputs.TryExpand(definition, out _, out _);

        Assert.AreEqual(FailureCategory.Structural, error!.Category);
        StringAssert.Contains(error.Message, "property name");
    }

    [TestMethod]
    public void ParamsInInputFrom_AreFilledAsJson()
    {
        var step = new WispStep
        {
            Id = "search", Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_search",
            InputFrom = """{"query":"{{inputs.q}}","limit":"{{inputs.max}}"}"""
        };

        Assert.IsNull(WispInputs.TryExpand(Wisp("""{"q":"say \"hi\"\nnow","max":10}""", step), out var expanded, out _));

        var args = expanded.Steps[0].ResolvedParams!.Value;
        Assert.AreEqual("say \"hi\"\nnow", args.GetProperty("query").GetString());
        Assert.AreEqual(10, args.GetProperty("limit").GetInt32());
    }

    [TestMethod]
    public void ScriptSource_IsNeverFilled_OtherScriptParamsAre()
    {
        var script = new WispStep
        {
            Id = "render", Mode = StepMode.Direct, Gateway = GatewayType.Script,
            Params = Json("""{"script":"print('{{inputs.user}} {{inputs.name}}')","timeout":"{{inputs.timeout}}"}""")
        };

        Assert.IsNull(WispInputs.TryExpand(Wisp("""{"name":"O'Brien","timeout":30}""", script), out var expanded, out _));

        var args = expanded.Steps[0].Params!.Value;
        Assert.AreEqual("print('{{inputs.user}} {{inputs.name}}')", args.GetProperty("script").GetString());
        Assert.AreEqual(30, args.GetProperty("timeout").GetInt32());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ReferenceInAShapeField_FailsBeforeAnyStepRuns(bool withInputs)
    {
        var (executor, registry) = Create();
        var search = Register(registry, "web_search");
        Register(registry, "web_browse");

        var result = await executor.ExecuteAsync(Wisp(withInputs ? """{"urls":["a","b"]}""" : null,
            SearchStep("""{"query":"q"}"""),
            new WispStep
            {
                Id = "fetch", Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_browse",
                ForEach = "{{inputs.urls}}", Params = Json("""{"url":"{{item}}"}""")
            }), "wisp-in", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(0, search.Calls.Count);
        var failed = result.StepResults.Single();
        Assert.AreEqual("fetch", failed.StepId);
        Assert.AreEqual(FailureCategory.Structural, failed.Error!.Category);
        StringAssert.Contains(failed.Error.Message, "'for_each'");

        var inTool = WispInputs.TryExpand(Wisp("""{"t":"web_search"}""",
            SearchStep("""{"query":"q"}""") with { Tool = "{{inputs.t}}" }), out _, out _);
        StringAssert.Contains(inTool!.Message, "'tool'");
    }

    [TestMethod]
    public void WholeParamsReference_TakesAnObject_AndRefusesAnythingElse()
    {
        var step = SearchStep("{}") with { Params = Json("\"{{inputs.args}}\"") };

        Assert.IsNull(WispInputs.TryExpand(Wisp("""{"args":{"query":"cats"}}""", step), out var expanded, out _));
        Assert.AreEqual("cats", expanded.Steps[0].Params!.Value.GetProperty("query").GetString());

        foreach (var args in new[] { "null", "[1,2]", "\"text\"", "5" })
        {
            var error = WispInputs.TryExpand(Wisp($$"""{"args":{{args}}}""", step), out _, out _);
            Assert.AreEqual(FailureCategory.Structural, error!.Category, args);
            StringAssert.Contains(error.Message, "must be an object");
        }
    }

    [TestMethod]
    [DataRow("""{"data":"{{steps.{{inputs.id}}.result}}"}""", "{{steps.fetch.result}}")]
    [DataRow("""{"data":"{{inputs.open}}.id}}"}""", "{{item.id}}")]
    public void TemplateBuiltFromAnInput_IsRefused(string paramsJson, string built)
    {
        var definition = Wisp("""{"id":"fetch","open":"{{item"}""", SearchStep(paramsJson));

        var error = WispInputs.TryExpand(definition, out _, out _);

        Assert.AreEqual(FailureCategory.Structural, error!.Category);
        StringAssert.Contains(error.Message, built);
    }

    [TestMethod]
    public void TemplatesAlreadyInTheStep_AreKeptBesideAnInput()
    {
        var definition = Wisp("""{"who":"Bob"}""",
            SearchStep("""{"query":"{{steps.a.result}} and {{steps.a.result}} for {{inputs.who}}"}"""));

        Assert.IsNull(WispInputs.TryExpand(definition, out var expanded, out _));
        Assert.AreEqual("{{steps.a.result}} and {{steps.a.result}} for Bob",
            expanded.Steps[0].Params!.Value.GetProperty("query").GetString());
    }

    [TestMethod]
    public void ScriptParamsOtherThanSource_AreChecked_WithoutAnInputsBlock()
    {
        var script = new WispStep
        {
            Id = "render", Mode = StepMode.Direct, Gateway = GatewayType.Script,
            Params = Json("""{"script":"print('{{inputs.name}}')","input_data":"{{inputs.payload}}"}""")
        };

        var error = WispInputs.TryExpand(Wisp(null, script), out _, out _);

        StringAssert.Contains(error!.Message, "{{inputs.payload}}");
        StringAssert.Contains(error.Message, "has no 'inputs'");
    }

    [TestMethod]
    public void UnreadableParams_AreReportedOnTheirOwnStep()
    {
        var definition = SpawnWispsExecutor.ParseDefinition("""
            {"description":"d","inputs":{"q":"x"},
             "steps":[{"id":"first","mode":"Direct","gateway":"Web","tool":"web_search","params":{"query":"{{inputs.q}}"}},
                      {"id":"second","mode":"Direct","gateway":"Web","tool":"web_search","params":{"query":"{{inputs.q}}","query":"y"}}]}
            """, out _);

        var error = WispInputs.TryExpand(definition!, out _, out var failedStepIndex);

        Assert.AreEqual(1, failedStepIndex);
        StringAssert.Contains(error!.Message, "Step 'second'");
    }

    [TestMethod]
    public void ForEachAliasTemplate_InsideAnInputValue_IsRefused()
    {
        var definition = Wisp("""{"subject":"Re: {{msg.id}}"}""",
            SearchStep("""{"query":"q"}"""),
            new WispStep
            {
                Id = "fetch", Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_browse",
                ForEach = "{{steps.search.result.items}}", As = "msg",
                Params = Json("""{"url":"{{msg.id}}","title":"{{inputs.subject}}"}""")
            });

        var error = WispInputs.TryExpand(definition, out _, out _);

        StringAssert.Contains(error!.Message, "{{msg.id}}");
        StringAssert.Contains(error.Message, "literal");
    }

    [TestMethod]
    public async Task ParamsTheNodeModelRefuses_FailThatWispOnly()
    {
        var log = new FakeWispExecutionLog();
        var registry = new FakeToolRegistry();
        var memory = new ConcurrentWorkingMemory();
        var options = new WispOptions();
        var spawn = new SpawnWispsExecutor(
            new WispExecutor(registry, memory, agentLoopRunner: null!, options, NullLogger<WispExecutor>.Instance),
            log, feedbackStore: null, memory, options, NullLogger<SpawnWispsExecutor>.Instance);
        var search = Register(registry, "web_search");

        var response = await spawn.ExecuteAsync(new ToolInvokeRequest
        {
            ToolCallId = "tc", ToolName = "spawn_wisps", SessionId = "s1",
            Arguments = """
                {"definitions":[
                  {"description":"good","inputs":{"q":"cats"},
                   "steps":[{"id":"a","mode":"Direct","gateway":"Web","tool":"web_search","params":{"query":"{{inputs.q}}"}}]},
                  {"description":"duplicate key","inputs":{"q":"dogs"},
                   "steps":[{"id":"a","mode":"Direct","gateway":"Web","tool":"web_search","params":{"query":"{{inputs.q}}","query":"x"}}]},
                  {"description":"missing input","inputs":{"q":"birds"},
                   "steps":[{"id":"a","mode":"Direct","gateway":"Web","tool":"web_search","params":{"query":"{{inputs.q}}"}},
                            {"id":"b","mode":"Direct","gateway":"Web","tool":"web_search","params":{"query":"{{inputs.missing}}"}}]}
                ]}
                """
        }, CancellationToken.None);

        // The good wisp ran and is reported; the other two failed before any step, on their own.
        Assert.AreEqual("cats", JsonDocument.Parse(search.Calls.Single().Arguments!).RootElement.GetProperty("query").GetString());
        StringAssert.Contains(response.Content!, "PARTIAL FAILURE: 2 of 3 wisps failed");
        StringAssert.Contains(response.Content!, "\"good\" [ok]");
        StringAssert.Contains(response.Content!, "{{inputs.missing}}");
        StringAssert.Contains(response.Content!, "could not be filled");

        // The execution log is written in the background: wait for it rather than for a fixed time.
        List<WispExecutionRecord> records = [];
        for (var waited = 0; waited < 10_000 && records.Count < 3; waited += 20)
        {
            await Task.Delay(20);
            lock (log.Records) { records = [.. log.Records]; }
        }
        Assert.AreEqual(3, records.Count);
        StringAssert.Contains(response.Content!, "Step 'a' has JSON that could not be filled");
        var missing = records.Single(r => r.Description == "missing input");
        Assert.IsFalse(missing.Succeeded);
        Assert.AreEqual(2, missing.StepCount);
    }

    [TestMethod]
    public void UnknownInput_InAWholeValueReference_Fails()
    {
        var definition = Wisp("""{"max":10}""", SearchStep("""{"limit":"{{inputs.limit}}"}"""));

        var error = WispInputs.TryExpand(definition, out _, out _);

        StringAssert.Contains(error!.Message, "{{inputs.limit}}");
    }

    [TestMethod]
    public async Task ReferenceWithoutAnInputsBlock_Fails()
    {
        var (executor, registry) = Create();
        var search = Register(registry, "web_search");

        var result = await executor.ExecuteAsync(
            Wisp(null, SearchStep("""{"query":"{{inputs.account}}"}""")), "wisp-in", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(0, search.Calls.Count);
        Assert.AreEqual(FailureCategory.Structural, result.FailedStep!.Error!.Category);
        StringAssert.Contains(result.FailedStep.Error.Message, "has no 'inputs'");
    }

    [TestMethod]
    public void ScriptSource_WithoutAnInputsBlock_IsLeftAlone()
    {
        var script = new WispStep
        {
            Id = "render", Mode = StepMode.Direct, Gateway = GatewayType.Script,
            Params = Json("""{"script":"print('{{inputs.name}}')"}""")
        };
        var definition = Wisp(null, script);

        Assert.IsNull(WispInputs.TryExpand(definition, out var expanded, out _));
        Assert.AreSame(definition, expanded);
    }

    [TestMethod]
    public void InputsThatAreNotAnObject_Fail()
    {
        var error = WispInputs.TryExpand(Wisp("""["a","b"]""", SearchStep("""{"query":"q"}""")), out _, out _);

        Assert.AreEqual(FailureCategory.Structural, error!.Category);
        StringAssert.Contains(error.Message, "JSON array");
    }

    [TestMethod]
    public void InputsNoStepReferences_AreNotChecked()
    {
        var definition = Wisp("""{"account":"work","user.email":"a@b.c","note":"see {{steps.x.result}}"}""",
            SearchStep("""{"query":"{{inputs.account}}"}"""));

        Assert.IsNull(WispInputs.TryExpand(definition, out var expanded, out _));
        Assert.AreEqual("work", expanded.Steps[0].Params!.Value.GetProperty("query").GetString());
    }

    [TestMethod]
    [DataRow("""{"query":"{{ inputs.account }}"}""", "{{ inputs.account }}")]
    [DataRow("""{"query":"x {{inputs.list[0]}}"}""", "{{inputs.list[0]}}")]
    [DataRow("""{"query":"{{inputs.}}"}""", "{{inputs.}}")]
    public async Task NearMissReference_FailsBeforeAnyStepRuns(string paramsJson, string written)
    {
        var (executor, registry) = Create();
        var search = Register(registry, "web_search");

        foreach (var inputs in new[] { """{"account":"work","list":["a"]}""", null })
        {
            var result = await executor.ExecuteAsync(Wisp(inputs,
                SearchStep("""{"query":"q"}"""),
                SearchStep(paramsJson) with { Id = "second" }), "wisp-in", CancellationToken.None);

            Assert.IsFalse(result.IsSuccess);
            var failed = result.StepResults.Single();
            Assert.AreEqual("second", failed.StepId);
            Assert.AreEqual(FailureCategory.Structural, failed.Error!.Category);
            StringAssert.Contains(failed.Error.Message, written);
            StringAssert.Contains(failed.Error.Message, "not a valid input reference");
        }
        Assert.AreEqual(0, search.Calls.Count);
    }

    [TestMethod]
    public void ScriptSourceThatIsOnlyAReference_IsRefused()
    {
        var script = new WispStep
        {
            Id = "run", Mode = StepMode.Direct, Gateway = GatewayType.Script,
            Params = Json("""{"script":" {{inputs.code}} "}""")
        };

        foreach (var inputs in new[] { """{"code":"print(1)"}""", null })
        {
            var error = WispInputs.TryExpand(Wisp(inputs, script), out _, out _);

            Assert.AreEqual(FailureCategory.Structural, error!.Category);
            StringAssert.Contains(error.Message, "{{inputs.code}}");
            StringAssert.Contains(error.Message, "input_data");
        }
    }

    [TestMethod]
    public void ReferenceInTheToolsList_IsRefused()
    {
        var definition = Wisp("""{"server":"mail"}""", SearchStep("""{"query":"q"}""")) with { Tools = ["web_browse", "{{inputs.server}}"] };

        var error = WispInputs.TryExpand(definition, out _, out _);

        Assert.AreEqual(FailureCategory.Structural, error!.Category);
        StringAssert.Contains(error.Message, "'tools'");
    }

    [TestMethod]
    [DataRow("""{"body":"see {{steps.fetch.result}}"}""", "{{steps.fetch.result}}")]
    [DataRow("""{"body":{"deep":["{{inputs.other}}"]},"other":"x"}""", "{{inputs.other}}")]
    [DataRow("""{"body":"{{item.id}}"}""", "{{item.id}}")]
    public void TemplateInsideAnInputValue_IsRefused(string inputs, string template)
    {
        var error = WispInputs.TryExpand(Wisp(inputs, SearchStep("""{"query":"{{inputs.body}}"}""")), out _, out _);

        Assert.AreEqual(FailureCategory.Structural, error!.Category);
        StringAssert.Contains(error.Message, template);
        StringAssert.Contains(error.Message, "literal");
    }

    [TestMethod]
    public void OtherDoubleBraceText_InAnInputValue_IsAllowed()
    {
        var definition = Wisp("""{"body":"Hello {{name}}, since {{last_seen}}"}""", SearchStep("""{"query":"{{inputs.body}}"}"""));

        Assert.IsNull(WispInputs.TryExpand(definition, out var expanded, out _));
        Assert.AreEqual("Hello {{name}}, since {{last_seen}}", expanded.Steps[0].Params!.Value.GetProperty("query").GetString());
    }

    [TestMethod]
    public void InputsAsAForEachAlias_IsRefused()
    {
        var definition = Wisp(null,
            SearchStep("""{"query":"q"}"""),
            new WispStep
            {
                Id = "fetch", Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_browse",
                ForEach = "{{steps.search.result.items}}", As = "inputs", Params = Json("""{"url":"{{item.id}}"}""")
            });

        var error = ForEachStepValidator.Validate(definition.Steps[1], 1, definition);

        StringAssert.Contains(error!.Message, "reserved");
    }

    // ── Parsing and hashes ───────────────────────────────────────────────────

    [TestMethod]
    public void Inputs_AreParsedFromTheDefinitionJson()
    {
        var definition = SpawnWispsExecutor.ParseDefinition("""
            {"description":"d","inputs":{"account":"work"},
             "steps":[{"id":"search","mode":"Direct","gateway":"Web","tool":"web_search","params":{"query":"{{inputs.account}}"}}]}
            """, out var error);

        Assert.IsNull(error);
        Assert.AreEqual("work", definition!.Inputs!.Value.GetProperty("account").GetString());
    }

    [TestMethod]
    public void DefinitionJson_OfAWispWithoutInputs_HasNoInputsKey()
    {
        var json = JsonSerializer.Serialize(Wisp(null, SearchStep("""{"query":"q"}""")), CamelCase);

        Assert.IsFalse(json.Contains("\"inputs\"", StringComparison.Ordinal), json);
    }

    [TestMethod]
    public void DefinitionHash_CoversInputValues_ShapeHashOnlyTheirNames()
    {
        var step = SearchStep("""{"query":"{{inputs.account}}"}""");
        var work = Wisp("""{"account":"work","max":10}""", step);
        var home = Wisp("""{"max":5,"account":"home"}""", step);
        var renamed = Wisp("""{"acct":"work","max":10}""", step);
        var none = Wisp(null, step);
        var empty = Wisp("{}", step);

        Assert.AreNotEqual(DefinitionHash(work), DefinitionHash(home));
        Assert.AreEqual(SpawnWispsExecutor.ComputeShapeHash(work), SpawnWispsExecutor.ComputeShapeHash(home));
        Assert.AreNotEqual(SpawnWispsExecutor.ComputeShapeHash(work), SpawnWispsExecutor.ComputeShapeHash(renamed));
        Assert.AreNotEqual(SpawnWispsExecutor.ComputeShapeHash(work), SpawnWispsExecutor.ComputeShapeHash(none));
        Assert.AreEqual(SpawnWispsExecutor.ComputeShapeHash(none), SpawnWispsExecutor.ComputeShapeHash(empty));
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static string DefinitionHash(WispDefinition definition) =>
        SpawnWispsExecutor.ComputeDefinitionHash(JsonSerializer.Serialize(definition, CamelCase));

    private static (WispExecutor Executor, FakeToolRegistry Registry) Create()
    {
        var registry = new FakeToolRegistry();
        var executor = new WispExecutor(registry, new ConcurrentWorkingMemory(), agentLoopRunner: null!,
            new WispOptions(), NullLogger<WispExecutor>.Instance);
        return (executor, registry);
    }

    private static DelegateToolExecutor Register(FakeToolRegistry registry, string name)
    {
        var executor = new DelegateToolExecutor(_ => Task.FromResult(
            new ToolInvokeResponse { ToolCallId = "c", ToolName = name, Content = "ok" }));
        registry.Register(new ToolRegistration { Name = name, Description = name, Source = "web" }, executor);
        return executor;
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static WispStep SearchStep(string paramsJson) => new()
    {
        Id = "search", Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_search",
        Params = Json(paramsJson)
    };

    private static WispDefinition Wisp(string? inputsJson, params WispStep[] steps) => new()
    {
        Description = "inputs test",
        Inputs = inputsJson is null ? null : Json(inputsJson),
        Steps = steps
    };
}
