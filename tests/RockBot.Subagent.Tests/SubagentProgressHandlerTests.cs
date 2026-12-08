using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Host;
using RockBot.Messaging;
using RockBot.UserProxy;

namespace RockBot.Subagent.Tests;

/// <summary>Progress relayed to the user is labelled with who sent it (#795).</summary>
[TestClass]
public sealed class SubagentProgressHandlerTests
{
    private static async Task<(string Topic, AgentReply Reply)> RelayAsync(string? kind)
    {
        var publisher = new RecordingPublisher();
        var agent = new AgentIdentity("test-agent");
        // Only the publisher, identity, origin store and logger take part in relaying progress.
        var handler = new SubagentProgressHandler(
            null!, null!, publisher, agent, null!, null!, null!, null!, null!,
            new SessionOriginStore(), NullLogger<SubagentProgressHandler>.Instance);

        var message = new SubagentProgressMessage
        {
            RunId = "t1",
            SubagentSessionId = kind == ReplySourceKind.Worker ? "worker-t1" : "subagent-t1",
            PrimarySessionId = "session/s1",
            Message = "halfway there",
            Timestamp = DateTimeOffset.UtcNow,
            Kind = kind,
        };
        await handler.HandleAsync(message, new MessageHandlerContext
        {
            Envelope = message.ToEnvelope<SubagentProgressMessage>(source: "x"),
            Agent = agent,
            Services = new ServiceCollection().BuildServiceProvider(),
            CancellationToken = CancellationToken.None,
        });

        var (topic, envelope) = publisher.Published.Single();
        return (topic, envelope.GetPayload<AgentReply>()!);
    }

    [TestMethod]
    public async Task WorkerProgress_IsLabelledAsAWorker()
    {
        var (_, reply) = await RelayAsync(ReplySourceKind.Worker);

        Assert.AreEqual("worker-t1", reply.AgentName);
        Assert.AreEqual(ReplySourceKind.Worker, reply.Source?.Kind);
        Assert.AreEqual("t1", reply.Source?.RunId);
        Assert.AreEqual("s1", reply.SessionId, "the raw session id, as on completion replies");
        Assert.IsFalse(reply.IsFinal);
    }

    [TestMethod]
    [DataRow(ReplySourceKind.Subagent)]
    [DataRow(null, DisplayName = "older sender without a kind")]
    public async Task SubagentProgress_IsLabelledAsASubagent(string? kind)
    {
        var (topic, reply) = await RelayAsync(kind);

        Assert.AreEqual($"{UserProxyTopics.UserResponse}.test-agent", topic);
        Assert.AreEqual("subagent-t1", reply.AgentName);
        Assert.AreEqual(ReplySourceKind.Subagent, reply.Source?.Kind);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("   ")]
    public async Task Progress_WithoutARunId_IsDeadLetteredAndNotRelayed(string runId)
    {
        // #920: RunId is not `required`, so a payload without runId (such as an old taskId-only one,
        // no longer read since #929) reads with an empty run id and cannot be attributed to a run.
        var publisher = new RecordingPublisher();
        var agent = new AgentIdentity("test-agent");
        var handler = new SubagentProgressHandler(
            null!, null!, publisher, agent, null!, null!, null!, null!, null!,
            new SessionOriginStore(), NullLogger<SubagentProgressHandler>.Instance);
        var message = new SubagentProgressMessage
        {
            RunId = runId, SubagentSessionId = "subagent-", PrimarySessionId = "session/s1",
            Message = "halfway there", Timestamp = DateTimeOffset.UtcNow,
        };
        var context = Context(message, agent);

        await handler.HandleAsync(message, context);

        Assert.AreEqual(MessageResult.DeadLetter, context.Result);
        Assert.AreEqual(0, publisher.Published.Count);
    }

    [TestMethod]
    public async Task Result_WithoutARunId_IsDeadLetteredBeforeAnyWork()
    {
        var agent = new AgentIdentity("test-agent");
        // Every dependency is null: the guard must return before any of them is touched.
        var handler = new SubagentResultHandler(
            null!, null!, null!, null!, agent, null!, null!, null!, null!, null!, null!, null!,
            null!, null!, null!, new SessionOriginStore(), NullLogger<SubagentResultHandler>.Instance);
        var message = new SubagentResultMessage
        {
            SubagentSessionId = "subagent-", PrimarySessionId = "session/s1",
            Output = "done", IsSuccess = true, Timestamp = DateTimeOffset.UtcNow,
        };
        var context = Context(message, agent);

        await handler.HandleAsync(message, context);

        Assert.AreEqual(MessageResult.DeadLetter, context.Result);
    }

    private static MessageHandlerContext Context<T>(T message, AgentIdentity agent) => new()
    {
        Envelope = message.ToEnvelope<T>(source: "x"),
        Agent = agent,
        Services = new ServiceCollection().BuildServiceProvider(),
        CancellationToken = CancellationToken.None,
    };

    private sealed class RecordingPublisher : IMessagePublisher
    {
        public List<(string Topic, MessageEnvelope Envelope)> Published { get; } = [];

        public Task PublishAsync(string topic, MessageEnvelope envelope, CancellationToken cancellationToken = default)
        {
            Published.Add((topic, envelope));
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
