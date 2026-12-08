using System.Text.Json;
using RockBot.Tools;

namespace RockBot.Subagent.Tests;

[TestClass]
public class SubagentToolExecutorTests
{
    [TestMethod]
    public async Task ListSubagentsExecutor_NoActive_ReturnsNoActiveMessage()
    {
        var manager = new FakeSubagentManager([]);
        var executor = new ListSubagentsExecutor(manager);
        var request = new ToolInvokeRequest
        {
            ToolCallId = "call-1",
            ToolName = "list_subagents"
        };

        var response = await executor.ExecuteAsync(request, CancellationToken.None);

        Assert.IsFalse(response.IsError);
        Assert.AreEqual("No active subagents.", response.Content);
    }

    [TestMethod]
    public async Task ListSubagentsExecutor_WithActive_ReturnsEntries()
    {
        var entries = new List<SubagentEntry>
        {
            new()
            {
                RunId = "abc123",
                SubagentSessionId = "subagent-abc123",
                PrimarySessionId = "session-1",
                Description = "Test task",
                StartedAt = DateTimeOffset.UtcNow.AddSeconds(-30),
                CancellationTokenSource = new CancellationTokenSource(),
                Task = Task.CompletedTask
            }
        };
        var manager = new FakeSubagentManager(entries);
        var executor = new ListSubagentsExecutor(manager);
        var request = new ToolInvokeRequest
        {
            ToolCallId = "call-1",
            ToolName = "list_subagents"
        };

        var response = await executor.ExecuteAsync(request, CancellationToken.None);

        Assert.IsFalse(response.IsError);
        Assert.IsTrue(response.Content!.Contains("abc123"));
        Assert.IsTrue(response.Content.Contains("Test task"));
    }

    [TestMethod]
    public async Task CancelSubagentExecutor_MissingRunId_ReturnsError()
    {
        var manager = new FakeSubagentManager([]);
        var executor = new CancelSubagentExecutor(manager);
        var request = new ToolInvokeRequest
        {
            ToolCallId = "call-1",
            ToolName = "cancel_subagent",
            Arguments = "{}"
        };

        var response = await executor.ExecuteAsync(request, CancellationToken.None);

        Assert.IsTrue(response.IsError);
        Assert.IsTrue(response.Content!.Contains("run_id"));
    }

    [TestMethod]
    public async Task CancelSubagentExecutor_ValidRunId_ReturnsCancelledMessage()
    {
        var manager = new FakeSubagentManager([]) { CancelResult = true };
        var executor = new CancelSubagentExecutor(manager);
        var args = JsonSerializer.Serialize(new { run_id = "abc123" });
        var request = new ToolInvokeRequest
        {
            ToolCallId = "call-1",
            ToolName = "cancel_subagent",
            Arguments = args
        };

        var response = await executor.ExecuteAsync(request, CancellationToken.None);

        Assert.IsFalse(response.IsError);
        Assert.IsTrue(response.Content!.Contains("cancelled"));
    }

    [TestMethod]
    public async Task CancelSubagentExecutor_OldTaskIdArgument_StillCancels()
    {
        // #920: the argument was "task_id" before it became "run_id". Learned skills, memories and
        // model habit still send the old name, so it is accepted as an alias.
        var manager = new FakeSubagentManager([]) { CancelResult = true };
        var executor = new CancelSubagentExecutor(manager);
        var request = new ToolInvokeRequest
        {
            ToolCallId = "call-1",
            ToolName = "cancel_subagent",
            Arguments = JsonSerializer.Serialize(new { task_id = "abc123" })
        };

        var response = await executor.ExecuteAsync(request, CancellationToken.None);

        Assert.IsFalse(response.IsError);
        Assert.AreEqual("abc123", manager.LastCancelled);
    }

    [TestMethod]
    public async Task CancelSubagentExecutor_BothNames_PrefersRunId()
    {
        var manager = new FakeSubagentManager([]) { CancelResult = true };
        var executor = new CancelSubagentExecutor(manager);
        var request = new ToolInvokeRequest
        {
            ToolCallId = "call-1",
            ToolName = "cancel_subagent",
            Arguments = JsonSerializer.Serialize(new { run_id = "new1", task_id = "old1" })
        };

        await executor.ExecuteAsync(request, CancellationToken.None);

        Assert.AreEqual("new1", manager.LastCancelled);
    }

    [TestMethod]
    public async Task ListSubagentsExecutor_NamesEachEntryByRunId()
    {
        var manager = new FakeSubagentManager(
        [
            new()
            {
                RunId = "abc123",
                SubagentSessionId = "subagent-abc123",
                PrimarySessionId = "session-1",
                Description = "Test task",
                StartedAt = DateTimeOffset.UtcNow,
                CancellationTokenSource = new CancellationTokenSource(),
                Task = Task.CompletedTask
            }
        ]);

        var response = await new ListSubagentsExecutor(manager).ExecuteAsync(
            new ToolInvokeRequest { ToolCallId = "call-1", ToolName = "list_subagents" }, CancellationToken.None);

        StringAssert.Contains(response.Content, "run_id=abc123");
    }

    [TestMethod]
    public async Task CancelSubagentExecutor_UnknownRunId_ReturnsNotFoundMessage()
    {
        var manager = new FakeSubagentManager([]) { CancelResult = false };
        var executor = new CancelSubagentExecutor(manager);
        var args = JsonSerializer.Serialize(new { run_id = "unknown" });
        var request = new ToolInvokeRequest
        {
            ToolCallId = "call-1",
            ToolName = "cancel_subagent",
            Arguments = args
        };

        var response = await executor.ExecuteAsync(request, CancellationToken.None);

        Assert.IsFalse(response.IsError);
        Assert.IsTrue(response.Content!.Contains("No active subagent"));
    }

    [TestMethod]
    public async Task SpawnSubagentExecutor_MissingDescription_ReturnsError()
    {
        var manager = new FakeSubagentManager([]);
        var executor = new SpawnSubagentExecutor(manager);
        var request = new ToolInvokeRequest
        {
            ToolCallId = "call-1",
            ToolName = "spawn_subagent",
            Arguments = "{}",
            SessionId = "session-1"
        };

        var response = await executor.ExecuteAsync(request, CancellationToken.None);

        Assert.IsTrue(response.IsError);
        Assert.IsTrue(response.Content!.Contains("description"));
    }

    [TestMethod]
    public async Task SpawnSubagentExecutor_ValidDescription_ReturnsRunId()
    {
        var manager = new FakeSubagentManager([]) { SpawnResult = "task123" };
        var executor = new SpawnSubagentExecutor(manager);
        var args = JsonSerializer.Serialize(new { description = "Do something" });
        var request = new ToolInvokeRequest
        {
            ToolCallId = "call-1",
            ToolName = "spawn_subagent",
            Arguments = args,
            SessionId = "session-1"
        };

        var response = await executor.ExecuteAsync(request, CancellationToken.None);

        Assert.IsFalse(response.IsError);
        StringAssert.Contains(response.Content, "run_id: task123");
    }

    [TestMethod]
    public async Task SpawnSubagentExecutor_ManagerReturnsError_PropagatesError()
    {
        var manager = new FakeSubagentManager([]) { SpawnResult = "Error: limit reached" };
        var executor = new SpawnSubagentExecutor(manager);
        var args = JsonSerializer.Serialize(new { description = "Do something" });
        var request = new ToolInvokeRequest
        {
            ToolCallId = "call-1",
            ToolName = "spawn_subagent",
            Arguments = args,
            SessionId = "session-1"
        };

        var response = await executor.ExecuteAsync(request, CancellationToken.None);

        Assert.IsTrue(response.IsError);
        Assert.IsTrue(response.Content!.StartsWith("Error:"));
    }

    [TestMethod]
    public async Task SpawnSubagentExecutor_WithMaxIterations_PassesToManager()
    {
        var manager = new FakeSubagentManager([]) { SpawnResult = "task456" };
        var executor = new SpawnSubagentExecutor(manager);
        var args = JsonSerializer.Serialize(new { description = "Heavy task", max_iterations = 50 });
        var request = new ToolInvokeRequest
        {
            ToolCallId = "call-1",
            ToolName = "spawn_subagent",
            Arguments = args,
            SessionId = "session-1"
        };

        var response = await executor.ExecuteAsync(request, CancellationToken.None);

        Assert.IsFalse(response.IsError);
        Assert.AreEqual(50, manager.LastMaxIterations);
    }

    [TestMethod]
    public async Task SpawnSubagentExecutor_ConsolidateFalse_InUserSession_IsHonored()
    {
        var manager = new FakeSubagentManager([]);
        var executor = new SpawnSubagentExecutor(manager);
        var request = new ToolInvokeRequest
        {
            ToolCallId = "call-1",
            ToolName = "spawn_subagent",
            Arguments = JsonSerializer.Serialize(new { description = "Slice", consolidate = false }),
            SessionId = "session/blazor-session"
        };

        await executor.ExecuteAsync(request, CancellationToken.None);

        Assert.IsFalse(manager.LastConsolidate);
    }

    [TestMethod]
    public async Task SpawnSubagentExecutor_ConsolidateFalse_InScheduledTaskSession_IsForcedTrue()
    {
        // A scheduled briefing spawned three slices with consolidate=false and delivered two
        // separate full briefings. No user in a patrol session asked for results one at a time.
        var manager = new FakeSubagentManager([]);
        var executor = new SpawnSubagentExecutor(manager);
        var request = new ToolInvokeRequest
        {
            ToolCallId = "call-1",
            ToolName = "spawn_subagent",
            Arguments = JsonSerializer.Serialize(new { description = "Slice", consolidate = false }),
            SessionId = "patrol/daily-operational-brief"
        };

        await executor.ExecuteAsync(request, CancellationToken.None);

        Assert.IsTrue(manager.LastConsolidate);
    }

    [TestMethod]
    public async Task SpawnSubagentExecutor_PassesTheLoopsUserRequestToManager()
    {
        // #666: AgentLoopRunner.RunAsync sets the ambient request for its run; the spawn
        // records it so the synthesis turn is checked against what the user actually asked.
        var manager = new FakeSubagentManager([]) { SpawnResult = "task-orig" };
        var executor = new SpawnSubagentExecutor(manager);
        var request = new ToolInvokeRequest
        {
            ToolCallId = "call-1",
            ToolName = "spawn_subagent",
            Arguments = JsonSerializer.Serialize(new { description = "Rebuild the deck at approximately 30 slides" }),
            SessionId = "session-1"
        };

        using (RockBot.Host.OriginatingUserRequestContext.Set("figure out a way to update the doc"))
            await executor.ExecuteAsync(request, CancellationToken.None);

        Assert.AreEqual("figure out a way to update the doc", manager.LastOriginatingUserRequest);
    }

    [TestMethod]
    public async Task SpawnSubagentExecutor_OutsideALoop_PassesNullRequest()
    {
        var manager = new FakeSubagentManager([]) { SpawnResult = "task-none" };
        var executor = new SpawnSubagentExecutor(manager);
        var request = new ToolInvokeRequest
        {
            ToolCallId = "call-1",
            ToolName = "spawn_subagent",
            Arguments = JsonSerializer.Serialize(new { description = "Background task" }),
            SessionId = "session-1"
        };

        await executor.ExecuteAsync(request, CancellationToken.None);

        Assert.IsNull(manager.LastOriginatingUserRequest);
    }

    [TestMethod]
    public async Task SpawnSubagentExecutor_WithoutMaxIterations_PassesNullToManager()
    {
        var manager = new FakeSubagentManager([]) { SpawnResult = "task789" };
        var executor = new SpawnSubagentExecutor(manager);
        var args = JsonSerializer.Serialize(new { description = "Normal task" });
        var request = new ToolInvokeRequest
        {
            ToolCallId = "call-1",
            ToolName = "spawn_subagent",
            Arguments = args,
            SessionId = "session-1"
        };

        var response = await executor.ExecuteAsync(request, CancellationToken.None);

        Assert.IsFalse(response.IsError);
        Assert.IsNull(manager.LastMaxIterations);
    }

    [TestMethod]
    public async Task SpawnSubagentExecutor_InvalidJson_ReturnsError()
    {
        var manager = new FakeSubagentManager([]);
        var executor = new SpawnSubagentExecutor(manager);
        var request = new ToolInvokeRequest
        {
            ToolCallId = "call-1",
            ToolName = "spawn_subagent",
            Arguments = "not json",
            SessionId = "session-1"
        };

        var response = await executor.ExecuteAsync(request, CancellationToken.None);

        Assert.IsTrue(response.IsError);
        Assert.IsTrue(response.Content!.Contains("Invalid arguments JSON"));
    }

    /// <summary>
    /// Simple fake for testing executors without the full DI tree.
    /// </summary>
    private sealed class FakeSubagentManager(IReadOnlyList<SubagentEntry> activeEntries) : ISubagentManager
    {
        public string SpawnResult { get; set; } = "fake-task-id";
        public bool CancelResult { get; set; }
        public int? LastMaxIterations { get; private set; }
        public bool? LastConsolidate { get; private set; }

        public Task<string> SpawnAsync(string description, string? context, int? timeoutMinutes,
            string primarySessionId, CancellationToken ct,
            string? batchId = null, bool consolidate = true, int? maxIterations = null,
            string? originatingUserRequest = null,
            IReadOnlyList<SubagentInput>? inputs = null)
        {
            SpawnCount++;
            LastMaxIterations = maxIterations;
            LastConsolidate = consolidate;
            LastOriginatingUserRequest = originatingUserRequest;
            LastInputs = inputs;
            LastDescription = description;
            return Task.FromResult(SpawnResult);
        }

        public string? LastOriginatingUserRequest { get; private set; }
        public IReadOnlyList<SubagentInput>? LastInputs { get; private set; }
        public string? LastDescription { get; private set; }
        public int SpawnCount { get; private set; }

        public string? LastCancelled { get; private set; }

        public Task<bool> CancelAsync(string runId)
        {
            LastCancelled = runId;
            return Task.FromResult(CancelResult);
        }

        public IReadOnlyList<SubagentEntry> ListActive() => activeEntries;
    }
}
