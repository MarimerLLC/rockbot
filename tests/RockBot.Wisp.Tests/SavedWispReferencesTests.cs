using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Host;
using RockBot.Tools;
using RockBot.Wisp;

namespace RockBot.Wisp.Tests;

/// <summary>
/// Running a saved wisp by reference (#899): <c>{ "wisp": "skill/file", "inputs": {...} }</c>.
/// </summary>
[TestClass]
public class SavedWispReferencesTests
{
    private const string Saved = """
        {"description":"Search for a term","inputs":{"term":"cats","max":10},
         "steps":[{"id":"search","mode":"Direct","gateway":"Web","tool":"web_search",
                   "params":{"query":"{{inputs.term}}","limit":"{{inputs.max}}"}}]}
        """;

    [TestMethod]
    public async Task Reference_RunsTheSavedWisp_WithGivenInputsOverItsDefaults()
    {
        var (executor, search, _) = await CreateAsync();

        var response = await Spawn(executor, """
            [ { "wisp": "research/search.json", "inputs": { "term": "dogs" } },
              { "wisp": "research/search.json" },
              { "wisp": "research/search", "inputs": { "max": 3 }, "description": "Three cats" } ]
            """);

        Assert.IsFalse(response.IsError, response.Content);
        var calls = search.Calls.Select(c => JsonDocument.Parse(c.Arguments!).RootElement)
            .Select(a => (Query: a.GetProperty("query").GetString(), Limit: a.GetProperty("limit").GetInt32()))
            .OrderBy(c => c.Query).ThenBy(c => c.Limit).ToList();
        CollectionAssert.AreEqual(new[] { ("cats", 3), ("cats", 10), ("dogs", 10) }, calls);
        StringAssert.Contains(response.Content!, "\"Search for a term\" [ok]");
        StringAssert.Contains(response.Content!, "\"Three cats\" [ok]");
    }

    [TestMethod]
    public async Task Reference_HasTheSavedWispsShapeHash()
    {
        var (executor, _, log) = await CreateAsync();

        await Spawn(executor, """[ { "wisp": "research/search.json", "inputs": { "term": "dogs" } } ]""");

        var record = await WaitForRecord(log);
        Assert.AreEqual(
            SpawnWispsExecutor.ComputeShapeHash(SpawnWispsExecutor.ParseDefinition(Saved, out _)!),
            record.ShapeHash);
    }

    [TestMethod]
    public async Task MixedWithFullDefinitions_OnlyTheReferenceIsReplaced()
    {
        var (executor, search, _) = await CreateAsync();

        var response = await Spawn(executor, """
            [ { "description": "inline", "steps": [ { "id": "s", "mode": "Direct", "gateway": "Web", "tool": "web_search", "params": { "query": "inline", "limit": 1 } } ] },
              { "wisp": "research/search.json" } ]
            """);

        Assert.IsFalse(response.IsError, response.Content);
        Assert.AreEqual(2, search.Calls.Count);
        StringAssert.Contains(response.Content!, "\"inline\" [ok]");
    }

    [TestMethod]
    [DataRow("""{ "wisp": "research/search.json", "inputs": { "trem": "dogs" } }""", "has no input 'trem'", "'term', 'max'")]
    [DataRow("""{ "wisp": "research/missing.json" }""", "has no Wisp resource 'missing.json'", "'search.json'")]
    [DataRow("""{ "wisp": "nope/search.json" }""", "skill 'nope' was not found", "")]
    [DataRow("""{ "wisp": "search.json" }""", "<skill>/<resource file>", "")]
    [DataRow("""{ "wisp": "research/search.json", "steps": [] }""", "not 'steps'", "get_skill_resource")]
    [DataRow("""{ "wisp": "research/search.json", "inputs": ["dogs"] }""", "must be a JSON object", "")]
    [DataRow("""{ "wisp": "research/notes.md" }""", "has no Wisp resource 'notes.md'", "")]
    [DataRow("""{ "wisp": "research/broken.json" }""", "is not a wisp definition", "")]
    public async Task BadReference_FailsTheCallBeforeAnythingRuns(string definition, string expected, string alsoExpected)
    {
        var (executor, search, _) = await CreateAsync();

        var response = await Spawn(executor, $"[ {definition}, {{ \"wisp\": \"research/search.json\" }} ]");

        Assert.IsTrue(response.IsError, response.Content);
        StringAssert.Contains(response.Content!, expected);
        StringAssert.Contains(response.Content!, alsoExpected);
        Assert.AreEqual(0, search.Calls.Count);
    }

    [TestMethod]
    public async Task Reference_WithoutASkillStore_IsRefused()
    {
        var registry = new FakeToolRegistry();
        var memory = new ConcurrentWorkingMemory();
        var options = new WispOptions();
        var executor = new SpawnWispsExecutor(
            new WispExecutor(registry, memory, agentLoopRunner: null!, options, NullLogger<WispExecutor>.Instance),
            executionLog: null, feedbackStore: null, memory, options, NullLogger<SpawnWispsExecutor>.Instance);

        var response = await Spawn(executor, """[ { "wisp": "research/search.json" } ]""");

        Assert.IsTrue(response.IsError);
        StringAssert.Contains(response.Content!, "not available");
    }

    [TestMethod]
    public async Task SavedBodyTheNodeModelRefuses_IsAnError_NotAnException()
    {
        var (executor, search, _) = await CreateAsync();

        var response = await Spawn(executor, """[ { "wisp": "research/duplicate.json" } ]""");

        Assert.IsTrue(response.IsError);
        StringAssert.Contains(response.Content!, "'research/duplicate.json' could not be loaded");
        Assert.AreEqual(0, search.Calls.Count);
    }

    [TestMethod]
    public async Task ReferenceNamingOnlyASkill_SaysToAddTheFile()
    {
        var (executor, _, _) = await CreateAsync();

        var response = await Spawn(executor, """[ { "wisp": "calendar/scan" } ]""");

        Assert.IsTrue(response.IsError);
        StringAssert.Contains(response.Content!, "'calendar/scan' is a skill");
        StringAssert.Contains(response.Content!, "'fanout.json'");
    }

    [TestMethod]
    public async Task SavedWispWithoutADescription_RunsUnderItsName()
    {
        var (executor, _, _) = await CreateAsync();

        var response = await Spawn(executor, """[ { "wisp": "calendar/scan/fanout.json" } ]""");

        Assert.IsFalse(response.IsError, response.Content);
        StringAssert.Contains(response.Content!, "\"calendar/scan/fanout.json\" [ok]");
    }

    [TestMethod]
    public async Task Reference_RecordsThatTheSkillWasUsed_OncePerCall()
    {
        var usage = new InMemorySkillUsageStore();
        var (executor, _, _) = await CreateAsync(usage);

        await Spawn(executor, """[ { "wisp": "research/search.json" }, { "wisp": "research/search.json", "inputs": { "max": 2 } } ]""");
        await Spawn(executor, """[ { "wisp": "research/missing.json" } ]""");

        var events = await usage.GetBySessionAsync("s1");
        Assert.AreEqual(1, events.Count);
        Assert.AreEqual("research", events[0].SkillName);
    }

    [TestMethod]
    public void Merge_SavedWispWithoutInputs_TakesNone()
    {
        var saved = """{"description":"d","steps":[{"id":"s","mode":"Direct","gateway":"Web","tool":"web_search"}]}""";

        var (plain, plainError) = SavedWispReferences.Merge(Reference("""{"wisp":"a/b.json"}"""), saved, "a/b.json");
        Assert.IsNull(plainError);
        Assert.IsNull(plain!["inputs"]);

        var (_, error) = SavedWispReferences.Merge(Reference("""{"wisp":"a/b.json","inputs":{"x":1}}"""), saved, "a/b.json");
        StringAssert.Contains(error!, "It takes no inputs");
    }

    [TestMethod]
    public void Merge_AcceptsASavedOneElementArray()
    {
        var (definition, error) = SavedWispReferences.Merge(
            Reference("""{"wisp":"a/b.json","inputs":{"term":"dogs"}}"""), $"[{Saved}]", "a/b.json");

        Assert.IsNull(error);
        Assert.AreEqual("dogs", definition!["inputs"]!["term"]!.GetValue<string>());
        Assert.AreEqual(10, definition["inputs"]!["max"]!.GetValue<int>());
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static JsonObject Reference(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static async Task<(SpawnWispsExecutor Executor, DelegateToolExecutor Search, FakeWispExecutionLog Log)> CreateAsync(
        InMemorySkillUsageStore? usage = null)
    {
        var registry = new FakeToolRegistry();
        var memory = new ConcurrentWorkingMemory();
        var options = new WispOptions();
        var log = new FakeWispExecutionLog();
        var skills = new InMemorySkillStore();
        await skills.SaveAsync(new Skill("research", "research", "# research", DateTimeOffset.UtcNow));
        await skills.AttachResourceAsync("research", new SkillResourceInput("search.json", SkillResourceType.Wisp, "search", Saved));
        await skills.AttachResourceAsync("research", new SkillResourceInput("broken.json", SkillResourceType.Wisp, "broken", """{"description":"no steps"}"""));
        await skills.AttachResourceAsync("research", new SkillResourceInput("notes.md", SkillResourceType.Markdown, "notes", "# notes"));
        await skills.AttachResourceAsync("research", new SkillResourceInput("duplicate.json", SkillResourceType.Wisp, "duplicate",
            """{"description":"d","inputs":{"a":1},"inputs":{"a":2},"steps":[{"id":"s","mode":"Direct","gateway":"Web","tool":"web_search"}]}"""));
        await skills.SaveAsync(new Skill("calendar/scan", "scan", "# scan", DateTimeOffset.UtcNow));
        await skills.AttachResourceAsync("calendar/scan", new SkillResourceInput("fanout.json", SkillResourceType.Wisp, "fanout",
            """{"steps":[{"id":"s","mode":"Direct","gateway":"Web","tool":"web_search","params":{"query":"q"}}]}"""));

        var search = new DelegateToolExecutor(_ => Task.FromResult(
            new ToolInvokeResponse { ToolCallId = "c", ToolName = "web_search", Content = "ok" }));
        registry.Register(new ToolRegistration { Name = "web_search", Description = "Search", Source = "web" }, search);

        var executor = new SpawnWispsExecutor(
            new WispExecutor(registry, memory, agentLoopRunner: null!, options, NullLogger<WispExecutor>.Instance),
            log, feedbackStore: null, memory, options, NullLogger<SpawnWispsExecutor>.Instance, skillStore: skills,
            skillUsageStore: usage);
        return (executor, search, log);
    }

    private static Task<ToolInvokeResponse> Spawn(SpawnWispsExecutor executor, string definitionsJson) =>
        executor.ExecuteAsync(new ToolInvokeRequest
        {
            ToolCallId = "tc", ToolName = "spawn_wisps", SessionId = "s1",
            Arguments = $$"""{ "definitions": {{definitionsJson}} }"""
        }, CancellationToken.None);

    private static async Task<WispExecutionRecord> WaitForRecord(FakeWispExecutionLog log)
    {
        for (var waited = 0; waited < 10_000; waited += 20)
        {
            lock (log.Records)
            {
                if (log.Records.Count > 0)
                    return log.Records[0];
            }
            await Task.Delay(20);
        }
        throw new AssertFailedException("No execution record was written.");
    }
}
