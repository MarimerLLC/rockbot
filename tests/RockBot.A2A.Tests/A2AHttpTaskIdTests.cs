using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Host;
using RockBot.Messaging;
using RockBot.Tools;
using A2AV03 = A2A.V0_3;
using A2AV1 = A2A;

namespace RockBot.A2A.Tests;

/// <summary>
/// #923: an HTTP agent assigns the id of the task it opens for a message. Every later call about
/// that task (GetTask, SubscribeToTask, an InputRequired answer) must carry the agent's id, not
/// RockBot's own task id, which is only the message id and the correlation id on the bus. A
/// failed stream must not send the message a second time once the agent has taken it.
/// The fake agent here opens <see cref="AgentTaskId"/> for every message and answers
/// "task not found" for any other id, as a real one would.
/// </summary>
[TestClass]
public class A2AHttpTaskIdTests
{
    private const string Session = "session/s1";
    private const string HttpAgent = "HttpAgent";
    private const string AgentTaskId = "agent-task-1";

    private readonly A2ATaskTracker _tracker = new();
    private readonly TrackingPublisher _publisher = new();
    private readonly A2AOptions _options = new()
    {
        PollingInitialDelay = TimeSpan.FromMilliseconds(5),
        PollingMaxDelay = TimeSpan.FromMilliseconds(20)
    };
    private readonly AgentIdentity _agent = new("primary-agent");
    private readonly AgentDirectory _directory =
        new(new A2AOptions { DirectoryPersistencePath = string.Empty }, NullLogger<AgentDirectory>.Instance);

    private string ResultTopic => $"{_options.CallerResultTopic}.{_agent.Name}";

    // ── The fake agent ──────────────────────────────────────────────────────────

    /// <summary>One JSON-RPC call the fake agent received.</summary>
    private sealed record RpcCall(string Method, string IdRaw, JsonElement Params);

    /// <summary>
    /// A JSON-RPC A2A agent scripted by <paramref name="answer"/>. Records every call; a call the
    /// script returns null for is answered "task not found".
    /// </summary>
    private sealed class FakeAgent(Func<RpcCall, HttpResponseMessage?> answer) : HttpMessageHandler
    {
        private readonly Lock _lock = new();
        private readonly List<RpcCall> _calls = [];

        public IReadOnlyList<RpcCall> Calls()
        {
            lock (_lock)
                return _calls.ToList();
        }

        public IReadOnlyList<RpcCall> Calls(string method) => Calls().Where(c => c.Method == method).ToList();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var call = new RpcCall(
                root.GetProperty("method").GetString()!,
                root.TryGetProperty("id", out var id) ? id.GetRawText() : "null",
                root.TryGetProperty("params", out var p) ? p.Clone() : default);

            lock (_lock)
                _calls.Add(call);

            return answer(call) ?? Error(call, (int)A2AV1.A2AErrorCode.TaskNotFound, "Task not found");
        }
    }

    private sealed class FakeAgentFactory(FakeAgent agent) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(agent, disposeHandler: false);
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Result<T>(RpcCall call, T result, JsonSerializerOptions options) =>
        Json($$"""{"jsonrpc":"2.0","id":{{call.IdRaw}},"result":{{JsonSerializer.Serialize(result, options)}}}""");

    private static HttpResponseMessage V1Result<T>(RpcCall call, T result) =>
        Result(call, result, A2AV1.A2AJsonUtilities.DefaultOptions);

    private static HttpResponseMessage Error(RpcCall call, int code, string message) =>
        Json($$$"""{"jsonrpc":"2.0","id":{{{call.IdRaw}}},"error":{"code":{{{code}}},"message":{{{JsonSerializer.Serialize(message)}}}}}""");

    /// <summary>
    /// An SSE response carrying <paramref name="events"/>. With <paramref name="breakAfter"/> the
    /// connection then fails instead of closing cleanly.
    /// </summary>
    private static HttpResponseMessage Sse(RpcCall call, IEnumerable<A2AV1.StreamResponse> events, bool breakAfter = false)
    {
        var sb = new StringBuilder();
        foreach (var evt in events)
            sb.Append($$"""data: {"jsonrpc":"2.0","id":{{call.IdRaw}},"result":{{JsonSerializer.Serialize(evt, A2AV1.A2AJsonUtilities.DefaultOptions)}}}""")
              .Append("\n\n");

        var content = new StreamContent(new BreakingStream(Encoding.UTF8.GetBytes(sb.ToString()), breakAfter));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    /// <summary>Reads its bytes, then either ends or fails like a dropped connection.</summary>
    private sealed class BreakingStream(byte[] data, bool breakAtEnd) : Stream
    {
        private int _position;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= data.Length)
                return breakAtEnd ? throw new IOException("connection reset by fake agent") : 0;

            var n = Math.Min(count, data.Length - _position);
            Array.Copy(data, _position, buffer, offset, n);
            _position += n;
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= data.Length)
                return breakAtEnd ? throw new IOException("connection reset by fake agent") : ValueTask.FromResult(0);

            var n = Math.Min(buffer.Length, data.Length - _position);
            data.AsMemory(_position, n).CopyTo(buffer);
            _position += n;
            return ValueTask.FromResult(n);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // ── v1 payloads ─────────────────────────────────────────────────────────────

    private static A2AV1.AgentTask V1Task(A2AV1.TaskState state, string? text = null) => new()
    {
        Id = AgentTaskId,
        ContextId = "ctx-1",
        Status = new A2AV1.TaskStatus
        {
            State = state,
            Message = text is null ? null : new A2AV1.Message
            {
                Role = A2AV1.Role.Agent,
                MessageId = Guid.NewGuid().ToString("N"),
                Parts = [new A2AV1.Part { Text = text }]
            }
        }
    };

    private static A2AV1.SendMessageRequest SendParams(RpcCall call) =>
        call.Params.Deserialize<A2AV1.SendMessageRequest>(A2AV1.A2AJsonUtilities.DefaultOptions)!;

    private static string? RequestedTaskId(RpcCall call) =>
        call.Params.TryGetProperty("id", out var id) ? id.GetString() : null;

    // ── Harness ─────────────────────────────────────────────────────────────────

    private InvokeAgentExecutor CreateExecutor(
        FakeAgent agent,
        Func<InputRequiredContext, CancellationToken, Task<InputRequiredResponse>>? answerer = null) =>
        new(_publisher, _tracker, _directory, _options, _agent, new FakeAgentFactory(agent),
            null!, // InputRequiredHandler: replaced by InputRequiredAnswerer where a round happens
            NullLogger<InvokeAgentExecutor>.Instance)
        {
            InputRequiredAnswerer = answerer
        };

    private void RegisterAgent(string? protocolVersion, bool streaming) =>
        _directory.AddOrUpdate(new AgentCard
        {
            AgentName = HttpAgent,
            Url = "http://fake-agent.test/",
            ProtocolVersion = protocolVersion,
            SupportsStreaming = streaming
        });

    private static ToolInvokeRequest Request() =>
        new()
        {
            ToolCallId = "tc-1",
            ToolName = "invoke_agent",
            Arguments = $$"""{ "agent_name": "{{HttpAgent}}", "skill": "chat", "message": "Hello." }""",
            SessionId = Session
        };

    /// <summary>Invokes the agent and waits for the HTTP dispatch to finish.</summary>
    private async Task<PendingA2ATask> InvokeAsync(InvokeAgentExecutor executor)
    {
        var response = await executor.ExecuteAsync(Request(), CancellationToken.None);
        Assert.IsFalse(response.IsError, response.Content);

        // Nothing handles the result here, so the task stays tracked.
        var pending = _tracker.ListActive().Single();
        await executor.HttpDispatch.WaitAsync(TimeSpan.FromSeconds(10));
        return pending;
    }

    /// <summary>The one answer the dispatch published: a result, never an error.</summary>
    private AgentTaskResult SingleResult(string taskId)
    {
        var published = _publisher.Snapshot().Where(p => p.Topic == ResultTopic).ToList();
        Assert.AreEqual(1, published.Count, "one answer for the call");
        var (_, envelope) = published[0];

        if (envelope.MessageType == typeof(AgentTaskError).FullName)
            Assert.Fail($"the call failed: {envelope.GetPayload<AgentTaskError>()!.Message}");

        Assert.AreEqual(taskId, envelope.CorrelationId, "the bus keeps RockBot's own task id");
        var result = envelope.GetPayload<AgentTaskResult>()!;
        Assert.AreEqual(taskId, result.TaskId);
        return result;
    }

    private static string? Text(AgentTaskResult result) =>
        result.Message?.Parts.FirstOrDefault(p => p.Kind == "text")?.Text;

    // ── v1 ──────────────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task V1_WorkingTask_IsPolledByTheAgentsTaskId()
    {
        RegisterAgent("1.0", streaming: false);
        var agent = new FakeAgent(call => call.Method switch
        {
            A2AV1.A2AMethods.SendMessage => V1Result(call, new A2AV1.SendMessageResponse { Task = V1Task(A2AV1.TaskState.Working) }),
            A2AV1.A2AMethods.GetTask when RequestedTaskId(call) == AgentTaskId =>
                V1Result(call, V1Task(A2AV1.TaskState.Completed, "done")),
            _ => null
        });

        var pending = await InvokeAsync(CreateExecutor(agent));

        var result = SingleResult(pending.TaskId);
        Assert.AreEqual(AgentTaskState.Completed, result.State);
        Assert.AreEqual("done", Text(result));

        var gets = agent.Calls(A2AV1.A2AMethods.GetTask);
        Assert.IsTrue(gets.Count >= 1);
        Assert.IsTrue(gets.All(c => RequestedTaskId(c) == AgentTaskId),
            "GetTask asks for the agent's task: " + string.Join(", ", gets.Select(RequestedTaskId)));

        Assert.AreEqual(AgentTaskId, pending.RemoteTaskId, "the agent's id is kept on the pending task");
        Assert.AreNotEqual(AgentTaskId, pending.TaskId);
        Assert.AreEqual(pending.TaskId, SendParams(agent.Calls(A2AV1.A2AMethods.SendMessage).Single()).Message.MessageId,
            "RockBot's id is the first message's id");
    }

    [TestMethod]
    public async Task V1_InputRequiredAnswer_ContinuesTheAgentsTask_WithANewMessageId()
    {
        RegisterAgent("1.0", streaming: false);
        var sends = 0;
        var agent = new FakeAgent(call =>
        {
            if (call.Method != A2AV1.A2AMethods.SendMessage)
                return null;

            return Interlocked.Increment(ref sends) == 1
                ? V1Result(call, new A2AV1.SendMessageResponse { Task = V1Task(A2AV1.TaskState.InputRequired, "Which one?") })
                : SendParams(call).Message.TaskId == AgentTaskId
                    ? V1Result(call, new A2AV1.SendMessageResponse { Task = V1Task(A2AV1.TaskState.Completed, "done") })
                    : Error(call, (int)A2AV1.A2AErrorCode.TaskNotFound, "answer opened a new task");
        });

        string? question = null;
        var pending = await InvokeAsync(CreateExecutor(agent, (ctx, _) =>
        {
            question = ctx.QuestionText;
            return Task.FromResult(new InputRequiredResponse { ResponseText = "The blue one.", WasAutonomous = true });
        }));

        Assert.AreEqual("Which one?", question);
        var result = SingleResult(pending.TaskId);
        Assert.AreEqual(AgentTaskState.Completed, result.State);

        var messages = agent.Calls(A2AV1.A2AMethods.SendMessage).Select(c => SendParams(c).Message).ToList();
        Assert.AreEqual(2, messages.Count);
        Assert.IsNull(messages[0].TaskId, "the first message opens a task");
        Assert.AreEqual(AgentTaskId, messages[1].TaskId, "the answer continues the agent's task");
        Assert.AreNotEqual(messages[0].MessageId, messages[1].MessageId, "every message has its own id");
        Assert.AreEqual("The blue one.", messages[1].Parts.Single().Text);
    }

    [TestMethod]
    public async Task V1_StreamThatBreaksAfterTheAgentTookTheMessage_ReattachesInsteadOfResending()
    {
        RegisterAgent("1.0", streaming: true);
        var agent = new FakeAgent(call => call.Method switch
        {
            A2AV1.A2AMethods.SendStreamingMessage =>
                Sse(call, [new A2AV1.StreamResponse { Task = V1Task(A2AV1.TaskState.Working) }], breakAfter: true),
            A2AV1.A2AMethods.SubscribeToTask when RequestedTaskId(call) == AgentTaskId =>
                Sse(call, [new A2AV1.StreamResponse { Task = V1Task(A2AV1.TaskState.Completed, "done") }]),
            _ => null
        });

        var pending = await InvokeAsync(CreateExecutor(agent));

        var result = SingleResult(pending.TaskId);
        Assert.AreEqual(AgentTaskState.Completed, result.State);
        Assert.AreEqual("done", Text(result));

        Assert.AreEqual(1, agent.Calls(A2AV1.A2AMethods.SendStreamingMessage).Count);
        Assert.AreEqual(0, agent.Calls(A2AV1.A2AMethods.SendMessage).Count, "the message is not sent again");
        Assert.AreEqual(AgentTaskId, RequestedTaskId(agent.Calls(A2AV1.A2AMethods.SubscribeToTask).Single()));
    }

    [TestMethod]
    public async Task V1_StreamThatEndsWhileWorking_FollowsTheAgentsTask()
    {
        RegisterAgent("1.0", streaming: true);
        var agent = new FakeAgent(call => call.Method switch
        {
            A2AV1.A2AMethods.SendStreamingMessage =>
                Sse(call, [new A2AV1.StreamResponse { Task = V1Task(A2AV1.TaskState.Working) }]),
            A2AV1.A2AMethods.SubscribeToTask when RequestedTaskId(call) == AgentTaskId =>
                Sse(call, [new A2AV1.StreamResponse { Task = V1Task(A2AV1.TaskState.Completed, "done") }]),
            _ => null
        });

        var pending = await InvokeAsync(CreateExecutor(agent));

        var result = SingleResult(pending.TaskId);
        Assert.AreEqual(AgentTaskState.Completed, result.State, "\"working\" is not reported as the answer");
        Assert.AreEqual(0, agent.Calls(A2AV1.A2AMethods.SendMessage).Count);
        Assert.AreEqual(AgentTaskId, RequestedTaskId(agent.Calls(A2AV1.A2AMethods.SubscribeToTask).Single()));
    }

    [TestMethod]
    [DataRow(true, DisplayName = "subscription closes while working")]
    [DataRow(false, DisplayName = "subscription closes with no event")]
    public async Task V1_SubscriptionThatClosesBeforeTheTaskFinishes_FallsBackToPolling(bool sendsWorking)
    {
        RegisterAgent("1.0", streaming: true);
        var agent = new FakeAgent(call => call.Method switch
        {
            A2AV1.A2AMethods.SendStreamingMessage =>
                Sse(call, [new A2AV1.StreamResponse { Task = V1Task(A2AV1.TaskState.Working) }]),
            A2AV1.A2AMethods.SubscribeToTask when RequestedTaskId(call) == AgentTaskId =>
                Sse(call, sendsWorking ? [new A2AV1.StreamResponse { Task = V1Task(A2AV1.TaskState.Working) }] : []),
            A2AV1.A2AMethods.GetTask when RequestedTaskId(call) == AgentTaskId =>
                V1Result(call, V1Task(A2AV1.TaskState.Completed, "done")),
            _ => null
        });

        var pending = await InvokeAsync(CreateExecutor(agent));

        var result = SingleResult(pending.TaskId);
        Assert.AreEqual(AgentTaskState.Completed, result.State, "the task's outcome, not \"working\" or an empty answer");
        Assert.AreEqual("done", Text(result));
        Assert.AreEqual(1, agent.Calls(A2AV1.A2AMethods.SubscribeToTask).Count);
        Assert.AreEqual(AgentTaskId, RequestedTaskId(agent.Calls(A2AV1.A2AMethods.GetTask).Single()));
    }

    [TestMethod]
    public async Task V1_StreamThatEndsWhileWorking_AtAnAgentThatCantBeFollowed_DeliversTheLastUpdateOnce()
    {
        // Neither SubscribeToTask nor GetTask is answered: the agent can't be followed, so the
        // last "working" update is delivered, as before re-attaching existed, after one attempt.
        RegisterAgent("1.0", streaming: true);
        var agent = new FakeAgent(call => call.Method switch
        {
            A2AV1.A2AMethods.SendStreamingMessage =>
                Sse(call, [new A2AV1.StreamResponse { Task = V1Task(A2AV1.TaskState.Working, "Still on it.") }]),
            _ => null
        });

        var pending = await InvokeAsync(CreateExecutor(agent));

        var result = SingleResult(pending.TaskId);
        Assert.AreEqual(AgentTaskState.Working, result.State);
        Assert.AreEqual("Still on it.", Text(result));
        Assert.AreEqual(1, agent.Calls(A2AV1.A2AMethods.SubscribeToTask).Count, "one attempt to follow, not two");
        Assert.AreEqual(1, agent.Calls(A2AV1.A2AMethods.GetTask).Count, "one attempt to follow, not two");
        Assert.AreEqual(0, agent.Calls(A2AV1.A2AMethods.SendMessage).Count);
    }

    [TestMethod]
    public async Task V1_StreamThatBreaksOnAnInputRequiredAnswer_ReattachesWithoutRestartingTheConversation()
    {
        RegisterAgent("1.0", streaming: true);
        var streams = 0;
        var agent = new FakeAgent(call => call.Method switch
        {
            A2AV1.A2AMethods.SendStreamingMessage when Interlocked.Increment(ref streams) == 1 =>
                Sse(call, [new A2AV1.StreamResponse { Task = V1Task(A2AV1.TaskState.InputRequired, "Which one?") }]),
            A2AV1.A2AMethods.SendStreamingMessage when SendParams(call).Message.TaskId == AgentTaskId =>
                Sse(call, [new A2AV1.StreamResponse { Task = V1Task(A2AV1.TaskState.Working) }], breakAfter: true),
            A2AV1.A2AMethods.SubscribeToTask when RequestedTaskId(call) == AgentTaskId =>
                Sse(call, [new A2AV1.StreamResponse { Task = V1Task(A2AV1.TaskState.Completed, "done") }]),
            _ => null
        });

        var pending = await InvokeAsync(CreateExecutor(agent, (_, _) =>
            Task.FromResult(new InputRequiredResponse { ResponseText = "The blue one.", WasAutonomous = true })));

        var result = SingleResult(pending.TaskId);
        Assert.AreEqual(AgentTaskState.Completed, result.State);
        Assert.AreEqual("done", Text(result));

        var messages = agent.Calls(A2AV1.A2AMethods.SendStreamingMessage).Select(c => SendParams(c).Message).ToList();
        Assert.AreEqual(2, messages.Count, "the first message is not sent again");
        Assert.IsNull(messages[0].TaskId);
        Assert.AreEqual(AgentTaskId, messages[1].TaskId);
        Assert.AreEqual(0, agent.Calls(A2AV1.A2AMethods.SendMessage).Count);
        Assert.AreEqual(AgentTaskId, RequestedTaskId(agent.Calls(A2AV1.A2AMethods.SubscribeToTask).Single()));
    }

    [TestMethod]
    public async Task V1_StreamThatFailsBeforeTheAgentAnswers_SendsTheMessageOnceWithoutStreaming()
    {
        RegisterAgent("1.0", streaming: true);
        var agent = new FakeAgent(call => call.Method switch
        {
            A2AV1.A2AMethods.SendStreamingMessage => new HttpResponseMessage(HttpStatusCode.BadGateway),
            A2AV1.A2AMethods.SendMessage => V1Result(call, new A2AV1.SendMessageResponse { Task = V1Task(A2AV1.TaskState.Completed, "done") }),
            _ => null
        });

        var pending = await InvokeAsync(CreateExecutor(agent));

        Assert.AreEqual(AgentTaskState.Completed, SingleResult(pending.TaskId).State);
        var streamed = SendParams(agent.Calls(A2AV1.A2AMethods.SendStreamingMessage).Single()).Message;
        var sent = SendParams(agent.Calls(A2AV1.A2AMethods.SendMessage).Single()).Message;
        Assert.AreEqual(streamed.MessageId, sent.MessageId, "the same message, sent once more");
    }

    // ── v0.3 ────────────────────────────────────────────────────────────────────

    private static A2AV03.AgentTask V03Task(A2AV03.TaskState state, string? text = null) => new()
    {
        Id = AgentTaskId,
        ContextId = "ctx-1",
        Status = new A2AV03.AgentTaskStatus
        {
            State = state,
            Message = text is null ? null : new A2AV03.AgentMessage
            {
                Role = A2AV03.MessageRole.Agent,
                MessageId = Guid.NewGuid().ToString("N"),
                Parts = [new A2AV03.TextPart { Text = text }]
            }
        }
    };

    private static HttpResponseMessage V03Result(RpcCall call, A2AV03.AgentTask task) =>
        Result<A2AV03.A2AResponse>(call, task, A2AV03.A2AJsonUtilities.DefaultOptions);

    [TestMethod]
    public async Task V03_WorkingTask_IsPolledByTheAgentsTaskId()
    {
        RegisterAgent(protocolVersion: null, streaming: false);
        var agent = new FakeAgent(call => call.Method switch
        {
            A2AV03.A2AMethods.MessageSend => V03Result(call, V03Task(A2AV03.TaskState.Working)),
            A2AV03.A2AMethods.TaskGet when RequestedTaskId(call) == AgentTaskId =>
                V03Result(call, V03Task(A2AV03.TaskState.Completed, "done")),
            _ => null
        });

        var pending = await InvokeAsync(CreateExecutor(agent));

        var result = SingleResult(pending.TaskId);
        Assert.AreEqual(AgentTaskState.Completed, result.State);
        Assert.AreEqual("done", Text(result));
        Assert.IsTrue(agent.Calls(A2AV03.A2AMethods.TaskGet).All(c => RequestedTaskId(c) == AgentTaskId));
        Assert.AreEqual(AgentTaskId, pending.RemoteTaskId);
    }
}
