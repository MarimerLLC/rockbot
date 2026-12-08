using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RockBot.Llm;
using RockBot.Memory;
using RockBot.Skills;
using RockBot.UserProxy;

namespace RockBot.Host.Tests;

/// <summary>
/// #893: a turn that hands its work to a subagent leaves its plan on show; the run relaying the
/// subagent's results takes it over, under the same turn id, and checks it off.
/// </summary>
[TestClass]
public class AgentLoopRunnerPlanHandOffTests
{
    [TestMethod]
    public async Task DelegatingTurnsPlan_IsCheckedOffByTheRunRelayingTheResults()
    {
        var handOffs = new PlanHandOffs();
        var events = new RecordingEventPublisher();
        var spawn = AIFunctionFactory.Create((string description) => "Spawned subagent abc123.", "spawn_subagent");

        // The user's turn: plan, hand off, acknowledge.
        var turn = CreateRunner(new ScriptedChatClient(
            new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent("c1", "plan_set",
                    new Dictionary<string, object?> { ["items"] = new[] { "Research", "Recommend" } }),
                new FunctionCallContent("c2", "spawn_subagent",
                    new Dictionary<string, object?> { ["description"] = "research it" }),
            ]),
            new ChatMessage(ChatRole.Assistant, "On it; a subagent is researching.")), handOffs, events);

        using (ToolProgressNotifier.SetContext(Context("turn-1")))
        {
            await turn.RunAsync(
                [new(ChatRole.System, "You are a test agent."), new(ChatRole.User, "Research it")],
                new ChatOptions { Tools = [spawn] }, "s1",
                enableFollowUp: false, enableCompletionEval: false, enableReasoningScaffolding: true,
                cancellationToken: CancellationToken.None);
        }

        Assert.AreEqual(2, events.Events.OfType<PlanSnapshot>().Single().Items.Count, "left on show, not cleared");
        Assert.AreEqual("turn-1", handOffs.Find("s1")?.RunId);

        // The synthesis run: uncorrelated, relays the results, checks the plan off.
        events.Events.Clear();
        var synthesis = CreateRunner(new ScriptedChatClient(
            new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent("c3", "plan_update", new Dictionary<string, object?> { ["id"] = 1, ["status"] = "completed" }),
                new FunctionCallContent("c4", "plan_update", new Dictionary<string, object?> { ["id"] = 2, ["status"] = "completed" }),
            ]),
            new ChatMessage(ChatRole.Assistant, "Here is what the research found.")), handOffs, events);

        using (ToolProgressNotifier.SetContext(Context(correlationId: null)))
        {
            await synthesis.RunAsync(
                [new(ChatRole.System, "You are a test agent."), new(ChatRole.User, "[Subagent task abc123 completed]: findings")],
                new ChatOptions(), "s1",
                enableFollowUp: false, enableCompletionEval: false, enableReasoningScaffolding: true,
                subagentSynthesis: true, cancellationToken: CancellationToken.None);
        }

        var takenOver = events.Events.OfType<PlanSnapshot>().Single();
        Assert.AreEqual("turn-1", takenOver.RunId);
        Assert.AreEqual(2, takenOver.Items.Count);
        var deltas = events.Events.OfType<PlanDelta>().ToList();
        Assert.AreEqual(2, deltas.Count);
        Assert.IsTrue(deltas.All(d => d.RunId == "turn-1" && d.Item.Status == "completed"));
        Assert.IsNull(handOffs.Find("s1"));
    }

    [TestMethod]
    public async Task NewUserTurn_SupersedesAHandedOffPlan()
    {
        var handOffs = new PlanHandOffs();
        handOffs.HandOff(new HandedOffPlan("s1", "turn-1", [new(1, "Research", "pending")]));
        var runner = CreateRunner(new ScriptedChatClient(new ChatMessage(ChatRole.Assistant, "Hello.")),
            handOffs, new RecordingEventPublisher());

        using (ToolProgressNotifier.SetContext(Context("turn-2")))
        {
            await runner.RunAsync(
                [new(ChatRole.System, "You are a test agent."), new(ChatRole.User, "Something else")],
                new ChatOptions(), "s1",
                enableFollowUp: false, enableCompletionEval: false, enableReasoningScaffolding: true,
                cancellationToken: CancellationToken.None);
        }

        Assert.IsNull(handOffs.Find("s1"));
    }

    // #921: task_create / task_update are hidden aliases of plan_set / plan_update for one release.
    [TestMethod]
    [DataRow(false, DisplayName = "native (function-invoking client)")]
    [DataRow(true, DisplayName = "the loop's own dispatch")]
    public async Task OldPlanToolNames_RunThePlanTools_UnderTheSameCallIds(bool loopDispatch)
    {
        var events = new RecordingEventPublisher();
        var model = new ScriptedChatClient(
            new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent("c1", "task_create",
                    new Dictionary<string, object?> { ["items"] = new[] { "Research", "Recommend" } }),
            ]),
            new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent("c2", "task_update", new Dictionary<string, object?> { ["id"] = 1, ["status"] = "completed" }),
            ]),
            new ChatMessage(ChatRole.Assistant, "Done."));
        var runner = CreateRunner(model, new PlanHandOffs(), events,
            loopDispatch ? new ModelBehavior { UseTextBasedToolCalling = true } : null);

        using (ToolProgressNotifier.SetContext(Context("turn-1")))
        {
            await runner.RunAsync(
                [new(ChatRole.System, "You are a test agent."), new(ChatRole.User, "Research it")],
                new ChatOptions(), "s1",
                enableFollowUp: false, enableCompletionEval: false, enableReasoningScaffolding: true,
                cancellationToken: CancellationToken.None);
        }

        var offered = model.ToolNames.First();
        CollectionAssert.Contains(offered, "plan_set");
        CollectionAssert.Contains(offered, "plan_update");
        CollectionAssert.DoesNotContain(offered, "task_create", "the old names are never offered");
        CollectionAssert.DoesNotContain(offered, "task_update", "the old names are never offered");

        // The set, then (one step left open as the run ends) the plan taken off.
        Assert.AreEqual(2, events.Events.OfType<PlanSnapshot>().First().Items.Count);
        Assert.AreEqual("completed", events.Events.OfType<PlanDelta>().Single().Item.Status);

        var results = model.LastMessages.SelectMany(m => m.Contents).OfType<FunctionResultContent>()
            .ToDictionary(r => r.CallId, r => r.Result?.ToString() ?? "");
        StringAssert.StartsWith(results["c1"], "Plan set (2 steps)");
        StringAssert.StartsWith(results["c2"], "Step 1");
    }

    // #922: the scheduled-task tools' old names are hidden aliases of the schedule tools for one release.
    [TestMethod]
    [DataRow(false, DisplayName = "native (function-invoking client)")]
    [DataRow(true, DisplayName = "the loop's own dispatch")]
    public async Task OldScheduleToolName_RunsTheScheduleTool_UnderTheSameCallId(bool loopDispatch)
    {
        var created = new List<string>();
        var createSchedule = AIFunctionFactory.Create(
            (string name) => { created.Add(name); return $"Created schedule '{name}'."; }, "create_schedule");
        var model = new ScriptedChatClient(
            new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent("c1", "schedule_task", new Dictionary<string, object?> { ["name"] = "brief" }),
            ]),
            new ChatMessage(ChatRole.Assistant, "Done."));
        var runner = CreateRunner(model, new PlanHandOffs(), new RecordingEventPublisher(),
            loopDispatch ? new ModelBehavior { UseTextBasedToolCalling = true } : null);

        using (ToolProgressNotifier.SetContext(Context("turn-1")))
        {
            await runner.RunAsync(
                [new(ChatRole.System, "You are a test agent."), new(ChatRole.User, "Brief me every morning")],
                new ChatOptions { Tools = [createSchedule] }, "s1",
                enableFollowUp: false, enableCompletionEval: false, enableReasoningScaffolding: false,
                cancellationToken: CancellationToken.None);
        }

        CollectionAssert.AreEqual(new[] { "brief" }, created);
        CollectionAssert.DoesNotContain(model.ToolNames.First(), "schedule_task", "the old name is never offered");
        var results = model.LastMessages.SelectMany(m => m.Contents).OfType<FunctionResultContent>()
            .ToDictionary(r => r.CallId, r => r.Result?.ToString() ?? "");
        StringAssert.Contains(results["c1"], "Created schedule 'brief'.");
    }

    private static ToolProgressContext Context(string? correlationId) => new()
    {
        SessionId = "s1",
        AgentName = "RockBot",
        CorrelationId = correlationId,
        ReplyTo = "user.response.RockBot",
        Source = ReplySource.Primary,
        EventsEnabled = true,
    };

    private static AgentLoopRunner CreateRunner(
        IChatClient model, PlanHandOffs handOffs, IAgentEventPublisher events, ModelBehavior? textBehavior = null)
    {
        var profileOpts = Options.Create(new AgentProfileOptions
        {
            BasePath = Path.Combine(Path.GetTempPath(), "rockbot-plan-handoff-" + Guid.NewGuid().ToString("N"))
        });
        Directory.CreateDirectory(profileOpts.Value.BasePath);
        var clock = new AgentClock(new ConfigurationBuilder().Build(), profileOpts, NullLogger<AgentClock>.Instance);
        var behavior = textBehavior ?? new ModelBehavior();
        var hostOptions = Options.Create(new AgentHostOptions());
        var workingMemory = new StubWorkingMemory();

        IChatClient client = new RockBotFunctionInvokingChatClient(model, null, null, behavior,
            new LlmCostEstimator(
                Options.Create(new LlmPricingOptions
                {
                    ConfigPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "p.json")
                }),
                NullLogger<LlmCostEstimator>.Instance),
            workingMemory, hostOptions, NullLogger.Instance);

        // With text-based tool calling the loop dispatches calls itself, so the model is not
        // wrapped in a function-invoking client.
        return new AgentLoopRunner(
            new ChatClientLlm(textBehavior is null ? client : model),
            workingMemory,
            behavior,
            new StubFeedbackStore(),
            clock,
            hostOptions,
            new StubSkillStore(),
            Array.Empty<IServiceSearchIndex>(),
            new StubConversationMemory(),
            NullLogger<AgentLoopRunner>.Instance,
            eventPublisher: events,
            planHandOffs: handOffs);
    }

    /// <summary>Returns its messages in order, then repeats the last. Records what it was sent.</summary>
    private sealed class ScriptedChatClient(params ChatMessage[] script) : IChatClient
    {
        private int _calls;

        /// <summary>The tool names offered on each request.</summary>
        public List<string[]> ToolNames { get; } = [];

        /// <summary>The messages of the latest request.</summary>
        public List<ChatMessage> LastMessages { get; private set; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            ToolNames.Add([.. options?.Tools?.Select(t => t.Name) ?? []]);
            LastMessages = [.. messages];
            var i = Math.Min(Interlocked.Increment(ref _calls) - 1, script.Length - 1);
            // A fresh copy each time: the alias rewrite edits the response's contents in place.
            return Task.FromResult(new ChatResponse(new ChatMessage(script[i].Role, [.. script[i].Contents])));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class RecordingEventPublisher : IAgentEventPublisher
    {
        private readonly Lock _gate = new();
        public List<object> Events { get; } = [];

        public Task PublishForRunAsync<T>(T evt, ToolProgressContext context, CancellationToken ct = default) where T : class
        {
            lock (_gate) Events.Add(evt);
            return Task.CompletedTask;
        }

        public Task BroadcastAsync<T>(T evt, CancellationToken ct = default) where T : class
        {
            lock (_gate) Events.Add(evt);
            return Task.CompletedTask;
        }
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

    private sealed class StubWorkingMemory : IWorkingMemory
    {
        public Task SetAsync(string key, string value, TimeSpan? ttl = null, string? category = null, IReadOnlyList<string>? tags = null) => Task.CompletedTask;
        public Task<string?> GetAsync(string key) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<WorkingMemoryEntry>> ListAsync(string? prefix = null) =>
            Task.FromResult<IReadOnlyList<WorkingMemoryEntry>>([]);
        public Task DeleteAsync(string key) => Task.CompletedTask;
        public Task ClearAsync(string? prefix = null) => Task.CompletedTask;
        public Task<IReadOnlyList<WorkingMemoryEntry>> SearchAsync(MemorySearchCriteria criteria, string? prefix = null) =>
            Task.FromResult<IReadOnlyList<WorkingMemoryEntry>>([]);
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
