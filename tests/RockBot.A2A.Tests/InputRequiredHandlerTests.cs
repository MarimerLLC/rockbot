using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RockBot.Host;
using RockBot.Llm;
using RockBot.Memory;
using RockBot.Skills;
using RockBot.Tools;

namespace RockBot.A2A.Tests;

/// <summary>
/// #948: a round's progress reports to the dispatching wisp's step. A round that queued behind
/// another on the session (#914) reports <see cref="A2AInputRequiredState.Waiting"/> once it has
/// the gate — a queued round never shows as still waiting — and a round that stops after
/// reporting (cancelled, or its loop fails) closes with exactly one
/// <see cref="A2AInputRequiredState.Ended"/>, so the step is never left waiting on a round that
/// will not answer. The rounds run through the real handler with minimal stand-ins for its
/// heavy dependencies, so the reports under test are the only thing stubbed.
/// </summary>
[TestClass]
public sealed class InputRequiredHandlerTests
{
    private const string Session = "session/s1";
    private const string Answer = "The quarter is Q2 2026.";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [TestMethod]
    public async Task AnUnqueuedRound_ReportsWaitingThenAnswered()
    {
        var memory = new RecordingConversationMemory();
        var handler = CreateHandler(memory, new StubLlmClient(Answer));

        var reports = new List<(string TaskId, int Round, A2AInputRequiredState State)>();
        var response = await handler.HandleAsync(Context("task-1", 1, Report(reports)), CancellationToken.None);

        Assert.AreEqual(Answer, response.ResponseText, "the generated answer goes back to the agent");
        Assert.IsFalse(response.WasAutonomous, "Observe-level trust answers on the user's behalf");
        CollectionAssert.AreEqual(
            new object[] { ("task-1", 1, A2AInputRequiredState.Waiting), ("task-1", 1, A2AInputRequiredState.Answered) },
            reports.Cast<object>().ToArray(),
            "one report while answering, one closing report");
        Assert.AreEqual(2, memory.Turns.Count, "the question and the answer are both turns of the session");
    }

    [TestMethod]
    public async Task AQueuedRound_ReportsQueuedThenWaitingThenAnswered()
    {
        // Round 1 holds the session's gate inside its first AddTurnAsync; round 2 queues behind it.
        var memory = new GatedConversationMemory();
        var handler = CreateHandler(memory, new StubLlmClient(Answer));

        var first = new List<(string TaskId, int Round, A2AInputRequiredState State)>();
        var second = new List<(string TaskId, int Round, A2AInputRequiredState State)>();
        var run1 = Task.Run(() => handler.HandleAsync(Context("task-1", 1, Report(first)), CancellationToken.None));
        await memory.FirstTurnEntered.Task.WaitAsync(Wait);
        var run2 = Task.Run(() => handler.HandleAsync(Context("task-2", 1, Report(second)), CancellationToken.None));
        // Round 2 has reported: it has then entered — or is about to enter — the gate,
        // which round 1 still holds until released below.
        await WaitUntil(() => { lock (second) return second.Count >= 1; });

        memory.Release.TrySetResult();
        await run1.WaitAsync(Wait);
        await run2.WaitAsync(Wait);

        CollectionAssert.AreEqual(
            new object[] { ("task-1", 1, A2AInputRequiredState.Waiting), ("task-1", 1, A2AInputRequiredState.Answered) },
            first.Cast<object>().ToArray(),
            "the round that had the gate reports Waiting once");
        CollectionAssert.AreEqual(
            new object[]
            {
                ("task-2", 1, A2AInputRequiredState.QueuedBehindRound),
                ("task-2", 1, A2AInputRequiredState.Waiting),
                ("task-2", 1, A2AInputRequiredState.Answered),
            },
            second.Cast<object>().ToArray(),
            "the queued round reports Queued, then Waiting once it has the gate, then closes");
    }

    [TestMethod]
    public async Task ARoundCancelledInsideTheLoop_ReportsEndedOnce()
    {
        var memory = new RecordingConversationMemory();
        var handler = CreateHandler(memory, new ThrowingLlmClient(new OperationCanceledException()));

        var reports = new List<(string TaskId, int Round, A2AInputRequiredState State)>();
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => handler.HandleAsync(Context("task-1", 1, Report(reports)), CancellationToken.None));

        CollectionAssert.AreEqual(
            new object[] { ("task-1", 1, A2AInputRequiredState.Waiting), ("task-1", 1, A2AInputRequiredState.Ended) },
            reports.Cast<object>().ToArray(),
            "the round closed with exactly one Ended: nothing waits on it anymore");
    }

    [TestMethod]
    public async Task ARoundCancelledWhileQueued_ReportsQueuedThenEnded()
    {
        var memory = new GatedConversationMemory();
        var handler = CreateHandler(memory, new StubLlmClient(Answer));
        using var cts = new CancellationTokenSource();

        var first = new List<(string TaskId, int Round, A2AInputRequiredState State)>();
        var second = new List<(string TaskId, int Round, A2AInputRequiredState State)>();
        var run1 = Task.Run(() => handler.HandleAsync(Context("task-1", 1, Report(first)), CancellationToken.None));
        await memory.FirstTurnEntered.Task.WaitAsync(Wait);
        var run2 = Task.Run(() => handler.HandleAsync(Context("task-2", 1, Report(second)), cts.Token));
        await WaitUntil(() => { lock (second) return second.Count >= 1; });

        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => run2);

        CollectionAssert.AreEqual(
            new object[] { ("task-2", 1, A2AInputRequiredState.QueuedBehindRound), ("task-2", 1, A2AInputRequiredState.Ended) },
            second.Cast<object>().ToArray(),
            "the queued round closed with Ended: it never got to answer");

        memory.Release.TrySetResult();
        await run1.WaitAsync(Wait);
        CollectionAssert.AreEqual(
            new object[] { ("task-1", 1, A2AInputRequiredState.Waiting), ("task-1", 1, A2AInputRequiredState.Answered) },
            first.Cast<object>().ToArray());
    }

    [TestMethod]
    public async Task AnAlreadyCancelledRound_ReportsNothing()
    {
        // #948: the round fails at the gate's door, before its first report — the step is never
        // told of a wait that never started, and nothing closes either.
        var memory = new RecordingConversationMemory();
        var handler = CreateHandler(memory, new StubLlmClient(Answer));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var reports = new List<(string TaskId, int Round, A2AInputRequiredState State)>();
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => handler.HandleAsync(Context("task-1", 1, Report(reports)), cts.Token));

        Assert.AreEqual(0, reports.Count, "no Waiting, no Ended — the round never entered");
    }

    [TestMethod]
    public async Task AReporterThatThrows_DoesNotFailTheRound()
    {
        // #948: the reporter is the dispatcher's progress hook; a broken one must not take the
        // round's answer down with it.
        var memory = new RecordingConversationMemory();
        var handler = CreateHandler(memory, new StubLlmClient(Answer));

        var response = await handler.HandleAsync(
            Context("task-1", 1, (_, _, _, _, _) => throw new InvalidOperationException("the reporter is down")),
            CancellationToken.None);

        Assert.AreEqual(Answer, response.ResponseText, "the round still answers");
    }

    [TestMethod]
    public async Task AThrowingEndedReporter_DoesNotMaskTheRoundsCancellation()
    {
        // #948: the closing Ended report runs in the finally; a reporter that throws there must
        // not replace the exception that ended the round.
        var memory = new RecordingConversationMemory();
        var handler = CreateHandler(memory, new ThrowingLlmClient(new OperationCanceledException()));

        await Assert.ThrowsAsync<OperationCanceledException>(() => handler.HandleAsync(
            Context("task-1", 1, (_, _, _, state, _) =>
            {
                if (state == A2AInputRequiredState.Ended)
                    throw new InvalidOperationException("the reporter is down");
            }),
            CancellationToken.None));
    }

    // ── Harness ─────────────────────────────────────────────────────────────

    /// <summary>
    /// The handler with the real <see cref="AgentLoopRunner"/> and <see cref="AgentContextBuilder"/>
    /// the round runs through, over the same minimal stand-ins the handler tests in
    /// RockBot.Agent.Tests build them with.
    /// </summary>
    private static InputRequiredHandler CreateHandler(IConversationMemory conversationMemory, ILlmClient llmClient)
    {
        var agent = new AgentIdentity("rocky");
        var modelBehavior = ModelBehavior.Default;
        var profileOptions = Options.Create(new AgentProfileOptions { BasePath = Path.GetTempPath() });
        var clock = new AgentClock(new ConfigurationBuilder().Build(), profileOptions, NullLogger<AgentClock>.Instance);

        var agentLoopRunner = new AgentLoopRunner(
            llmClient,
            new StubWorkingMemory(),
            modelBehavior,
            new StubFeedbackStore(),
            clock,
            Options.Create(new AgentHostOptions()),
            new StubSkillStore(),
            Enumerable.Empty<IServiceSearchIndex>(),
            new EmptyConversationMemory(),
            NullLogger<AgentLoopRunner>.Instance);

        var profileHolder = new ProfileHolder();
        profileHolder.Update(new AgentProfile(
            Soul: new AgentProfileDocument("soul", "Test agent", [], "Test agent"),
            Directives: new AgentProfileDocument("directives", "Be helpful", [], "Be helpful")));

        var agentContextBuilder = new AgentContextBuilder(
            profileHolder, agent, new StubSystemPromptBuilder(), new StubRulesStore(), modelBehavior,
            conversationMemory, new StubLongTermMemory(), new InjectedMemoryTracker(), new StubWorkingMemory(),
            new StubSkillStore(), new SkillIndexTracker(), new SkillRecallTracker(), clock, [],
            Enumerable.Empty<IKnowledgeGraph>(), Options.Create(new KnowledgeGraphOptions()),
            Enumerable.Empty<IEmbeddingGenerator<string, Embedding<float>>>(),
            NullLogger<AgentContextBuilder>.Instance);

        return new InputRequiredHandler(
            agentLoopRunner,
            agentContextBuilder,
            llmClient,
            agent,
            new StubWorkingMemory(),
            new MemoryTools(new StubLongTermMemory(), llmClient, profileOptions, NullLogger<MemoryTools>.Instance),
            new StubSkillStore(),
            new StubToolRegistry(),
            new RulesTools(new StubRulesStore(), clock, NullLogger<RulesTools>.Instance),
            new ToolGuideTools([], NullLogger<ToolGuideTools>.Instance),
            conversationMemory,
            new ObserveTrustStore(),
            new AgentNameHolder(),
            NullLogger<InputRequiredHandler>.Instance);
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

    private static A2AInputRequiredReport.Handler Report(List<(string TaskId, int Round, A2AInputRequiredState State)> reports) =>
        (taskId, _, round, state, _) =>
        {
            lock (reports) reports.Add((taskId, round, state));
        };

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            await Task.Delay(25);
        Assert.IsTrue(condition(), "the round never got that far");
    }

    // ── Fakes ───────────────────────────────────────────────────────────────

    /// <summary>Trust at Observe: the round is answered on the user's behalf, not autonomously.</summary>
    private sealed class ObserveTrustStore : IAgentTrustStore
    {
        public Task<AgentTrustEntry> GetOrCreateAsync(string agentId, CancellationToken ct) =>
            Task.FromResult(new AgentTrustEntry { AgentId = agentId, Level = AgentTrustLevel.Observe });

        public Task UpdateAsync(AgentTrustEntry entry, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentTrustEntry>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AgentTrustEntry>>([]);
    }

    /// <summary>Records the turns of a round: the synthetic question and the answer.</summary>
    private sealed class RecordingConversationMemory : IConversationMemory
    {
        public List<ConversationTurn> Turns { get; } = [];

        public Task AddTurnAsync(string sessionId, ConversationTurn turn, CancellationToken cancellationToken = default)
        {
            lock (Turns) Turns.Add(turn);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ConversationTurn>> GetTurnsAsync(string sessionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ConversationTurn>>([]);

        public Task ClearAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<string>> ListSessionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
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

    /// <summary>The conversation memory the runner itself uses; these rounds read no turns from it.</summary>
    private sealed class EmptyConversationMemory : IConversationMemory
    {
        public Task AddTurnAsync(string sessionId, ConversationTurn turn, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<ConversationTurn>> GetTurnsAsync(string sessionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ConversationTurn>>([]);

        public Task ClearAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<string>> ListSessionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }

    /// <summary>Returns the same plain answer to every call: no tool calls, so the loop stops.</summary>
    private sealed class StubLlmClient(string responseText) : ILlmClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, responseText)));

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ModelTier tier,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            GetResponseAsync(messages, options, cancellationToken);
    }

    /// <summary>Fails every LLM call with the given exception, as a cancelled round's loop does.</summary>
    private sealed class ThrowingLlmClient(Exception failure) : ILlmClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromException<ChatResponse>(failure);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ModelTier tier,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromException<ChatResponse>(failure);
    }

    private sealed class StubWorkingMemory : IWorkingMemory
    {
        public Task SetAsync(string key, string value, TimeSpan? ttl = null,
            string? category = null, IReadOnlyList<string>? tags = null) => Task.CompletedTask;
        public Task<string?> GetAsync(string key) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<WorkingMemoryEntry>> ListAsync(string? prefix = null) =>
            Task.FromResult<IReadOnlyList<WorkingMemoryEntry>>([]);
        public Task<IReadOnlyList<WorkingMemoryEntry>> SearchAsync(MemorySearchCriteria criteria, string? prefix = null) =>
            Task.FromResult<IReadOnlyList<WorkingMemoryEntry>>([]);
        public Task DeleteAsync(string key) => Task.CompletedTask;
        public Task ClearAsync(string? prefix = null) => Task.CompletedTask;
    }

    private sealed class StubSkillStore : ISkillStore
    {
        public Task SaveAsync(Skill skill) => Task.CompletedTask;
        public Task<Skill?> GetAsync(string name) => Task.FromResult<Skill?>(null);
        public Task<IReadOnlyList<Skill>> ListAsync() => Task.FromResult<IReadOnlyList<Skill>>([]);
        public Task DeleteAsync(string name) => Task.CompletedTask;
        public Task<IReadOnlyList<Skill>> SearchAsync(string query, int maxResults = 5, CancellationToken ct = default, float[]? queryEmbedding = null) =>
            Task.FromResult<IReadOnlyList<Skill>>([]);
    }

    private sealed class StubLongTermMemory : ILongTermMemory
    {
        public Task SaveAsync(MemoryEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<MemoryEntry>> SearchAsync(MemorySearchCriteria criteria, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MemoryEntry>>([]);
        public Task<MemoryEntry?> GetAsync(string id, CancellationToken cancellationToken = default) => Task.FromResult<MemoryEntry?>(null);
        public Task DeleteAsync(string id, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> ListTagsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<string>> ListCategoriesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }

    private sealed class StubRulesStore : IRulesStore
    {
        public IReadOnlyList<string> Rules => [];
        public Task<IReadOnlyList<string>> ListAsync() => Task.FromResult<IReadOnlyList<string>>([]);
        public Task AddAsync(string rule) => Task.CompletedTask;
        public Task RemoveAsync(string rule) => Task.CompletedTask;
    }

    private sealed class StubSystemPromptBuilder : ISystemPromptBuilder
    {
        public string Build(AgentProfile profile, AgentIdentity identity) => "You are a test agent.";
    }

    private sealed class StubFeedbackStore : IFeedbackStore
    {
        public Task AppendAsync(FeedbackEntry entry, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<FeedbackEntry>> GetBySessionAsync(string sessionId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<FeedbackEntry>>([]);
        public Task<IReadOnlyList<FeedbackEntry>> QueryRecentAsync(DateTimeOffset since, int maxResults, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<FeedbackEntry>>([]);
    }

    private sealed class StubToolRegistry : IToolRegistry
    {
        public IReadOnlyList<ToolRegistration> GetTools() => [];
        public IToolExecutor? GetExecutor(string toolName) => null;
        public void Register(ToolRegistration registration, IToolExecutor executor) { }
        public bool Unregister(string toolName) => false;
    }
}
