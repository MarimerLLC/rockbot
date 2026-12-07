using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Host;
using RockBot.Tools;
using RockBot.Wisp;

namespace RockBot.Wisp.Tests;

/// <summary>
/// Wisp hand-off through working memory (#899): <c>save_as</c> on a step and inputs read with
/// <c>from_wm</c>.
/// </summary>
[TestClass]
public class WispMemoryTests
{
    private const string Found = """{"messages":[{"id":"m1"},{"id":"m2"}]}""";

    // ── save_as ──────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task SaveAs_WritesTheStepsOutput_UnderTheKey_WithItsLifetimeAndWriter()
    {
        var memory = new RecordingWorkingMemory();
        var (executor, registry) = Create(memory);
        Register(registry, "web_search", Found);

        var result = await executor.ExecuteAsync(Wisp(
            Step("search") with { SaveAs = " shared/mail/unread ", SaveTtlMinutes = 240 },
            Set("n", """{"count":"{{steps.search.result.messages}}"}""") with { SaveAs = "shared/mail/count" }),
            "wisp-m", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        var saved = memory.Writes.Single(w => w.Key == "shared/mail/unread");
        Assert.AreEqual(Found, saved.Value);
        Assert.AreEqual(TimeSpan.FromMinutes(240), saved.Ttl);
        Assert.AreEqual("wisp/wisp-m", saved.Writer, "no spawning session was given");
        Assert.AreEqual("wisp-saved", saved.Category);
        Assert.AreEqual(TimeSpan.FromMinutes(60), memory.Writes.Single(w => w.Key == "shared/mail/count").Ttl);
        Assert.AreEqual("shared/mail/unread", result.StepResults[0].SavedAs);

        var text = SpawnWispsExecutor.FormatBatchResult(Batch(result));
        StringAssert.Contains(text, "Step search saved its output to working memory: `shared/mail/unread`");
        Assert.AreEqual("shared/mail/count", SpawnWispsExecutor.SavedKeys(result)!["n"]);
    }

    [TestMethod]
    public async Task SaveAs_RecordsTheSpawningSession_AndSavesAnEmptyOutputToo()
    {
        var memory = new RecordingWorkingMemory();
        var (executor, registry) = Create(memory);
        registry.Register(new ToolRegistration { Name = "web_search", Description = "Search", Source = "web" }, new FakeToolExecutor(content: null));

        var result = await executor.ExecuteAsync(
            Wisp(Step("search") with { SaveAs = "shared/job/status" }), "wisp-m", parentSessionId: "patrol/mail", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        var saved = memory.Writes.Single(w => w.Key == "shared/job/status");
        Assert.AreEqual("", saved.Value);
        Assert.AreEqual("patrol/mail via wisp/wisp-m", saved.Writer);
        Assert.AreEqual("shared/job/status", result.StepResults[0].SavedAs);
    }

    [TestMethod]
    public async Task SaveAs_ReportsWhatWorkingMemoryEvictedToMakeRoom()
    {
        var memory = new RecordingWorkingMemory { Evict = ["shared/drafts/tina", "shared/old"] };
        var (executor, registry) = Create(memory);
        Register(registry, "web_search", Found);

        var result = await executor.ExecuteAsync(Wisp(Step("search") with { SaveAs = "shared/mail/unread" }), "wisp-m", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess);
        CollectionAssert.AreEqual(new[] { "shared/drafts/tina", "shared/old" }, result.StepResults[0].SaveEvicted!.ToArray());
        StringAssert.Contains(SpawnWispsExecutor.FormatBatchResult(Batch(result)),
            "`shared/mail/unread`. To make room, working memory EVICTED: `shared/drafts/tina`, `shared/old`");
    }

    [TestMethod]
    public void Validate_RefusesTwoStepsSavingToTheSameKey()
    {
        var error = WispMemory.Validate(Wisp(
            Step("search") with { SaveAs = "shared/mail/unread" },
            Step("fetch") with { SaveAs = " Shared/Mail/Unread " }), new WispOptions(), out var index);

        Assert.AreEqual(1, index);
        StringAssert.Contains(error!.Message, "which step 'search' already saves to");
    }

    [TestMethod]
    public async Task FromWm_TemplateLookingText_IsFineInAValue_AndRefusedInParams()
    {
        var memory = new RecordingWorkingMemory();
        memory.Store["shared/mail/found"] = """{"messages":[{"body":"quoting {{steps.fetch.result}} here"}]}""";
        var (executor, registry) = Create(memory);
        var search = Register(registry, "web_search", "{}");

        var counted = await executor.ExecuteAsync(
            Wisp(Set("n", """{"count":"{{inputs.found.messages}}"}""")) with { Inputs = Json("""{"found":{"from_wm":"shared/mail/found"}}""") },
            "wisp-m", CancellationToken.None);
        var inParams = await executor.ExecuteAsync(
            Wisp(Step("search") with { Params = Json("""{"query":"{{inputs.found.messages}}"}""") }) with { Inputs = Json("""{"found":{"from_wm":"shared/mail/found"}}""") },
            "wisp-m2", CancellationToken.None);

        Assert.IsTrue(counted.IsSuccess, counted.FailedStep?.Error?.Message);
        Assert.AreEqual("1", counted.StepResults[0].Content);
        Assert.IsFalse(inParams.IsSuccess);
        Assert.AreEqual(0, search.Calls.Count);
        StringAssert.Contains(inParams.StepResults.Single().Error!.Message, "contains the template");
    }

    [TestMethod]
    public async Task FromWm_DataShapedLikeAnOperator_IsUsedAsData()
    {
        var memory = new RecordingWorkingMemory();
        memory.Store["shared/search/last"] = """{"items":[{"id":"a"}],"paging":{"count":5}}""";
        var (executor, registry) = Create(memory);

        var result = await executor.ExecuteAsync(Wisp(
            Set("all", "\"{{inputs.found}}\""),
            Set("more", """{"gt":["{{inputs.found.paging.count}}",1]}"""),
            Set("page", """{"eq":["{{inputs.found.paging}}",{"$literal":{"count":5}}]}"""))
            with { Inputs = Json("""{"found":{"from_wm":"shared/search/last"}}""") }, "wisp-m", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        Assert.AreEqual("""{"items":[{"id":"a"}],"paging":{"count":5}}""", result.StepResults[0].Content);
        Assert.AreEqual("true", result.StepResults[1].Content);
        Assert.AreEqual("true", result.StepResults[2].Content);
    }

    [TestMethod]
    public void AWispThatSaves_IsNotReadOnly_ForAGate()
    {
        var check = SavedWispRunner.InspectDefinition(Wisp(
            new WispStep { Id = "search", Mode = StepMode.Direct, Gateway = GatewayType.Mcp, Server = "mail", Tool = "search_messages", SaveAs = "shared/mail/unread" }));

        Assert.IsFalse(check.ReadOnly);
        StringAssert.Contains(check.Reason, "save_as");
    }

    [TestMethod]
    public async Task SaveAs_OnAForEachStep_SavesTheAggregate_AndAKeyCanUseAnInput()
    {
        var memory = new RecordingWorkingMemory();
        var (executor, registry) = Create(memory);
        Register(registry, "web_search", Found);
        Register(registry, "web_browse", "page");

        var definition = Wisp(
            Step("search"),
            new WispStep
            {
                Id = "fetch", Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_browse",
                ForEach = "{{steps.search.result.messages}}", Params = Json("""{"url":"{{item.id}}"}"""),
                SaveAs = "shared/mail/{{inputs.account}}/pages"
            }) with { Inputs = Json("""{"account":"work"}""") };

        var result = await executor.ExecuteAsync(definition, "wisp-m", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        var saved = memory.Writes.Single(w => w.Key == "shared/mail/work/pages");
        Assert.AreEqual(2, JsonDocument.Parse(saved.Value).RootElement.GetArrayLength());
    }

    [TestMethod]
    public async Task SaveAs_IsNotWritten_ForAStepThatFailedOrWasSkipped()
    {
        var memory = new RecordingWorkingMemory();
        var (executor, registry) = Create(memory);
        Register(registry, "web_search", Found);
        registry.Register(new ToolRegistration { Name = "web_browse", Description = "Browse", Source = "web" },
            new FakeToolExecutor(error: "boom"));

        var result = await executor.ExecuteAsync(Wisp(
            Step("search"),
            Step("guarded") with { SaveAs = "shared/a", When = Json("""{"eq":[1,2]}""") },
            new WispStep
            {
                Id = "broken", Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_browse",
                Params = Json("""{"url":"u"}"""), SaveAs = "shared/b"
            }), "wisp-m", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.IsFalse(memory.Writes.Any(w => w.Key.StartsWith("shared/", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task SaveAs_ThatWorkingMemoryRefuses_FailsTheStep_KeepingItsOutputAndCall()
    {
        var memory = new RecordingWorkingMemory { Refuse = "the shared namespace is full" };
        var (executor, registry) = Create(memory);
        var search = Register(registry, "web_search", Found);

        var result = await executor.ExecuteAsync(Wisp(
            Step("search") with { SaveAs = "shared/mail/unread" },
            Step("after")), "wisp-m", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(1, search.Calls.Count, "the step after it did not run");
        var failed = result.FailedStep!;
        Assert.AreEqual(FailureCategory.External, failed.Error!.Category);
        StringAssert.Contains(failed.Error.Message, "ran, but saving its output to working memory key 'shared/mail/unread' failed");
        StringAssert.Contains(failed.Error.Message, "the shared namespace is full");
        Assert.AreEqual(Found, failed.Content);
        Assert.AreEqual(1, failed.ToolCalls!.Count);
        Assert.IsNull(failed.SavedAs);
    }

    [TestMethod]
    [DataRow("unread", "is not a full key")]
    [DataRow("/shared/x", "is not a full key")]
    [DataRow("shared//x", "is not a full key")]
    [DataRow("shared/x/", "is not a full key")]
    [DataRow("  ", "needs a working-memory key")]
    [DataRow("wisp/abc/out", "keys under 'wisp/'")]
    [DataRow("stash/s1/x", "tool-result stash")]
    [DataRow("shared/{{steps.search.result.id}}", "holds a template")]
    public async Task SaveAs_WithABadKey_FailsTheWispBeforeAnyStepRuns(string key, string expected)
    {
        var (executor, registry) = Create(new RecordingWorkingMemory());
        var search = Register(registry, "web_search", Found);

        var result = await executor.ExecuteAsync(Wisp(
            Step("search"),
            Step("save") with { SaveAs = key }), "wisp-m", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(0, search.Calls.Count);
        var failed = result.StepResults.Single();
        Assert.AreEqual("save", failed.StepId);
        Assert.AreEqual(FailureCategory.Structural, failed.Error!.Category);
        StringAssert.Contains(failed.Error.Message, expected);
    }

    [TestMethod]
    public void Validate_AllowsSaveAsOnA2A_RefusesAStrayTtl_AndATtlOutOfRange()
    {
        var a2a = new WispStep { Id = "ask", Mode = StepMode.Direct, Gateway = GatewayType.A2A, Agent = "a", Skill = "s", Message = "m", SaveAs = "shared/x" };
        var options = new WispOptions();

        // #912: an A2A step returns the agent's answer, so there is a result to save.
        Assert.IsNull(WispMemory.Validate(Wisp(a2a), options, out _));
        StringAssert.Contains(WispMemory.Validate(Wisp(Step("s") with { SaveTtlMinutes = 5 }), options, out _)!.Message, "has no 'save_as'");
        StringAssert.Contains(WispMemory.Validate(Wisp(Step("s") with { SaveAs = "shared/x", SaveTtlMinutes = 0 }), options, out _)!.Message, "between 1 and 1440");
        StringAssert.Contains(WispMemory.Validate(Wisp(Step("s") with { SaveAs = "shared/x", SaveTtlMinutes = 5000 }), options, out _)!.Message, "between 1 and 1440");
        Assert.IsNull(WispMemory.Validate(Wisp(Step("s") with { SaveAs = "shared/x", SaveTtlMinutes = 1440 }), options, out _));
    }

    // ── from_wm ──────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task FromWm_ReadsAnEntryInAsAnInput_JsonAsJson_TextAsText()
    {
        var memory = new RecordingWorkingMemory();
        memory.Store["shared/mail/unread"] = Found;
        memory.Store["wisp/wisp-old/note/output"] = "plain note";
        var (executor, registry) = Create(memory);
        var search = Register(registry, "web_search", "{}");

        var definition = Wisp(
            Set("n", """{"count":"{{inputs.unread.messages}}"}"""),
            Step("search") with { Params = Json("""{"query":"{{inputs.note}} / {{inputs.literal}}"}""") })
            with { Inputs = Json("""{"unread":{"from_wm":"shared/mail/unread"},"note":{"from_wm":" wisp/wisp-old/note/output "},"literal":"x"}""") };

        var result = await executor.ExecuteAsync(definition, "wisp-m", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        Assert.AreEqual("2", result.StepResults[0].Content);
        Assert.AreEqual("plain note / x", JsonDocument.Parse(search.Calls.Single().Arguments!).RootElement.GetProperty("query").GetString());
        Assert.AreSame(definition, result.Definition, "the result keeps the definition as written, not what was read");
    }

    [TestMethod]
    [DataRow("""{"from_wm":"shared/missing"}""", "was not found or has expired")]
    [DataRow("""{"from_wm":"missing"}""", "is not a full key")]
    [DataRow("""{"from_wm":42}""", "needs a working-memory key")]
    public async Task FromWm_ThatCannotBeRead_FailsTheWispBeforeAnyStepRuns(string input, string expected)
    {
        var (executor, registry) = Create(new RecordingWorkingMemory());
        var search = Register(registry, "web_search", "{}");

        var result = await executor.ExecuteAsync(
            Wisp(Step("search")) with { Inputs = Json($$"""{"draft":{{input}}}""") }, "wisp-m", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(0, search.Calls.Count);
        Assert.AreEqual(FailureCategory.Structural, result.StepResults.Single().Error!.Category);
        StringAssert.Contains(result.StepResults.Single().Error!.Message, "Input 'draft'");
        StringAssert.Contains(result.StepResults.Single().Error!.Message, expected);
    }

    [TestMethod]
    public async Task FromWm_OnlyAnObjectThatIsExactlyThat_IsRead()
    {
        var memory = new RecordingWorkingMemory();
        var definition = Wisp(Step("search")) with
        {
            Inputs = Json("""{"a":{"from_wm":"shared/x","other":1},"b":{"nested":{"from_wm":"shared/x"}},"c":"from_wm"}""")
        };

        var (resolved, error) = await WispMemory.ResolveInputsAsync(definition, memory);

        Assert.IsNull(error);
        Assert.AreSame(definition, resolved);
    }

    [TestMethod]
    public async Task FromWm_WithMaxAge_RefusesAnEntryLeftFromAnEarlierRun()
    {
        var memory = new RecordingWorkingMemory();
        var now = DateTimeOffset.UtcNow;
        memory.Store["shared/fresh"] = "\"new\"";
        memory.StoredAt["shared/fresh"] = now.AddMinutes(-5);
        memory.Store["shared/old"] = "\"old\"";
        memory.StoredAt["shared/old"] = now.AddMinutes(-90);
        memory.Store["shared/undated"] = "\"?\"";

        WispDefinition With(string inputs) => Wisp(Step("search")) with { Inputs = Json(inputs) };

        var (fresh, freshError) = await WispMemory.ResolveInputsAsync(With("""{"v":{"from_wm":"shared/fresh","max_age_minutes":30}}"""), memory);
        var (_, oldError) = await WispMemory.ResolveInputsAsync(With("""{"v":{"max_age_minutes":30,"from_wm":"shared/old"}}"""), memory);
        var (old, noLimitError) = await WispMemory.ResolveInputsAsync(With("""{"v":{"from_wm":"shared/old"}}"""), memory);
        var (_, undatedError) = await WispMemory.ResolveInputsAsync(With("""{"v":{"from_wm":"shared/undated","max_age_minutes":30}}"""), memory);
        var (_, missingError) = await WispMemory.ResolveInputsAsync(With("""{"v":{"from_wm":"shared/none","max_age_minutes":30}}"""), memory);
        var (_, badLimit) = await WispMemory.ResolveInputsAsync(With("""{"v":{"from_wm":"shared/fresh","max_age_minutes":"soon"}}"""), memory);

        Assert.IsNull(freshError);
        Assert.AreEqual("new", fresh.Inputs!.Value.GetProperty("v").GetString());
        StringAssert.Contains(oldError!.Message, "stored 90 minutes ago, more than the 30 allowed");
        Assert.IsNull(noLimitError);
        Assert.AreEqual("old", old.Inputs!.Value.GetProperty("v").GetString());
        StringAssert.Contains(undatedError!.Message, "is not known");
        StringAssert.Contains(missingError!.Message, "was not found or has expired");
        StringAssert.Contains(badLimit!.Message, "whole number of minutes");
    }

    [TestMethod]
    [DataRow("from_memory")]
    [DataRow("fromWm")]
    [DataRow("from_working_memory")]
    public async Task FromWm_Misspelled_IsRefused_NotTakenAsAnObject(string name)
    {
        var definition = Wisp(Step("search")) with { Inputs = Json("{\"found\":{\"" + name + "\":\"shared/x\"}}") };

        var (_, error) = await WispMemory.ResolveInputsAsync(definition, new RecordingWorkingMemory());

        Assert.AreEqual(FailureCategory.Structural, error!.Category);
        StringAssert.Contains(error.Message, $"has '{name}'");
        StringAssert.Contains(error.Message, "\"from_wm\"");
    }

    [TestMethod]
    public async Task ChainedBatches_TheSecondReadsWhatTheFirstSaved_AndTheLogDoesNotHoldIt()
    {
        var memory = new RecordingWorkingMemory();
        var registry = new FakeToolRegistry();
        var options = new WispOptions();
        var log = new FakeWispExecutionLog();
        Register(registry, "web_search", Found);
        var browse = Register(registry, "web_browse", "page");
        var spawn = new SpawnWispsExecutor(
            new WispExecutor(registry, memory, agentLoopRunner: null!, options, NullLogger<WispExecutor>.Instance),
            log, feedbackStore: null, memory, options, NullLogger<SpawnWispsExecutor>.Instance);

        var first = await spawn.ExecuteAsync(new ToolInvokeRequest
        {
            ToolCallId = "tc1", ToolName = "spawn_wisps", SessionId = "s1",
            Arguments = """
                {"definitions":[{"description":"find","steps":[
                  {"id":"search","mode":"Direct","gateway":"Web","tool":"web_search","params":{"query":"q"},"save_as":"shared/mail/unread"}]}]}
                """
        }, CancellationToken.None);
        var second = await spawn.ExecuteAsync(new ToolInvokeRequest
        {
            ToolCallId = "tc2", ToolName = "spawn_wisps", SessionId = "s1",
            Arguments = """
                {"definitions":[{"description":"fetch","inputs":{"found":{"from_wm":"shared/mail/unread"}},"steps":[
                  {"id":"first","mode":"Set","value":{"first":"{{inputs.found.messages}}"}},
                  {"id":"open","mode":"Direct","gateway":"Web","tool":"web_browse","params":{"url":"{{steps.first.result.id}}"}}]}]}
                """
        }, CancellationToken.None);

        Assert.IsFalse(first.IsError, first.Content);
        StringAssert.Contains(first.Content!, "saved its output to working memory: `shared/mail/unread`");
        Assert.IsFalse(second.IsError, second.Content);
        Assert.AreEqual("m1", JsonDocument.Parse(browse.Calls.Single().Arguments!).RootElement.GetProperty("url").GetString());

        List<WispExecutionRecord> records = [];
        for (var waited = 0; waited < 10_000 && records.Count < 2; waited += 20)
        {
            await Task.Delay(20);
            lock (log.Records) { records = [.. log.Records]; }
        }
        var fetch = records.Single(r => r.Description == "fetch");
        StringAssert.Contains(fetch.DefinitionBody!, "from_wm");
        Assert.IsFalse(fetch.DefinitionBody!.Contains("m1", StringComparison.Ordinal), "what was read is not copied into the log");

        var summary = JsonDocument.Parse(memory.Store.First(e => e.Key.Contains("/summary", StringComparison.Ordinal) && e.Value.Contains("find", StringComparison.Ordinal)).Value);
        Assert.AreEqual("shared/mail/unread", summary.RootElement.GetProperty("wisps")[0].GetProperty("saved").GetProperty("search").GetString());
    }

    // ── Hashes and parsing ───────────────────────────────────────────────────

    [TestMethod]
    public void SaveAs_IsParsed_AndTheShapeKnowsThatAStepSaves_NotWhere()
    {
        var definition = SpawnWispsExecutor.ParseDefinition("""
            {"description":"d","steps":[{"id":"s","mode":"Direct","gateway":"Web","tool":"web_search","params":{"query":"q"},
              "save_as":"shared/a","save_ttl_minutes":30}]}
            """, out var error);

        Assert.IsNull(error);
        Assert.AreEqual("shared/a", definition!.Steps[0].SaveAs);
        Assert.AreEqual(30, definition.Steps[0].SaveTtlMinutes);

        var elsewhere = Wisp(definition.Steps[0] with { SaveAs = "shared/b" });
        var unsaved = Wisp(definition.Steps[0] with { SaveAs = null, SaveTtlMinutes = null });
        Assert.AreEqual(SpawnWispsExecutor.ComputeShapeHash(definition), SpawnWispsExecutor.ComputeShapeHash(elsewhere with { Description = "d" }));
        Assert.AreNotEqual(SpawnWispsExecutor.ComputeShapeHash(definition), SpawnWispsExecutor.ComputeShapeHash(unsaved));
        Assert.IsFalse(JsonSerializer.Serialize(unsaved, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })
            .Contains("save_", StringComparison.Ordinal));
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static (WispExecutor Executor, FakeToolRegistry Registry) Create(RecordingWorkingMemory memory)
    {
        var registry = new FakeToolRegistry();
        var executor = new WispExecutor(registry, memory, agentLoopRunner: null!, new WispOptions(), NullLogger<WispExecutor>.Instance);
        return (executor, registry);
    }

    private static DelegateToolExecutor Register(FakeToolRegistry registry, string name, string content)
    {
        var executor = new DelegateToolExecutor(_ => Task.FromResult(
            new ToolInvokeResponse { ToolCallId = "c", ToolName = name, Content = content }));
        registry.Register(new ToolRegistration { Name = name, Description = name, Source = "web" }, executor);
        return executor;
    }

    private static WispStep Step(string id) => new()
    {
        Id = id, Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_search", Params = Json("""{"query":"q"}""")
    };

    private static WispStep Set(string id, string valueJson) => new() { Id = id, Mode = StepMode.Set, Value = Json(valueJson) };

    private static WispDefinition Wisp(params WispStep[] steps) => new() { Description = "memory test", Steps = steps };

    private static WispBatchResult Batch(WispExecutionResult result) => new()
    {
        BatchId = "batch-test", Results = [result], TotalDuration = result.Duration
    };
}

/// <summary>A working memory double that records each write with its lifetime, category and writer.</summary>
internal sealed class RecordingWorkingMemory : IWorkingMemory
{
    public Dictionary<string, string> Store { get; } = new(StringComparer.Ordinal);

    public List<(string Key, string Value, TimeSpan? Ttl, string? Category, string? Writer)> Writes { get; } = [];

    /// <summary>When set, <see cref="TrySetAsync"/> refuses every key outside <c>wisp/</c> with this reason.</summary>
    public string? Refuse { get; set; }

    /// <summary>Keys <see cref="TrySetAsync"/> reports as evicted for a write outside <c>wisp/</c>.</summary>
    public IReadOnlyList<string>? Evict { get; set; }

    public Task SetAsync(string key, string value, TimeSpan? ttl = null, string? category = null, IReadOnlyList<string>? tags = null) =>
        SetAsync(key, value, ttl, category, tags, writer: null);

    public Task SetAsync(string key, string value, TimeSpan? ttl, string? category, IReadOnlyList<string>? tags, string? writer)
    {
        lock (Store)
        {
            Store[key] = value;
            Writes.Add((key, value, ttl, category, writer));
        }
        return Task.CompletedTask;
    }

    public async Task<WorkingMemoryWriteResult> TrySetAsync(string key, string value, TimeSpan? ttl = null,
        string? category = null, IReadOnlyList<string>? tags = null, string? writer = null)
    {
        if (Refuse is not null && !key.StartsWith("wisp/", StringComparison.Ordinal))
            return WorkingMemoryWriteResult.Refused(Refuse);
        await SetAsync(key, value, ttl, category, tags, writer);
        return Evict is not null && !key.StartsWith("wisp/", StringComparison.Ordinal)
            ? new WorkingMemoryWriteResult(true, EvictedKeys: Evict)
            : WorkingMemoryWriteResult.Ok;
    }

    public Task<string?> GetAsync(string key)
    {
        lock (Store) { return Task.FromResult(Store.TryGetValue(key, out var v) ? v : null); }
    }

    /// <summary>When each key was stored, for entries a test gives an age. Others have none.</summary>
    public Dictionary<string, DateTimeOffset> StoredAt { get; } = new(StringComparer.Ordinal);

    public Task<WorkingMemoryEntry?> GetEntryAsync(string key)
    {
        lock (Store)
        {
            return Task.FromResult(Store.TryGetValue(key, out var v)
                ? new WorkingMemoryEntry(key, v, StoredAt.GetValueOrDefault(key), DateTimeOffset.MaxValue)
                : null);
        }
    }

    public Task<IReadOnlyList<WorkingMemoryEntry>> ListAsync(string? prefix = null) =>
        Task.FromResult<IReadOnlyList<WorkingMemoryEntry>>([]);

    public Task DeleteAsync(string key)
    {
        lock (Store) { Store.Remove(key); }
        return Task.CompletedTask;
    }

    public Task ClearAsync(string? prefix = null) => Task.CompletedTask;

    public Task<IReadOnlyList<WorkingMemoryEntry>> SearchAsync(MemorySearchCriteria criteria, string? prefix = null) =>
        Task.FromResult<IReadOnlyList<WorkingMemoryEntry>>([]);
}
