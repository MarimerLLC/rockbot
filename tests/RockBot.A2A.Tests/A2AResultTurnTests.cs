using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Host;
using RockBot.Messaging;
using RockBot.UserProxy;

namespace RockBot.A2A.Tests;

/// <summary>
/// An A2A result, error or status change for a user session is told to the user only after the
/// session's turn in progress has replied. On 2026-12-06 a result that arrived while the turn
/// that dispatched the task was still running started a turn beside it; that turn saw the
/// user's request with no reply yet and dispatched the task a second time.
/// <para>
/// The agent loop isn't wired here (the context builder is null), so composing the reply fails:
/// that also shows the user still gets a reply when it does.
/// </para>
/// </summary>
[TestClass]
public class A2AResultTurnTests
{
    private const string TargetAgent = "SampleAgent";
    private const string TaskId = "task-1";
    private const string Session = "session/cli-test";
    private const string RawSession = "cli-test";
    private const string ReplyTopic = "user.response.primary-agent";

    private readonly InMemoryWorkingMemory _memory = new();
    private readonly A2ATaskTracker _tracker = new();
    private readonly TrackingPublisher _publisher = new();
    private readonly RecordingConversationMemory _conversation = new();
    private readonly HeldSerializer _serializer = new();
    private readonly A2AOptions _options = new();
    private readonly AgentIdentity _agent = new("primary-agent");

    [TestMethod]
    public async Task Result_WaitsForTheTurnInProgress_ThenReplies()
    {
        Track();
        var handler = ResultHandler();
        var result = Result("Echo: pr903 echo check");

        await handler.HandleAsync(result, Context(result));

        // The turn that dispatched the task still holds the slot: the result is kept, nothing said.
        Assert.IsFalse(handler.Delivery.IsCompleted);
        Assert.IsTrue(_memory.Writes.Any(w => w.Key == $"{Session}/a2a/{TargetAgent}/{TaskId}/result"),
            "the result is stored at once");
        Assert.AreEqual(0, _conversation.Turns(RawSession).Count, "no turn while the user's turn runs");
        Assert.AreEqual(0, Replies().Count);

        _serializer.Release();
        await handler.Delivery.WaitAsync(TimeSpan.FromSeconds(10));

        var turns = _conversation.Turns(RawSession);
        Assert.AreEqual(2, turns.Count, "the result turn, then the reply");
        Assert.AreEqual("user", turns[0].Role);
        StringAssert.Contains(turns[0].Content, $"completed task {TaskId}");
        Assert.AreEqual("assistant", turns[1].Role);

        var reply = Replies().Single();
        Assert.AreEqual(RawSession, reply.SessionId);
        Assert.IsTrue(reply.IsFinal);
        StringAssert.Contains(reply.Content, "Echo: pr903 echo check", "the result as received, when no reply could be composed");
        Assert.AreEqual(turns[1].Content, reply.Content);
    }

    [TestMethod]
    public async Task Error_WaitsForTheTurnInProgress_ThenReplies()
    {
        Track();
        var handler = ErrorHandler();
        var error = new AgentTaskError { TaskId = TaskId, Code = "agent_failed", Message = "the peer broke" };

        await handler.HandleAsync(error, Context(error));

        Assert.IsFalse(handler.Delivery.IsCompleted);
        Assert.AreEqual(0, _conversation.Turns(RawSession).Count);

        _serializer.Release();
        await handler.Delivery.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.AreEqual(2, _conversation.Turns(RawSession).Count);
        StringAssert.Contains(Replies().Single().Content, "the peer broke");
    }

    [TestMethod]
    public async Task Result_WithNoTurnInProgress_IsDeliveredAtOnce()
    {
        Track();
        _serializer.Release();
        var handler = ResultHandler();
        var result = Result("done");

        await handler.HandleAsync(result, Context(result));
        await handler.Delivery.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.AreEqual(1, Replies().Count);
    }

    [TestMethod]
    public void FallbackReply_CutsALongResult_AndNamesWhereTheRestIs()
    {
        var text = A2ATaskResultHandler.FallbackReply(TargetAgent, TaskId, new string('x', 10_000), "session/s/a2a/k/result");

        Assert.IsTrue(text.Length < 5_000);
        StringAssert.Contains(text, "10,000 chars in all");
        StringAssert.Contains(text, "session/s/a2a/k/result");
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private List<AgentReply> Replies() => _publisher.Published
        .Where(p => p.Topic == ReplyTopic)
        .Select(p => p.Envelope.GetPayload<AgentReply>()!)
        .ToList();

    private void Track() => _tracker.Track(new PendingA2ATask
    {
        TaskId = TaskId,
        TargetAgent = TargetAgent,
        Skill = "echo",
        PrimarySessionId = Session,
        StartedAt = DateTimeOffset.UtcNow,
        Cts = new CancellationTokenSource()
    });

    private static AgentTaskResult Result(string text) => new()
    {
        TaskId = TaskId,
        State = AgentTaskState.Completed,
        Message = new AgentMessage { Role = "agent", Parts = [new AgentMessagePart { Kind = "text", Text = text }] }
    };

    private MessageHandlerContext Context<T>(T payload) => new()
    {
        Envelope = TestEnvelopeHelper.CreateEnvelope(payload, correlationId: TaskId),
        Agent = _agent,
        Services = null!,
        CancellationToken = default
    };

    private A2ALateReplyFolder Folder() => new(
        _publisher, _memory, _agent, _options, NullLogger<A2ALateReplyFolder>.Instance, resolver: null);

    private A2ATaskResultHandler ResultHandler() => new(
        agentLoopRunner: null!, agentContextBuilder: null!, llmClient: null!,
        publisher: _publisher, agent: _agent, workingMemory: _memory,
        memoryTools: null!, skillStore: null!, toolRegistry: null!, rulesTools: null!, toolGuideTools: null!,
        conversationMemory: _conversation, tracker: _tracker, modelBehavior: null!,
        agentNameHolder: new AgentNameHolder(), inputRequiredHandler: null!, a2aOptions: _options,
        clientCapabilityStore: new SessionClientCapabilityStore(), originStore: new SessionOriginStore(),
        lateReplyFolder: Folder(), logger: NullLogger<A2ATaskResultHandler>.Instance,
        workSerializer: _serializer);

    private A2ATaskErrorHandler ErrorHandler() => new(
        agentLoopRunner: null!, agentContextBuilder: null!, llmClient: null!,
        publisher: _publisher, agent: _agent, workingMemory: _memory,
        memoryTools: null!, skillStore: null!, toolRegistry: null!, rulesTools: null!, toolGuideTools: null!,
        conversationMemory: _conversation, tracker: _tracker, agentNameHolder: new AgentNameHolder(),
        clientCapabilityStore: new SessionClientCapabilityStore(), originStore: new SessionOriginStore(),
        lateReplyFolder: Folder(), logger: NullLogger<A2ATaskErrorHandler>.Instance,
        workSerializer: _serializer);

    /// <summary>The work slot, held by a user turn until <see cref="Release"/>.</summary>
    private sealed class HeldSerializer : IAgentWorkSerializer
    {
        private readonly TaskCompletionSource _free = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _free.TrySetResult();

        public async Task<IAsyncDisposable> AcquireForUserAsync(CancellationToken ct)
        {
            await _free.Task.WaitAsync(ct);
            return new Slot();
        }

        public Task<IScheduledTaskSlot?> TryAcquireForScheduledAsync(CancellationToken ct) =>
            Task.FromResult<IScheduledTaskSlot?>(null);

        private sealed class Slot : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingConversationMemory : IConversationMemory
    {
        private readonly ConcurrentDictionary<string, List<ConversationTurn>> _turns = new();

        public List<ConversationTurn> Turns(string sessionId)
        {
            var list = _turns.GetOrAdd(sessionId, _ => []);
            lock (list) return [.. list];
        }

        public Task AddTurnAsync(string sessionId, ConversationTurn turn, CancellationToken cancellationToken = default)
        {
            var list = _turns.GetOrAdd(sessionId, _ => []);
            lock (list) list.Add(turn);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ConversationTurn>> GetTurnsAsync(string sessionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ConversationTurn>>(Turns(sessionId));

        public Task ClearAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            _turns.TryRemove(sessionId, out _);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> ListSessionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(_turns.Keys.ToList());
    }
}
