using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Host;
using RockBot.Messaging;
using RockBot.Tools;

namespace RockBot.A2A.Tests;

/// <summary>
/// <c>invoke_agent</c> under <see cref="A2AInlineResultContext"/> (#912): the call waits for the
/// task's outcome and returns it, and it is exempt from the one-pending-task-per-session guard.
/// A wisp runs its agent calls this way.
/// </summary>
[TestClass]
public class A2AInlineResultTests
{
    // A user session: without the inline path the result handler would start an LLM turn for it,
    // which these handlers (built with null dependencies) can't do.
    private const string Session = "session/user-1";
    private const string TargetAgent = "TargetAgent";

    private readonly InMemoryWorkingMemory _memory = new();
    private readonly A2ATaskTracker _tracker = new();
    private readonly TrackingPublisher _publisher = new();
    private readonly A2AOptions _options = new();
    private readonly AgentIdentity _agent = new("primary-agent");

    private InvokeAgentExecutor CreateExecutor(TimeSpan? timeoutUnit = null) =>
        new(_publisher, _tracker,
            new AgentDirectory(new A2AOptions { DirectoryPersistencePath = string.Empty }, NullLogger<AgentDirectory>.Instance),
            _options, _agent, NullHttpClientFactory.Instance,
            null!, // InputRequiredHandler: not used by queue transport
            NullLogger<InvokeAgentExecutor>.Instance)
        {
            TimeoutUnit = timeoutUnit ?? TimeSpan.FromMinutes(1)
        };

    private A2ALateReplyFolder CreateFolder() =>
        new(_publisher, _memory, _agent, _options, NullLogger<A2ALateReplyFolder>.Instance, resolver: null);

    private A2ATaskResultHandler CreateResultHandler() =>
        new(
            agentLoopRunner: null!,
            agentContextBuilder: null!,
            llmClient: null!,
            publisher: _publisher,
            agent: _agent,
            workingMemory: _memory,
            memoryTools: null!,
            skillStore: null!,
            toolRegistry: null!,
            rulesTools: null!,
            toolGuideTools: null!,
            conversationMemory: null!,
            tracker: _tracker,
            modelBehavior: null!,
            agentNameHolder: new AgentNameHolder(),
            inputRequiredHandler: null!,
            a2aOptions: _options,
            clientCapabilityStore: new SessionClientCapabilityStore(),
            originStore: new SessionOriginStore(),
            lateReplyFolder: CreateFolder(),
            logger: NullLogger<A2ATaskResultHandler>.Instance);

    private A2ATaskErrorHandler CreateErrorHandler() =>
        new(
            agentLoopRunner: null!,
            agentContextBuilder: null!,
            llmClient: null!,
            publisher: _publisher,
            agent: _agent,
            workingMemory: _memory,
            memoryTools: null!,
            skillStore: null!,
            toolRegistry: null!,
            rulesTools: null!,
            toolGuideTools: null!,
            conversationMemory: null!,
            tracker: _tracker,
            agentNameHolder: new AgentNameHolder(),
            clientCapabilityStore: new SessionClientCapabilityStore(),
            originStore: new SessionOriginStore(),
            lateReplyFolder: CreateFolder(),
            logger: NullLogger<A2ATaskErrorHandler>.Instance);

    private static ToolInvokeRequest Request(string extraArgs = "") =>
        new()
        {
            ToolCallId = "tc-1",
            ToolName = "invoke_agent",
            Arguments = $$"""{ "agent_name": "{{TargetAgent}}", "skill": "chat", "message": "Hello."{{extraArgs}} }""",
            SessionId = Session
        };

    /// <summary>Starts an inline call. Queue transport publishes synchronously, so the task is
    /// tracked and the call is waiting for its outcome by the time this returns.</summary>
    private Task<ToolInvokeResponse> StartInline(
        CancellationToken ct = default, string extraArgs = "", TimeSpan? timeoutUnit = null)
    {
        using var inline = A2AInlineResultContext.Begin();
        return CreateExecutor(timeoutUnit).ExecuteAsync(Request(extraArgs), ct);
    }

    private static MessageHandlerContext Context(MessageEnvelope envelope) =>
        new()
        {
            Envelope = envelope,
            Agent = new AgentIdentity("primary-agent"),
            Services = null!,
            CancellationToken = default
        };

    private Task DeliverResultAsync(string taskId, AgentTaskState state, params AgentMessagePart[] parts)
    {
        var result = new AgentTaskResult
        {
            TaskId = taskId,
            State = state,
            Message = new AgentMessage { Role = "agent", Parts = parts }
        };
        return CreateResultHandler().HandleAsync(result, Context(TestEnvelopeHelper.CreateEnvelope(result, correlationId: taskId)));
    }

    private static AgentMessagePart Text(string text) => new() { Kind = "text", Text = text };

    [TestMethod]
    public async Task InlineCall_WaitsForTheResult_AndReturnsTheAgentsText()
    {
        var call = StartInline();
        var pending = _tracker.ListActive().Single();
        Assert.IsTrue(pending.Inline);
        Assert.IsFalse(call.IsCompleted, "the call waits for the agent's answer");

        await DeliverResultAsync(pending.TaskId, AgentTaskState.Completed, Text("[]"));
        var response = await call;

        Assert.IsFalse(response.IsError);
        Assert.AreEqual("[]", response.Content);
        Assert.AreEqual(0, _tracker.ListActive().Count);
        Assert.AreEqual(0, _memory.Writes.Count, "the caller has the result: nothing is stored for a later read");
        Assert.AreEqual(1, _publisher.Published.Count, "only the task request: no later turn, no fold-back");
    }

    [TestMethod]
    public async Task InlineCall_ReturnsTheDataPartWithTheText()
    {
        var call = StartInline();
        var taskId = _tracker.ListActive().Single().TaskId;

        await DeliverResultAsync(taskId, AgentTaskState.Completed, Text("Two mentions."),
            new AgentMessagePart { Kind = "data", Data = """{"count":2}""", MimeType = "application/json" });
        var response = await call;

        Assert.IsFalse(response.IsError);
        StringAssert.StartsWith(response.Content, "Two mentions.");
        StringAssert.Contains(response.Content, "Structured data (application/json):");
        StringAssert.Contains(response.Content, """{"count":2}""");
    }

    [TestMethod]
    public async Task InlineCall_AgentReportsFailure_IsAnErrorNamingTheAgent()
    {
        var call = StartInline();
        var taskId = _tracker.ListActive().Single().TaskId;

        await DeliverResultAsync(taskId, AgentTaskState.Failed, Text("provider is down"));
        var response = await call;

        Assert.IsTrue(response.IsError);
        StringAssert.Contains(response.Content, $"Agent '{TargetAgent}' reported that the task failed: provider is down");
    }

    [TestMethod]
    public async Task InlineCall_AgentTaskError_IsAnErrorWithTheCode()
    {
        var call = StartInline();
        var taskId = _tracker.ListActive().Single().TaskId;

        var error = new AgentTaskError { TaskId = taskId, Code = AgentTaskError.Codes.SkillNotSupported, Message = "no such skill" };
        await CreateErrorHandler().HandleAsync(error, Context(TestEnvelopeHelper.CreateEnvelope(error, correlationId: taskId)));
        var response = await call;

        Assert.IsTrue(response.IsError);
        StringAssert.Contains(response.Content, $"Agent '{TargetAgent}' returned an error [skill_not_supported]: no such skill");
        Assert.AreEqual(1, _publisher.Published.Count, "no error turn, no fold-back");
    }

    [TestMethod]
    public async Task InlineCall_CancelledByRockBot_SaysSo_AndDoesNotBlameTheAgent()
    {
        var call = StartInline();
        var taskId = _tracker.ListActive().Single().TaskId;

        var canceller = new A2ATaskCanceller(_tracker, _publisher, _options, _agent, NullLogger<A2ATaskCanceller>.Instance);
        await canceller.CancelTasksAsync([taskId], "wisp w aborted at step 'bluesky'", CancellationToken.None);
        var response = await call;

        Assert.IsTrue(response.IsError);
        StringAssert.Contains(response.Content, $"RockBot cancelled this call to agent '{TargetAgent}'");
        StringAssert.Contains(response.Content, "wisp w aborted at step 'bluesky'");
        StringAssert.Contains(response.Content, "not a failure of the agent");
    }

    [TestMethod]
    public async Task InlineCall_NoAnswerWithinTheTimeout_SaysRockBotStoppedWaiting_AndUntracksTheTask()
    {
        // A one-minute timeout, with the minute shortened to 50 ms.
        var response = await StartInline(extraArgs: """, "timeout_minutes": 1""",
            timeoutUnit: TimeSpan.FromMilliseconds(50));

        Assert.IsTrue(response.IsError);
        StringAssert.Contains(response.Content, $"No answer from agent '{TargetAgent}'");
        StringAssert.Contains(response.Content, "RockBot stopped waiting");
        Assert.AreEqual(0, _tracker.ListActive().Count, "a timed-out task must not stay tracked");
    }

    [TestMethod]
    public async Task InlineCall_CallerCancelled_CancelsTheTask()
    {
        using var cts = new CancellationTokenSource();
        var call = StartInline(cts.Token);
        var taskId = _tracker.ListActive().Single().TaskId;

        cts.Cancel();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => call);

        Assert.AreEqual(0, _tracker.ListActive().Count);
        var cancel = _publisher.Published.Single(p => p.Topic == $"{_options.CancelTopic}.{TargetAgent}");
        Assert.AreEqual(taskId, cancel.Envelope.CorrelationId);
    }

    [TestMethod]
    public async Task SecondCallInASession_IsRefused_WhenNeitherIsInline()
    {
        var executor = CreateExecutor();

        var first = await executor.ExecuteAsync(Request(), CancellationToken.None);
        var second = await executor.ExecuteAsync(Request(), CancellationToken.None);

        Assert.IsFalse(first.IsError);
        Assert.IsTrue(second.IsError);
        StringAssert.Contains(second.Content, "RockBot did not send this request");
        StringAssert.Contains(second.Content, "already in progress for this session");
        Assert.AreEqual(1, _tracker.ListActive().Count);
    }

    [TestMethod]
    public async Task InlineCalls_AreNotRefused_AndDoNotMakeOtherCallsRefuse()
    {
        // A wisp shares its session with the run that spawned it and with sibling wisps.
        var dispatched = await CreateExecutor().ExecuteAsync(Request(), CancellationToken.None);
        Assert.IsFalse(dispatched.IsError);

        var firstInline = StartInline();
        var secondInline = StartInline();
        Assert.AreEqual(3, _tracker.ListActive().Count, "neither inline call was refused");

        foreach (var pending in _tracker.ListActive().Where(t => t.Inline).ToList())
            await DeliverResultAsync(pending.TaskId, AgentTaskState.Completed, Text("ok"));
        Assert.AreEqual("ok", (await firstInline).Content);
        Assert.AreEqual("ok", (await secondInline).Content);

        // An inline task still pending doesn't hold the guard against a later-turn call.
        var stillWaiting = StartInline();
        _tracker.TryRemove(_tracker.ListActive().Single(t => !t.Inline).TaskId, out _);
        var afterwards = await CreateExecutor().ExecuteAsync(Request(), CancellationToken.None);
        Assert.IsFalse(afterwards.IsError);
        Assert.IsFalse(stillWaiting.IsCompleted);
    }

    [TestMethod]
    public async Task ConcurrentInlineCalls_InOneSession_EachGetItsOwnAnswer_WhateverOrderTheyArrive()
    {
        // #914: a wisp's for_each or parallel group has several calls in flight in one session.
        var calls = new List<(string TaskId, Task<ToolInvokeResponse> Call)>();
        for (var i = 0; i < 3; i++)
        {
            var before = _tracker.ListActive().Select(t => t.TaskId).ToHashSet();
            var call = StartInline();
            calls.Add((_tracker.ListActive().Single(t => !before.Contains(t.TaskId)).TaskId, call));
        }
        Assert.AreEqual(3, calls.Select(c => c.TaskId).Distinct().Count(), "each call has its own task id");

        // Answers arrive last-first.
        for (var i = calls.Count - 1; i >= 0; i--)
        {
            await DeliverResultAsync(calls[i].TaskId, AgentTaskState.Completed, Text($"answer {i}"));
            await calls[i].Call.WaitAsync(TimeSpan.FromSeconds(10));
            for (var j = 0; j < i; j++)
                Assert.IsFalse(calls[j].Call.IsCompleted, $"call {j} still waits after answer {i}");
        }

        for (var i = 0; i < calls.Count; i++)
            Assert.AreEqual($"answer {i}", (await calls[i].Call).Content);
        Assert.AreEqual(0, _tracker.ListActive().Count);
    }
}
