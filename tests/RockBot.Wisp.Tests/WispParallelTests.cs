using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RockBot.Host;
using RockBot.Llm;
using RockBot.Memory;
using RockBot.Skills;
using RockBot.Tools;

namespace RockBot.Wisp.Tests;

/// <summary>
/// Parallel groups (#901): consecutive steps with the same <c>parallel</c> name run at the same
/// time, and the next step starts when all of them have finished.
/// </summary>
[TestClass]
public class WispParallelTests
{
    // ── Running ──────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task Members_RunConcurrently_AndTheNextStepReadsBoth()
    {
        var (executor, registry, _) = Create();
        var tracker = new InFlight();
        var browse = Register(registry, "web_browse", async r =>
        {
            using var _ = tracker.Enter();
            await Task.Delay(60);
            return Ok($"page-{Arg(r, "url")}");
        });

        var result = await executor.ExecuteAsync(Wisp(
            Browse("a", "gather"),
            Browse("b", "gather"),
            new WispStep { Id = "both", Mode = StepMode.Set, Value = Json("\"{{steps.a.result}} + {{steps.b.result}}\"") }),
            "wisp-p", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        Assert.AreEqual(2, browse.Calls.Count);
        Assert.AreEqual(2, tracker.Max, "the two members ran at the same time");
        StringAssert.Contains(result.StepResults[2].Content, "page-a + page-b");
    }

    [TestMethod]
    public async Task Results_AreRecordedInDefinitionOrder_WhenTheFirstMemberFinishesLast()
    {
        var (executor, registry, _) = Create();
        Register(registry, "web_browse", async r =>
        {
            var url = Arg(r, "url");
            await Task.Delay(url == "a" ? 120 : 10);
            return Ok(url);
        });

        var result = await executor.ExecuteAsync(Wisp(
            Browse("a", "g"), Browse("b", "g"), Browse("c", "g")), "wisp-p", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess);
        CollectionAssert.AreEqual(new[] { "a", "b", "c" }, result.StepResults.Select(s => s.StepId).ToArray());
        CollectionAssert.AreEqual(new[] { 0, 1, 2 }, result.StepResults.Select(s => s.StepIndex).ToArray());
        CollectionAssert.AreEqual(new[] { "a", "b", "c" }, result.StepResults.Select(s => s.Content).ToArray());
    }

    [TestMethod]
    public async Task ParallelMaxConcurrency_BoundsMembersInFlight()
    {
        var (executor, registry, _) = Create(new WispOptions { ParallelMaxConcurrency = 2 });
        var tracker = new InFlight();
        var browse = Register(registry, "web_browse", async _ =>
        {
            using var __ = tracker.Enter();
            await Task.Delay(30);
            return Ok("x");
        });

        var result = await executor.ExecuteAsync(Wisp(
            Browse("a", "g"), Browse("b", "g"), Browse("c", "g"), Browse("d", "g"), Browse("e", "g")),
            "wisp-p", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(5, browse.Calls.Count);
        Assert.AreEqual(2, tracker.Max, $"max in flight was {tracker.Max}");
    }

    [TestMethod]
    public async Task AMemberWhoseWhenIsFalse_IsSkipped_AndItsSiblingsRun()
    {
        var (executor, registry, _) = Create();
        var browse = Register(registry, "web_browse", r => Ok(Arg(r, "url")));

        var result = await executor.ExecuteAsync(Wisp(
            Browse("a", "g"),
            Browse("b", "g") with { When = Json("""{ "eq": [1, 2] }""") },
            Browse("c", "g")), "wisp-p", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(2, browse.Calls.Count);
        Assert.AreEqual(WispCondition.SkippedByWhen, result.StepResults[1].SkipReason);
        StringAssert.Contains(Format(result), "Skipped by 'when'");
    }

    [TestMethod]
    public async Task AFailedMember_LetsItsSiblingsFinish_AndFailsTheWisp()
    {
        var (executor, registry, _) = Create();
        var browse = Register(registry, "web_browse", async r =>
        {
            var url = Arg(r, "url");
            // b fails last, d fails first: b is still the one reported, being first in the group.
            await Task.Delay(url switch { "b" => 100, "d" => 5, _ => 40 });
            return url is "b" or "d" ? Fail($"{url} broke") : Ok(url);
        });

        var result = await executor.ExecuteAsync(Wisp(
            Browse("a", "g"), Browse("b", "g"), Browse("c", "g"), Browse("d", "g"),
            Browse("after")), "wisp-p", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(4, browse.Calls.Count, "the step after the group did not run");
        Assert.AreEqual(4, result.StepResults.Count);
        Assert.IsTrue(result.StepResults[0].IsSuccess);
        Assert.IsTrue(result.StepResults[2].IsSuccess, "a member after the failed one still ran");

        var text = Format(result);
        StringAssert.Contains(text, "Steps completed before the failure: a, c; failed at: b");
        StringAssert.Contains(text, "Step d also FAILED in parallel group 'g'");
        StringAssert.Contains(text, "b broke");
    }

    [TestMethod]
    public async Task SequentialFailure_ReportIsUnchanged()
    {
        var (executor, registry, _) = Create();
        Register(registry, "web_browse", r => Arg(r, "url") == "b" ? Fail("b broke") : Ok("x"));

        var result = await executor.ExecuteAsync(Wisp(Browse("a"), Browse("b"), Browse("c")), "wisp-p", CancellationToken.None);

        var text = Format(result);
        StringAssert.Contains(text, "Steps completed before the failure: a; failed at: b");
        Assert.IsFalse(text.Contains("also FAILED"));
    }

    [TestMethod]
    public async Task SkipTo_TheFirstMember_ResumesAtTheGroup()
    {
        var (executor, registry, _) = Create();
        var browse = Register(registry, "web_browse", r => Arg(r, "url") == "first" ? Fail("no") : Ok("x"));

        var result = await executor.ExecuteAsync(Wisp(
            Browse("first") with { OnFailure = new OnFailureAction { Action = "skip_to", SkipTo = "a" } },
            Browse("passed"),
            Browse("a", "g"), Browse("b", "g")), "wisp-p", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        Assert.AreEqual(WispCondition.SkippedByOnFailure, result.StepResults[1].SkipReason);
        Assert.IsTrue(result.StepResults[2] is { IsSuccess: true, WasSkipped: false });
        Assert.IsTrue(result.StepResults[3] is { IsSuccess: true, WasSkipped: false });
        Assert.AreEqual(3, browse.Calls.Count);
    }

    [TestMethod]
    public async Task SkipTo_PastAGroup_SkipsEveryMember()
    {
        var (executor, registry, _) = Create();
        var browse = Register(registry, "web_browse", r => Arg(r, "url") == "first" ? Fail("no") : Ok("x"));

        var result = await executor.ExecuteAsync(Wisp(
            Browse("first") with { OnFailure = new OnFailureAction { Action = "skip_to", SkipTo = "z" } },
            Browse("a", "g"), Browse("b", "g"), Browse("z")), "wisp-p", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(WispCondition.SkippedByOnFailure, result.StepResults[1].SkipReason);
        Assert.AreEqual(WispCondition.SkippedByOnFailure, result.StepResults[2].SkipReason);
        Assert.AreEqual(2, browse.Calls.Count, "first and z");
    }

    [TestMethod]
    public async Task ASetMember_RunsBesideADirectMember()
    {
        var (executor, registry, _) = Create();
        Register(registry, "web_browse", _ => Ok("""{"n":3}"""));

        var result = await executor.ExecuteAsync(Wisp(
            Browse("pre"),
            Browse("a", "g"),
            new WispStep { Id = "s", Mode = StepMode.Set, Parallel = "g", Value = Json("\"{{steps.pre.result.n}}\"") },
            new WispStep { Id = "sum", Mode = StepMode.Set, Value = Json("\"{{steps.a.result.n}}/{{steps.s.result}}\"") }),
            "wisp-p", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        StringAssert.Contains(result.StepResults[3].Content, "3/3");
    }

    // ── Refused before any step runs ─────────────────────────────────────────

    private static IEnumerable<object[]> Refusals()
    {
        yield return ["group of one", new[] { Browse("a", "g"), Browse("b") }, "has only step 'a'"];
        yield return ["blank name", new[] { Browse("a", " "), Browse("b", " ") }, "blank 'parallel'"];
        yield return ["not consecutive", new[] { Browse("a", "g"), Browse("b", "g"), Browse("c"), Browse("d", "g"), Browse("e", "g") },
            "aren't next to each other"];
        yield return ["template", new[] { Browse("a", "g"), Browse("b", "g", url: "{{steps.a.result}}") },
            "Step 'b' reads step 'a', which runs at the same time in parallel group 'g'"];
        yield return ["when", new[] { Browse("a", "g"), Browse("b", "g") with { When = Json("""{ "eq": ["{{steps.a.result}}", "x"] }""") } },
            "Step 'b' reads step 'a'"];
        yield return ["ran", new[] { Browse("a", "g"), Browse("b", "g") with { When = Json("""{ "not": { "ran": "A" } }""") } },
            "Step 'b' reads step 'a'"];
        yield return ["output_to", new[] { Browse("a", "g") with { OutputTo = "out/a.txt" },
                new WispStep { Id = "b", Mode = StepMode.Llm, Parallel = "g", Prompt = "Summarize", InputFrom = "out/a.txt" } },
            "Step 'b' reads step 'a'"];
        yield return ["for_each", new[] { Browse("src"), Browse("a", "g"),
                Browse("b", "g") with { ForEach = "{{steps.src.result.items}}", Params = Json("""{"url":"{{item}}"}""") } },
            "has 'for_each'"];
        yield return ["on_failure", new[] { Browse("a", "g") with { OnFailure = new OnFailureAction { Action = "skip_to", SkipTo = "c" } },
                Browse("b", "g"), Browse("c") }, "has 'on_failure'"];
        yield return ["shared output_to", new[] { Browse("a", "g") with { OutputTo = "data/today.json" },
                Browse("b", "g") with { OutputTo = "Data/Today.json " } },
            "Steps 'a' and 'b' in parallel group 'g' both have 'output_to'"];
        yield return ["shared save_as", new[] { Browse("a", "g") with { SaveAs = "shared/x/today" },
                Browse("b", "g") with { SaveAs = "SHARED/x/today" } },
            "Steps 'a' and 'b' in parallel group 'g' both have 'save_as'"];
        yield return ["skip_to a non-first member", new[] {
                Browse("x") with { OnFailure = new OnFailureAction { Action = "skip_to", SkipTo = "b" } },
                Browse("a", "g"), Browse("b", "g") },
            "Skip to 'a' to run the whole group"];
    }

    [TestMethod]
    [DynamicData(nameof(Refusals))]
    public async Task Refused_BeforeAnyCall(string name, WispStep[] steps, string expected)
    {
        var (executor, registry, _) = Create();
        var browse = Register(registry, "web_browse", _ => Ok("x"));

        var result = await executor.ExecuteAsync(new WispDefinition { Description = name, Steps = steps }, "wisp-p", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess, name);
        Assert.AreEqual(0, browse.Calls.Count, name);
        var error = result.StepResults.Single().Error!;
        Assert.AreEqual(FailureCategory.Structural, error.Category, name);
        StringAssert.Contains(error.Message, expected, name);
    }

    [TestMethod]
    public void TwoLlmMembers_AreAllowed_WhenTheWispListsInvokeAgent_OrHasAnA2AStep()
    {
        // #914: agent calls made by Llm members at the same time each wait for their own answer.
        var listed = new WispDefinition
        {
            Description = "d",
            Tools = ["Invoke_Agent"],
            Steps =
            [
                new WispStep { Id = "one", Mode = StepMode.Llm, Parallel = "g", Prompt = "p" },
                new WispStep { Id = "two", Mode = StepMode.Llm, Parallel = "g", Prompt = "p" }
            ]
        };
        var withA2A = listed with
        {
            Tools = null,
            Steps = [.. listed.Steps, new WispStep { Id = "ask", Mode = StepMode.Direct, Gateway = GatewayType.A2A, Agent = "x", Skill = "s", Message = "hi" }]
        };

        Assert.IsNull(WispParallel.Validate(listed, out _));
        Assert.IsNull(WispParallel.Validate(withA2A, out _));
    }

    [TestMethod]
    public void A2AMembers_AreAllowed()
    {
        var definition = new WispDefinition
        {
            Description = "d",
            Steps =
            [
                new WispStep { Id = "a", Mode = StepMode.Direct, Gateway = GatewayType.A2A, Parallel = "g", Agent = "x", Skill = "s", Message = "hi" },
                new WispStep { Id = "b", Mode = StepMode.Direct, Gateway = GatewayType.A2A, Parallel = "g", Agent = "x", Skill = "s", Message = "hi" }
            ]
        };

        Assert.IsNull(WispParallel.Validate(definition, out _));
    }

    [TestMethod]
    public async Task A2AMembers_CallTheirAgentsAtTheSameTime_AndTheNextStepReadsBoth()
    {
        var (executor, registry, _) = Create();
        var arrived = 0;
        var allArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inline = new ConcurrentBag<bool>();
        var invoke = Register(registry, "invoke_agent", async r =>
        {
            inline.Add(A2AInlineResultContext.IsActive);
            if (Interlocked.Increment(ref arrived) == 2)
                allArrived.TrySetResult();
            // Each call waits until the other has been made: both finish only if they overlapped.
            await allArrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return Ok($"{Arg(r, "agent_name")} says {Arg(r, "message")}");
        });
        Register(registry, "web_browse", r => Ok($"page-{Arg(r, "url")}"));

        var result = await executor.ExecuteAsync(Wisp(
            new WispStep { Id = "ask1", Mode = StepMode.Direct, Gateway = GatewayType.A2A, Parallel = "g", Agent = "analyst", Skill = "s", Message = "one" },
            new WispStep { Id = "ask2", Mode = StepMode.Direct, Gateway = GatewayType.A2A, Parallel = "g", Agent = "critic", Skill = "s", Message = "two" },
            Browse("page", "g"),
            new WispStep { Id = "both", Mode = StepMode.Set, Value = Json("\"{{steps.ask1.result}} / {{steps.ask2.result}} / {{steps.page.result}}\"") }),
            "wisp-p", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        Assert.AreEqual(2, invoke.Calls.Count);
        Assert.IsTrue(inline.All(active => active), "each member's call waits for the agent's answer");
        StringAssert.Contains(result.StepResults[3].Content, "analyst says one / critic says two / page-page");
    }

    [TestMethod]
    public void OneLlmMember_BesideADirectMember_IsAllowed_WithAnA2AStepLater()
    {
        var definition = new WispDefinition
        {
            Description = "d",
            Steps =
            [
                Browse("a", "g"),
                new WispStep { Id = "one", Mode = StepMode.Llm, Parallel = "g", Prompt = "p" },
                new WispStep { Id = "ask", Mode = StepMode.Direct, Gateway = GatewayType.A2A, Agent = "x", Message = "hi" }
            ]
        };

        Assert.IsNull(WispParallel.Validate(definition, out _));
    }

    // ── Abort ────────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task CancelledInsideAGroup_ReturnsAResult_EvenWhenA2ACancellationThrows()
    {
        using var cts = new CancellationTokenSource();
        var canceller = new ThrowingA2ACanceller();
        var registry = new FakeToolRegistry();
        var executor = new WispExecutor(registry, new ConcurrentWorkingMemory(), agentLoopRunner: null!,
            new WispOptions { ParallelMaxConcurrency = 1 }, NullLogger<WispExecutor>.Instance, a2aCanceller: canceller);
        Register(registry, "web_browse", r =>
        {
            A2ADispatchScope.Record("t1"); // as if this member had dispatched an agent task
            cts.Cancel(); // the wisp is cancelled while the first member runs
            return Ok("x");
        });

        var result = await executor.ExecuteAsync(Wisp(Browse("a", "g"), Browse("b", "g"), Browse("after")),
            "wisp-p", cts.Token);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(2, result.StepResults.Count, "the step after the group did not run");
        Assert.AreEqual("Step was cancelled", result.StepResults[1].Error!.Message, "b never started");
        Assert.AreEqual(1, canceller.Calls, "the remote tasks were still asked to cancel");
        Assert.IsFalse(canceller.SawCancelledToken, "cancellation ran on its own token, not the wisp's");
    }

    [TestMethod]
    public async Task FailedStep_IsTheStepTheWispAbortedAt_NotAFailureOnFailureHandled()
    {
        var (executor, registry, _) = Create();
        Register(registry, "web_browse", r => Arg(r, "url") is "first" or "last" ? Fail($"{Arg(r, "url")} broke") : Ok("x"));

        var result = await executor.ExecuteAsync(Wisp(
            Browse("first") with { OnFailure = new OnFailureAction { Action = "skip_to", SkipTo = "last" } },
            Browse("skipped"),
            Browse("last")), "wisp-p", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual("last", result.FailedStep!.StepId);
        StringAssert.Contains(Format(result), "last broke");
        StringAssert.Contains(Format(result), "Failed at the first step run (last)");
    }

    [TestMethod]
    public void Groups_AreRunsOfConsecutiveSteps_ComparedWithoutCase()
    {
        var groups = WispParallel.Groups(new WispDefinition
        {
            Description = "d",
            Steps = [Browse("x"), Browse("a", "G"), Browse("b", "g "), Browse("c", "h"), Browse("d", "h"), Browse("y")]
        });

        Assert.AreEqual(2, groups.Count);
        Assert.AreEqual((1, 2), (groups[0].Start, groups[0].Count));
        Assert.AreEqual((3, 2), (groups[1].Start, groups[1].Count));
    }

    // ── LLM members ──────────────────────────────────────────────────────────

    [TestMethod]
    public async Task LlmMembers_RunUnderTheirOwnSessions_AndSeeOnlyStepsBeforeTheGroup()
    {
        var model = new RecordingChatClient();
        var executor = CreateWithLlm(model, out var registry);
        Register(registry, "web_browse", r => Ok($"page-{Arg(r, "url")}"));

        var result = await executor.ExecuteAsync(Wisp(
            Browse("pre"),
            new WispStep { Id = "one", Mode = StepMode.Llm, Parallel = "think", Prompt = "First view" },
            new WispStep { Id = "two", Mode = StepMode.Llm, Parallel = "think", Prompt = "Second view" },
            new WispStep { Id = "after", Mode = StepMode.Set, Value = Json("\"{{steps.one.result}}|{{steps.two.result}}\"") }),
            "wisp-llm", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        Assert.AreEqual(2, model.MaxInFlight, "the two loops ran at the same time");
        CollectionAssert.AreEquivalent(new[] { "wisp-llm/one", "wisp-llm/two" }, model.Sessions.Keys.ToArray());
        foreach (var prompt in model.Sessions.Values)
        {
            StringAssert.Contains(prompt, "page-pre");
            Assert.IsFalse(prompt.Contains("Step: one") || prompt.Contains("Step: two"), prompt);
        }
    }

    [TestMethod]
    public async Task TwoLlmMembers_BothRun_WhenTheWispGivesThemInvokeAgent()
    {
        var model = new RecordingChatClient();
        var executor = CreateWithLlm(model, out var registry);
        Register(registry, "invoke_agent", _ => Ok("agent answer"));

        var result = await executor.ExecuteAsync(new WispDefinition
        {
            Description = "llm members with invoke_agent",
            Tools = ["invoke_agent"],
            Steps =
            [
                new WispStep { Id = "one", Mode = StepMode.Llm, Parallel = "think", Prompt = "First view" },
                new WispStep { Id = "two", Mode = StepMode.Llm, Parallel = "think", Prompt = "Second view" }
            ]
        }, "wisp-llm", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        Assert.AreEqual(2, model.MaxInFlight, "the two loops ran at the same time");
        CollectionAssert.AreEquivalent(new[] { "wisp-llm/one", "wisp-llm/two" }, model.Sessions.Keys.ToArray());
    }

    [TestMethod]
    public async Task ASequentialLlmStep_KeepsTheWispId()
    {
        var model = new RecordingChatClient();
        var executor = CreateWithLlm(model, out _);

        var result = await executor.ExecuteAsync(new WispDefinition
        {
            Description = "d",
            Steps = [new WispStep { Id = "one", Mode = StepMode.Llm, Prompt = "Go" }]
        }, "wisp-seq", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess);
        CollectionAssert.AreEqual(new[] { "wisp-seq" }, model.Sessions.Keys.ToArray());
    }

    // ── Serialization and hashes ─────────────────────────────────────────────

    [TestMethod]
    public void Parallel_IsLeftOutOfJson_WhenUnset_AndParsedWhenSet()
    {
        Assert.IsFalse(JsonSerializer.Serialize(Browse("a")).Contains("parallel"));
        StringAssert.Contains(JsonSerializer.Serialize(Browse("a", "g")), "\"parallel\":\"g\"");

        var parsed = SpawnWispsExecutor.ParseDefinition(
            """{"description":"d","steps":[{"id":"a","mode":"Set","value":1,"parallel":"g"},{"id":"b","mode":"Set","value":2,"parallel":"g"}]}""",
            out _);
        Assert.AreEqual("g", parsed!.Steps[1].Parallel);
    }

    [TestMethod]
    public void ShapeHash_ChangesWithAGroup()
    {
        var sequential = new WispDefinition { Description = "d", Steps = [Browse("a"), Browse("b")] };
        var grouped = new WispDefinition { Description = "d", Steps = [Browse("a", "g"), Browse("b", "g")] };
        var renamed = new WispDefinition { Description = "d", Steps = [Browse("a", "h"), Browse("b", "h")] };

        Assert.AreNotEqual(SpawnWispsExecutor.ComputeShapeHash(sequential), SpawnWispsExecutor.ComputeShapeHash(grouped));
        Assert.AreNotEqual(SpawnWispsExecutor.ComputeShapeHash(grouped), SpawnWispsExecutor.ComputeShapeHash(renamed));
    }

    [TestMethod]
    public void ShapeHash_IgnoresTheCaseOfTheGroupName_AsGroupingDoes()
    {
        var lower = new WispDefinition { Description = "d", Steps = [Browse("a", "gather"), Browse("b", "gather")] };
        var mixed = new WispDefinition { Description = "d", Steps = [Browse("a", "Gather"), Browse("b", "GATHER ")] };

        Assert.AreEqual(SpawnWispsExecutor.ComputeShapeHash(lower), SpawnWispsExecutor.ComputeShapeHash(mixed));
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static string Format(WispExecutionResult result) => SpawnWispsExecutor.FormatBatchResult(new WispBatchResult
    {
        BatchId = "b",
        TotalDuration = result.Duration,
        Results = [result]
    });

    private static (WispExecutor Executor, FakeToolRegistry Registry, ConcurrentWorkingMemory Memory) Create(
        WispOptions? options = null)
    {
        var registry = new FakeToolRegistry();
        var memory = new ConcurrentWorkingMemory();
        var executor = new WispExecutor(registry, memory, agentLoopRunner: null!, options ?? new WispOptions(),
            NullLogger<WispExecutor>.Instance);
        return (executor, registry, memory);
    }

    private static DelegateToolExecutor Register(
        FakeToolRegistry registry, string name, Func<ToolInvokeRequest, ToolInvokeResponse> respond) =>
        Register(registry, name, r => Task.FromResult(respond(r)));

    private static DelegateToolExecutor Register(
        FakeToolRegistry registry, string name, Func<ToolInvokeRequest, Task<ToolInvokeResponse>> respond)
    {
        var executor = new DelegateToolExecutor(respond);
        registry.Register(new ToolRegistration { Name = name, Description = name, Source = "test" }, executor);
        return executor;
    }

    private static ToolInvokeResponse Ok(string content) =>
        new() { ToolCallId = "c", ToolName = "t", Content = content };

    private static ToolInvokeResponse Fail(string error) =>
        new() { ToolCallId = "c", ToolName = "t", Content = error, IsError = true };

    private static string Arg(ToolInvokeRequest request, string name) =>
        JsonDocument.Parse(request.Arguments!).RootElement.GetProperty(name).GetString()!;

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static WispStep Browse(string id, string? parallel = null, string? url = null) => new()
    {
        Id = id, Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_browse", Parallel = parallel,
        Params = Json(JsonSerializer.Serialize(new { url = url ?? id }))
    };

    private static WispDefinition Wisp(params WispStep[] steps) => new() { Description = "parallel test", Steps = steps };

    /// <summary>Throws as a canceller does when its token is cancelled, and records what it was given.</summary>
    private sealed class ThrowingA2ACanceller : ISessionA2ACanceller
    {
        public int Calls;
        public bool SawCancelledToken;

        public Task<int> CancelForSessionAsync(string sessionId, string reason, CancellationToken ct) =>
            throw new AssertFailedException("a wisp cancels by task id, not by session");

        public Task<int> CancelTasksAsync(IReadOnlyCollection<string> taskIds, string reason, CancellationToken ct)
        {
            Calls++;
            SawCancelledToken |= ct.IsCancellationRequested;
            throw new OperationCanceledException(ct);
        }
    }

    /// <summary>Counts how many callers are inside at once.</summary>
    private sealed class InFlight
    {
        private int _now;
        private int _max;

        public int Max => Volatile.Read(ref _max);

        public IDisposable Enter()
        {
            var now = Interlocked.Increment(ref _now);
            int seen;
            while (now > (seen = Volatile.Read(ref _max)) && Interlocked.CompareExchange(ref _max, now, seen) != seen) { }
            return new Exit(this);
        }

        private sealed class Exit(InFlight owner) : IDisposable
        {
            public void Dispose() => Interlocked.Decrement(ref owner._now);
        }
    }

    // An executor with a real AgentLoopRunner over a scripted model, as in WispLlmStepFetchRegistryTests.
    private static WispExecutor CreateWithLlm(IChatClient model, out FakeToolRegistry registry)
    {
        registry = new FakeToolRegistry();
        var memory = new ConcurrentWorkingMemory();
        var profileOpts = Options.Create(new AgentProfileOptions
        {
            BasePath = Path.Combine(Path.GetTempPath(), "rockbot-wisp-parallel-" + Guid.NewGuid().ToString("N"))
        });
        Directory.CreateDirectory(profileOpts.Value.BasePath);
        var clock = new AgentClock(new ConfigurationBuilder().Build(), profileOpts, NullLogger<AgentClock>.Instance);
        var runner = new AgentLoopRunner(
            new ChatClientLlm(model),
            memory,
            new ModelBehavior { UseTextBasedToolCalling = true },
            new StubFeedbackStore(),
            clock,
            Options.Create(new AgentHostOptions()),
            new StubSkillStore(),
            Array.Empty<IServiceSearchIndex>(),
            new StubConversationMemory(),
            NullLogger<AgentLoopRunner>.Instance);
        return new WispExecutor(registry, memory, runner, new WispOptions(), NullLogger<WispExecutor>.Instance);
    }

    /// <summary>Answers with text at once (after a pause), recording each loop's session and user prompt.</summary>
    private sealed class RecordingChatClient : IChatClient
    {
        private readonly InFlight _inFlight = new();

        public ConcurrentDictionary<string, string> Sessions { get; } = new();
        public int MaxInFlight => _inFlight.Max;

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            using var _ = _inFlight.Enter();
            var list = messages.ToList();
            var user = list.First(m => m.Role == ChatRole.User).Text;
            Sessions.TryAdd(ToolCallSessionContext.SessionId ?? "(none)", user);
            await Task.Delay(60, cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, $"view of {user.Split('\n')[0]}"));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ChatClientLlm(IChatClient client) : ILlmClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options, CancellationToken ct) =>
            client.GetResponseAsync(messages, options, ct);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ModelTier tier, ChatOptions? options, CancellationToken ct) =>
            client.GetResponseAsync(messages, options, ct);
    }

    private sealed class StubFeedbackStore : IFeedbackStore
    {
        public Task AppendAsync(FeedbackEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<FeedbackEntry>> GetBySessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<FeedbackEntry>>([]);
        public Task<IReadOnlyList<FeedbackEntry>> QueryRecentAsync(DateTimeOffset since, int maxResults, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<FeedbackEntry>>([]);
    }

    private sealed class StubConversationMemory : IConversationMemory
    {
        public Task AddTurnAsync(string sessionId, ConversationTurn turn, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<ConversationTurn>> GetTurnsAsync(string sessionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ConversationTurn>>([]);
        public Task ClearAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> ListSessionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }

    private sealed class StubSkillStore : ISkillStore
    {
        public Task SaveAsync(Skill skill) => Task.CompletedTask;
        public Task<Skill?> GetAsync(string name) => Task.FromResult<Skill?>(null);
        public Task<IReadOnlyList<Skill>> ListAsync() => Task.FromResult<IReadOnlyList<Skill>>([]);
        public Task DeleteAsync(string name) => Task.CompletedTask;
        public Task<IReadOnlyList<Skill>> SearchAsync(string query, int maxResults, CancellationToken cancellationToken = default, float[]? queryEmbedding = null) =>
            Task.FromResult<IReadOnlyList<Skill>>([]);
    }
}
