using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Host;
using RockBot.Messaging;
using RockBot.Tools;

namespace RockBot.A2A.Tests;

/// <summary>
/// #915: an <c>invoke_agent</c> call that times out is untracked and its session is told, on
/// both transports. Before, a later-turn call that timed out stayed tracked and its session's
/// one-pending-task guard refused every later agent call until a restart.
/// Calls that should time out use <c>timeout_minutes: 1</c> with the executor's minute
/// shortened to <see cref="ShortMinute"/>.
/// </summary>
[TestClass]
public class A2ATimeoutTests
{
    // A subagent's session: its error goes to the fold-back path rather than an LLM turn, which
    // handlers built with null dependencies can't run.
    private const string Session = "subagent/sub-1";
    private const string PrimarySession = "session/blazor-session";
    private const string QueueAgent = "QueueAgent";
    private const string HttpAgent = "HttpAgent";

    private readonly InMemoryWorkingMemory _memory = new();
    private readonly A2ATaskTracker _tracker = new();
    private readonly TrackingPublisher _publisher = new();
    private readonly A2AOptions _options = new();
    private readonly AgentIdentity _agent = new("primary-agent");
    private readonly AgentDirectory _directory =
        new(new A2AOptions { DirectoryPersistencePath = string.Empty }, NullLogger<AgentDirectory>.Instance);

    private static readonly TimeSpan ShortMinute = TimeSpan.FromMilliseconds(50);

    private readonly RecordingLogger _executorLog = new();

    private sealed class FakeResolver(bool active) : ISubagentSessionResolver
    {
        public bool IsSubagentSession(string sessionId) => sessionId.StartsWith("subagent/", StringComparison.Ordinal);
        public bool IsActive(string sessionId) => active;
        public string? ResolvePrimarySession(string sessionId) => PrimarySession;
    }

    /// <summary>Records what the executor logs. Its timeout decision is logged synchronously.</summary>
    private sealed class RecordingLogger : ILogger<InvokeAgentExecutor>
    {
        private readonly Lock _lock = new();
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages()
        {
            lock (_lock)
                return _messages.ToList();
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_lock)
                _messages.Add(formatter(state, exception));
        }
    }

    /// <summary>An HTTP agent that never answers: every request waits until it is cancelled.</summary>
    private sealed class SilentAgentHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    private sealed class SilentAgentFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new SilentAgentHandler());
    }

    private bool TimeoutLogged() => _executorLog.Messages().Any(m => m.Contains("timed out", StringComparison.Ordinal));

    private string ResultTopic => $"{_options.CallerResultTopic}.{_agent.Name}";
    private string CancelTopic(string agent) => $"{_options.CancelTopic}.{agent}";

    private InvokeAgentExecutor CreateExecutor(TimeSpan? timeoutUnit = null) =>
        new(_publisher, _tracker, _directory, _options, _agent, new SilentAgentFactory(),
            null!, // InputRequiredHandler: no InputRequired round in these tests
            _executorLog)
        {
            TimeoutUnit = timeoutUnit ?? TimeSpan.FromMinutes(1)
        };

    private A2ALateReplyFolder CreateFolder(bool subagentActive) =>
        new(_publisher, _memory, _agent, _options, NullLogger<A2ALateReplyFolder>.Instance,
            new FakeResolver(subagentActive));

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
            lateReplyFolder: CreateFolder(subagentActive: false),
            logger: NullLogger<A2ATaskErrorHandler>.Instance);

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
            lateReplyFolder: CreateFolder(subagentActive: true),
            logger: NullLogger<A2ATaskResultHandler>.Instance);

    private static ToolInvokeRequest Request(string agent, string extraArgs = "") =>
        new()
        {
            ToolCallId = "tc-1",
            ToolName = "invoke_agent",
            Arguments = $$"""{ "agent_name": "{{agent}}", "skill": "chat", "message": "Hello."{{extraArgs}} }""",
            SessionId = Session
        };

    /// <summary>One minute: with <see cref="ShortMinute"/>, the call times out almost at once.</summary>
    private const string TimesOutQuickly = """, "timeout_minutes": 1""";

    private MessageHandlerContext Context(MessageEnvelope envelope) =>
        new()
        {
            Envelope = envelope,
            Agent = _agent,
            Services = null!,
            CancellationToken = default
        };

    private List<(MessageEnvelope Envelope, AgentTaskError Error)> Errors() =>
        _publisher.Snapshot()
            .Where(p => p.Topic == ResultTopic && p.Envelope.MessageType == typeof(AgentTaskError).FullName)
            .Select(p => (p.Envelope, p.Envelope.GetPayload<AgentTaskError>()!))
            .ToList();

    private int CancelRequests(string agent) =>
        _publisher.Snapshot().Count(p => p.Topic == CancelTopic(agent));

    /// <summary>The timeout is published off the timer's thread: wait for it.</summary>
    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Timed out waiting for {what}");
            await Task.Delay(10);
        }
    }

    [TestMethod]
    public async Task QueueCall_TimesOut_ReportsATimeoutError_AndAsksTheAgentToStop()
    {
        var response = await CreateExecutor(ShortMinute).ExecuteAsync(Request(QueueAgent, TimesOutQuickly), CancellationToken.None);
        Assert.IsFalse(response.IsError, "dispatch itself succeeded");
        var taskId = _tracker.ListActive().Single().TaskId;

        await WaitUntilAsync(() => Errors().Count == 1 && CancelRequests(QueueAgent) == 1,
            "the timeout error and the cancel request");

        var (envelope, error) = Errors().Single();
        Assert.AreEqual(AgentTaskError.Codes.Timeout, error.Code);
        Assert.AreEqual(taskId, error.TaskId);
        Assert.AreEqual(taskId, envelope.CorrelationId);
        Assert.AreEqual(QueueAgent, envelope.Source);
        StringAssert.Contains(error.Message, $"No answer from agent '{QueueAgent}' within 1 minute(s)");
        Assert.AreEqual(1, CancelRequests(QueueAgent));
        Assert.AreEqual(taskId, _publisher.Snapshot().Single(p => p.Topic == CancelTopic(QueueAgent)).Envelope.CorrelationId);
    }

    [TestMethod]
    public async Task TimedOutCall_OnceTheErrorIsHandled_IsUntracked_AndTheSessionCanCallAgain()
    {
        await CreateExecutor(ShortMinute).ExecuteAsync(Request(QueueAgent, TimesOutQuickly), CancellationToken.None);
        await WaitUntilAsync(() => Errors().Count == 1, "the timeout error");

        var (envelope, error) = Errors().Single();
        await CreateErrorHandler().HandleAsync(error, Context(envelope));

        Assert.AreEqual(0, _tracker.ListActive().Count, "a timed-out task must not stay tracked");

        // The caller is told, worded as a timeout rather than a failure of the agent.
        var notice = _memory.Writes.Single(w => w.Key == $"{PrimarySession}/notifications/a2a/sub-1/error");
        StringAssert.Contains(notice.Value, $"A2A peer '{QueueAgent}' did not answer task {error.TaskId} in time");
        StringAssert.Contains(notice.Value, "[timeout]");

        var next = await CreateExecutor().ExecuteAsync(Request(QueueAgent), CancellationToken.None);
        Assert.IsFalse(next.IsError, $"the session's next agent call must not be refused: {next.Content}");
    }

    [TestMethod]
    public async Task HttpCall_TimesOut_ReportsOneTimeoutError_AndNoOtherError()
    {
        _directory.AddOrUpdate(new AgentCard { AgentName = HttpAgent, Url = "http://silent-agent.test/" });

        var executor = CreateExecutor(ShortMinute);
        var response = await executor.ExecuteAsync(Request(HttpAgent, TimesOutQuickly), CancellationToken.None);
        Assert.IsFalse(response.IsError);

        // The dispatch publishes any report of its own before it finishes; the timeout watcher's
        // report is the one to wait for.
        await executor.HttpDispatch.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => Errors().Count >= 1, "the timeout error");

        var errors = Errors();
        Assert.AreEqual(1, errors.Count,
            "one report only: " + string.Join("; ", errors.Select(e => $"[{e.Error.Code}] {e.Error.Message}")));
        Assert.AreEqual(AgentTaskError.Codes.Timeout, errors[0].Error.Code);
        Assert.AreEqual(0, CancelRequests(HttpAgent), "an HTTP agent doesn't listen on the bus");
    }

    [TestMethod]
    public async Task AnswerBeforeTheTimeout_ReportsNoTimeout()
    {
        await CreateExecutor().ExecuteAsync(Request(QueueAgent), CancellationToken.None);
        var taskId = _tracker.ListActive().Single().TaskId;

        // The result handler cancels the task's token once it has untracked it.
        var result = new AgentTaskResult
        {
            TaskId = taskId,
            State = AgentTaskState.Completed,
            Message = new AgentMessage { Role = "agent", Parts = [new AgentMessagePart { Kind = "text", Text = "ok" }] }
        };
        await CreateResultHandler().HandleAsync(result,
            Context(TestEnvelopeHelper.CreateEnvelope(result, correlationId: taskId)));

        // The watcher ran inside the result handler's Cancel(); a timeout would be logged by now
        // (the report itself is published in the background).
        Assert.AreEqual(0, _tracker.ListActive().Count);
        Assert.IsFalse(TimeoutLogged(), "a cancel by a terminal path is not a timeout");
        Assert.AreEqual(0, Errors().Count);
        Assert.AreEqual(0, CancelRequests(QueueAgent));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    public async Task TimeoutBelowOneMinute_UsesTheDefault(int timeoutMinutes)
    {
        // 0 would otherwise time the call out before its request is sent; -1 used to throw.
        var response = await CreateExecutor().ExecuteAsync(
            Request(QueueAgent, $$""", "timeout_minutes": {{timeoutMinutes}}"""), CancellationToken.None);

        Assert.IsFalse(response.IsError, response.Content);
        var pending = _tracker.ListActive().Single();
        Assert.IsFalse(pending.Cts.IsCancellationRequested, "the call did not time out at once");
        Assert.IsFalse(TimeoutLogged());
        Assert.AreEqual(1, _publisher.Snapshot().Count, "only the task request was sent");
    }

    [TestMethod]
    public async Task InlineQueueCall_TimesOut_AsksTheAgentToStop()
    {
        Task<ToolInvokeResponse> call;
        using (A2AInlineResultContext.Begin())
            call = CreateExecutor(ShortMinute).ExecuteAsync(Request(QueueAgent, TimesOutQuickly), CancellationToken.None);

        var response = await call;
        Assert.IsTrue(response.IsError);
        StringAssert.Contains(response.Content, "RockBot stopped waiting");

        await WaitUntilAsync(() => CancelRequests(QueueAgent) == 1, "the cancel request");
        Assert.AreEqual(0, Errors().Count, "an inline caller is answered directly, not through the error topic");
    }

    [TestMethod]
    public void TryTrack_ConcurrentCallsInOneSession_OnlyOneIsTracked()
    {
        const int Callers = 16;
        using var start = new Barrier(Callers);
        var tracked = new bool[Callers];

        Parallel.For(0, Callers, new ParallelOptions { MaxDegreeOfParallelism = Callers }, i =>
        {
            start.SignalAndWait();
            tracked[i] = _tracker.TryTrack(Pending($"t{i}", "session/s1"));
        });

        Assert.AreEqual(1, tracked.Count(t => t));
        Assert.AreEqual(1, _tracker.ListActive().Count);
    }

    [TestMethod]
    public void TryTrack_OtherSessionsAndInlineTasks_AreNotRefused()
    {
        Assert.IsTrue(_tracker.TryTrack(Pending("a", "session/s1")));
        Assert.IsTrue(_tracker.TryTrack(Pending("b", "session/s2")), "another session");
        Assert.IsTrue(_tracker.TryTrack(Pending("c", "session/s1", inline: true)), "inline is exempt");
        Assert.IsFalse(_tracker.TryTrack(Pending("d", "session/s1")), "a second later-turn task in s1");
        Assert.IsFalse(_tracker.TryGet("d", out _), "a refused task is not tracked");

        _tracker.TryRemove("a", out _);
        Assert.IsTrue(_tracker.TryTrack(Pending("e", "session/s1")), "the inline task doesn't hold the guard");
    }

    private static PendingA2ATask Pending(string taskId, string session, bool inline = false) =>
        new()
        {
            TaskId = taskId,
            TargetAgent = QueueAgent,
            Skill = "chat",
            PrimarySessionId = session,
            StartedAt = DateTimeOffset.UtcNow,
            Cts = new CancellationTokenSource(),
            Inline = inline
        };
}
