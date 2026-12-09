using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Host;
using RockBot.Tools;
using RockBot.Wisp;

namespace RockBot.Wisp.Tests;

/// <summary>
/// What started a wisp run, and the saved wisp it came from, are kept on its execution record
/// (#933), so the run history can say who runs what. Refused dispatches are counted where the
/// agent's introspection can read them.
/// </summary>
[TestClass]
public sealed class WispStartedByTests
{
    private const string SearchWisp = """
        {"description":"new mail","steps":[{"id":"search","mode":"Direct","gateway":"Web","tool":"web_search","params":{"query":"q"}}]}
        """;

    [TestMethod]
    [DataRow("session/blazor-session", WispStartedBy.User, null)]
    [DataRow("patrol/morning-brief", WispStartedBy.Schedule, "morning-brief")]
    [DataRow("session/patrol/morning-brief", WispStartedBy.Schedule, "morning-brief")]
    [DataRow("subagent/run-7", WispStartedBy.Subagent, "run-7")]
    [DataRow("session/subagent/run-7", WispStartedBy.Subagent, "run-7")]
    [DataRow("worker/run-9", WispStartedBy.Worker, "run-9")]
    [DataRow("a2a-inbound/agent-x", WispStartedBy.Agent, "a2a-inbound/agent-x")]
    [DataRow("subagent/", WispStartedBy.Agent, "subagent/")]
    [DataRow(null, WispStartedBy.Agent, null)]
    public void StartedByFor_ReadsTheSessionsNamespace(string? sessionId, string kind, string? name)
    {
        var startedBy = SpawnWispsExecutor.StartedByFor(sessionId);

        Assert.AreEqual(kind, startedBy.Kind);
        Assert.AreEqual(name, startedBy.Name);
    }

    [TestMethod]
    public async Task ASavedRun_LogsTheWispItCameFrom_AndWhatStartedIt()
    {
        var (spawn, log, _) = Create();
        var runner = new SavedWispRunner(spawn, NullLogger<SavedWispRunner>.Instance);

        var run = await runner.RunAsync(SearchWisp, "patrol/morning-brief",
            savedFrom: "mail/unread.json", startedBy: new WispStartedBy(WispStartedBy.Gate, "morning-brief"), CancellationToken.None);

        Assert.IsTrue(run.Succeeded, run.Error);
        var record = await SingleRecordAsync(log);
        Assert.AreEqual("mail/unread.json", record.SavedFrom);
        Assert.AreEqual(new WispStartedBy(WispStartedBy.Gate, "morning-brief"), record.StartedBy);
    }

    [TestMethod]
    public async Task ASavedRun_WithNoStartedBy_IsAttributedFromItsSession()
    {
        var (spawn, log, _) = Create();
        var runner = new SavedWispRunner(spawn, NullLogger<SavedWispRunner>.Instance);

        await runner.RunAsync(SearchWisp, "patrol/morning-brief", CancellationToken.None);

        var record = await SingleRecordAsync(log);
        Assert.IsNull(record.SavedFrom);
        Assert.AreEqual(new WispStartedBy(WispStartedBy.Schedule, "morning-brief"), record.StartedBy);
    }

    [TestMethod]
    public async Task ASpawnWispsCall_IsAttributedToTheSubagentThatMadeIt()
    {
        var (spawn, log, _) = Create();

        var response = await spawn.ExecuteAsync(new ToolInvokeRequest
        {
            ToolCallId = "tc-1",
            ToolName = "spawn_wisps",
            Arguments = $$"""{"definitions":[{{SearchWisp}}]}""",
            SessionId = "subagent/run-7",
        }, CancellationToken.None);

        Assert.IsFalse(response.IsError, response.Content);
        var record = await SingleRecordAsync(log);
        Assert.AreEqual(new WispStartedBy(WispStartedBy.Subagent, "run-7"), record.StartedBy);
    }

    [TestMethod]
    public async Task ARunsLlmRequests_AreRecordedWithIt_AndARunWithoutAnyRecordsNoCost()
    {
        // #933: the tool here stands in for an LLM request made during the wisp (an LLM step or an
        // MCP parameter auto-correct), which the usage ledger adds to the wisp's collector.
        var registry = new FakeToolRegistry();
        registry.Register(new ToolRegistration { Name = "web_search", Description = "Search", Source = "web" },
            new DelegateToolExecutor(_ =>
            {
                WispCostContext.Current?.Add(1200, 300, 0.0042);
                return Task.FromResult(new ToolInvokeResponse { ToolCallId = "c", ToolName = "web_search", Content = "results" });
            }));
        var memory = new FakeWorkingMemory();
        var log = new FakeWispExecutionLog();
        var options = new WispOptions();
        var spawn = new SpawnWispsExecutor(new WispExecutor(registry, memory, agentLoopRunner: null!, options,
            NullLogger<WispExecutor>.Instance), log, feedbackStore: null, memory, options, NullLogger<SpawnWispsExecutor>.Instance);
        var (plain, plainLog, _) = Create();

        await spawn.ExecuteAsync(new ToolInvokeRequest
        {
            ToolCallId = "tc-1", ToolName = "spawn_wisps", Arguments = $$"""{"definitions":[{{SearchWisp}}]}""", SessionId = "session/s",
        }, CancellationToken.None);
        await plain.ExecuteAsync(new ToolInvokeRequest
        {
            ToolCallId = "tc-2", ToolName = "spawn_wisps", Arguments = $$"""{"definitions":[{{SearchWisp}}]}""", SessionId = "session/s",
        }, CancellationToken.None);

        var record = await SingleRecordAsync(log);
        Assert.AreEqual(0, record.LlmSteps, "no LLM step ran; the request was the stand-in");
        Assert.AreEqual(1200, record.InputTokens);
        Assert.AreEqual(300, record.OutputTokens);
        Assert.AreEqual(0.0042, record.CostUsd!.Value, 1e-12);
        Assert.IsNull(WispCostContext.Current, "the collector is the wisp's only");
        var free = await SingleRecordAsync(plainLog);
        Assert.IsNull(free.CostUsd, "a run that made no LLM request records no cost, not $0");
        Assert.IsNull(free.LlmSteps);
    }

    [TestMethod]
    public void StartedBy_RoundTrips_AndIsAbsentOnOlderRecords()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };
        var record = new WispExecutionRecord
        {
            WispId = "wisp-1",
            Description = "d",
            DefinitionHash = "h",
            Succeeded = true,
            StepCount = 1,
            StepsCompleted = 1,
            DurationMs = 5,
            Timestamp = DateTimeOffset.UtcNow,
        };

        var withoutJson = JsonSerializer.Serialize(record, options);
        var withJson = JsonSerializer.Serialize(record with { StartedBy = new WispStartedBy(WispStartedBy.Worker, "run-9") }, options);
        const string olderLine = """{"wispId":"w","description":"d","definitionHash":"h","succeeded":true,"stepCount":1,"stepsCompleted":1,"durationMs":5,"timestamp":"2026-11-01T00:00:00+00:00"}""";

        Assert.IsFalse(withoutJson.Contains("startedBy", StringComparison.Ordinal), "left out of the line when null");
        StringAssert.Contains(withJson, "\"startedBy\":{\"kind\":\"worker\",\"name\":\"run-9\"}");
        Assert.AreEqual(new WispStartedBy(WispStartedBy.Worker, "run-9"),
            JsonSerializer.Deserialize<WispExecutionRecord>(withJson, options)!.StartedBy);
        Assert.IsNull(JsonSerializer.Deserialize<WispExecutionRecord>(olderLine, options)!.StartedBy);
    }

    [TestMethod]
    public async Task ARefusedDispatch_IsCounted()
    {
        var options = new WispOptions { DispatchCircuitBreakerEnabled = true, DispatchCircuitBreakerMaxPerWindow = 1 };
        var (spawn, _, _) = Create(options, new WispDispatchCircuitBreaker(options, TimeProvider.System));
        var runner = new SavedWispRunner(spawn, NullLogger<SavedWispRunner>.Instance);
        var before = WispDiagnostics.CircuitBreakerTripsSinceStart;

        var first = await runner.RunAsync(SearchWisp, "session/s", CancellationToken.None);
        var refused = await runner.RunAsync(SearchWisp, "session/s", CancellationToken.None);

        Assert.IsTrue(first.Succeeded, first.Error);
        Assert.IsFalse(refused.Succeeded);
        // Other tests may trip the breaker at the same time, so this checks a rise, not an exact count.
        Assert.IsTrue(WispDiagnostics.CircuitBreakerTripsSinceStart > before);
    }

    private static (SpawnWispsExecutor Spawn, FakeWispExecutionLog Log, FakeToolRegistry Registry) Create(
        WispOptions? options = null, WispDispatchCircuitBreaker? breaker = null)
    {
        options ??= new WispOptions();
        var registry = new FakeToolRegistry();
        registry.Register(new ToolRegistration { Name = "web_search", Description = "Search", Source = "web" },
            new FakeToolExecutor("results"));
        var memory = new FakeWorkingMemory();
        var log = new FakeWispExecutionLog();
        var wispExecutor = new WispExecutor(registry, memory, agentLoopRunner: null!, options,
            NullLogger<WispExecutor>.Instance);
        var spawn = new SpawnWispsExecutor(wispExecutor, log, feedbackStore: null, memory, options,
            NullLogger<SpawnWispsExecutor>.Instance, breaker);
        return (spawn, log, registry);
    }

    /// <summary>The run is logged fire-and-forget, so wait for it.</summary>
    private static async Task<WispExecutionRecord> SingleRecordAsync(FakeWispExecutionLog log)
    {
        for (var i = 0; i < 100; i++)
        {
            lock (log.Records)
            {
                if (log.Records.Count > 0)
                    return log.Records.Single();
            }
            await Task.Delay(20);
        }
        Assert.Fail("The run was never logged");
        return null!;
    }
}
