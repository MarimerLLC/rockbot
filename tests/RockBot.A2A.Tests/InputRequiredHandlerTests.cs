using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Host;

namespace RockBot.A2A.Tests;

/// <summary>
/// #948: a round's progress reports to the dispatching wisp's step. A round that queued behind
/// another on the session (#914) reports <see cref="A2AInputRequiredState.Waiting"/> once it has
/// the gate — a queued round never shows as still waiting — and a round that reported Waiting up
/// front reports it only once. This is the smallest level the ordering can be tested at: there is
/// no handler harness, so the handler is built with null stand-ins for its heavy dependencies and
/// driven until it fails on the first one it actually uses (AgentContextBuilder) — after the
/// reports under test, which is all the flow needs to reach.
/// </summary>
[TestClass]
public sealed class InputRequiredHandlerTests
{
    private const string Session = "session/s1";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [TestMethod]
    public async Task AQueuedRound_ReportsWaitingOnceItHasTheGate_AndAnUpfrontRoundReportsItOnce()
    {
        var memory = new GatedConversationMemory();
        var handler = new InputRequiredHandler(
            agentLoopRunner: null!,
            agentContextBuilder: null!, // the round fails here, after its reports
            llmClient: null!,
            agent: new AgentIdentity("rocky"),
            workingMemory: null!,
            memoryTools: null!,
            rulesTools: null!,
            toolGuideTools: null!,
            toolRegistry: null!,
            skillStore: null!,
            conversationMemory: memory,
            trustStore: new ObserveTrustStore(),
            agentNameHolder: new AgentNameHolder(),
            logger: NullLogger<InputRequiredHandler>.Instance);

        var reports = new List<(string TaskId, int Round, A2AInputRequiredState State)>();
        void Report(string taskId, string targetAgent, int round, A2AInputRequiredState state, string? question)
        {
            lock (reports) reports.Add((taskId, round, state));
        }

        // Round 1 holds the session's gate inside AddTurnAsync; round 2 queues behind it.
        var first = Task.Run(() => handler.HandleAsync(Context("task-1", 1, Report), CancellationToken.None));
        await memory.FirstTurnEntered.Task.WaitAsync(Wait);
        var second = Task.Run(() => handler.HandleAsync(Context("task-2", 1, Report), CancellationToken.None));
        // Wait until round 2 has reported: it has then entered — or is about to enter — the gate,
        // which round 1 still holds until released below.
        await WaitUntil(() => { lock (reports) return reports.Count >= 2; });

        // Round 1 fails on its first real dependency; the gate lease drops with the unwind, and
        // round 2 takes over and reports what it is doing now.
        memory.Release.TrySetResult();
        await Assert.ThrowsAsync<NullReferenceException>(() => first);
        await Assert.ThrowsAsync<NullReferenceException>(() => second);

        lock (reports)
        {
            CollectionAssert.AreEqual(new object[] { ("task-1", 1, A2AInputRequiredState.Waiting) },
                reports.Where(r => r.TaskId == "task-1").Cast<object>().ToArray(),
                "the round that had the gate reports Waiting once, not twice");
            CollectionAssert.AreEqual(
                new object[]
                {
                    ("task-2", 1, A2AInputRequiredState.QueuedBehindRound),
                    ("task-2", 1, A2AInputRequiredState.Waiting),
                },
                reports.Where(r => r.TaskId == "task-2").Cast<object>().ToArray(),
                "the queued round reports Queued, then Waiting once it has the gate");
        }
    }

    private static InputRequiredContext Context(string taskId, int round, A2AInputRequiredReport.Handler report) => new()
    {
        TaskId = taskId,
        TargetAgent = "researcher",
        Skill = "research",
        QuestionText = "Which quarter?",
        PrimarySessionId = Session,
        Round = round,
        Report = report,
    };

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            await Task.Delay(25);
        Assert.IsTrue(condition(), "the round never got that far");
    }

    /// <summary>Trust at Observe: the round is not autonomous, but the test never gets that far.</summary>
    private sealed class ObserveTrustStore : IAgentTrustStore
    {
        public Task<AgentTrustEntry> GetOrCreateAsync(string agentId, CancellationToken ct) =>
            Task.FromResult(new AgentTrustEntry { AgentId = agentId, Level = AgentTrustLevel.Observe });

        public Task UpdateAsync(AgentTrustEntry entry, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentTrustEntry>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AgentTrustEntry>>([]);
    }

    /// <summary>
    /// The first <see cref="AddTurnAsync"/> blocks until released — round 1 holds the session's
    /// gate inside it — later ones return at once.
    /// </summary>
    private sealed class GatedConversationMemory : IConversationMemory
    {
        private int _calls;

        public TaskCompletionSource FirstTurnEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task AddTurnAsync(string sessionId, ConversationTurn turn, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                FirstTurnEntered.TrySetResult();
                await Release.Task;
            }
        }

        public Task<IReadOnlyList<ConversationTurn>> GetTurnsAsync(string sessionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ConversationTurn>>([]);

        public Task ClearAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<string>> ListSessionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }
}
