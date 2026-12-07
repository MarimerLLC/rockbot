using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RockBot.Host;
using RockBot.Llm;
using RockBot.Memory;
using RockBot.Skills;

namespace RockBot.Host.Tests;

/// <summary>
/// Covers <see cref="AgentContextBuilder.ResetInjectionState"/> (issue #909). A scheduled task
/// reuses its <c>patrol/{name}</c> session id on every fire and starts each fire with an empty
/// context. Without a reset, the per-session injection trackers suppress the skill index, the
/// recalled skills and the recalled memories on every fire after the first.
/// </summary>
[TestClass]
public class AgentContextBuilderInjectionResetTests
{
    private const string PatrolSession = "patrol/inbox-sweep";

    // Long enough to clear ShortMessageHeuristics.UserMessageCharThreshold so recall runs.
    private const string TaskDescription =
        "Go through the inbox, archive newsletters and flag anything from a client that needs a reply today.";

    private static readonly Skill EmailSkill = new(
        "email-handling", "Rules for triaging the inbox.", "Archive newsletters. Never delete client mail.",
        DateTimeOffset.UtcNow);

    private static readonly MemoryEntry ClientMemory = new(
        "mem-1", "Acme Corp is a client.", "people", [], DateTimeOffset.UtcNow);

    [TestMethod]
    public async Task SecondBuild_WithoutReset_SuppressesWhatTheFirstInjected()
    {
        // Pins the per-session behaviour user sessions rely on: their history still holds it.
        var builder = BuildBuilder();

        await BuildPatrolAsync(builder, PatrolSession);
        var second = await BuildPatrolAsync(builder, PatrolSession);

        Assert.IsNull(Find(second, "Available skills"));
        Assert.IsNull(Find(second, $"Skill: {EmailSkill.Name}"));
        Assert.IsNull(Find(second, ClientMemory.Content));
    }

    [TestMethod]
    public async Task SecondBuild_AfterReset_InjectsSkillIndexSkillAndMemoryAgain()
    {
        var builder = BuildBuilder();

        var first = await BuildPatrolAsync(builder, PatrolSession);
        builder.ResetInjectionState(PatrolSession);
        var second = await BuildPatrolAsync(builder, PatrolSession);

        foreach (var messages in new[] { first, second })
        {
            Assert.IsNotNull(Find(messages, "Available skills"), "skill index");
            Assert.IsNotNull(Find(messages, $"Skill: {EmailSkill.Name}"), "recalled skill body");
            Assert.IsNotNull(Find(messages, ClientMemory.Content), "recalled long-term memory");
        }
    }

    [TestMethod]
    public async Task Reset_OnlyAffectsTheGivenSession()
    {
        var builder = BuildBuilder();
        const string other = "patrol/other-task";

        await BuildPatrolAsync(builder, PatrolSession);
        await BuildPatrolAsync(builder, other);
        builder.ResetInjectionState(PatrolSession);
        var otherAgain = await BuildPatrolAsync(builder, other);

        Assert.IsNull(Find(otherAgain, "Available skills"));
        Assert.IsNull(Find(otherAgain, $"Skill: {EmailSkill.Name}"));
        Assert.IsNull(Find(otherAgain, ClientMemory.Content));
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    /// <summary>Builds context the way <c>ScheduledTaskHandler</c> does.</summary>
    private static Task<List<ChatMessage>> BuildPatrolAsync(AgentContextBuilder builder, string sessionId) =>
        builder.BuildAsync(sessionId, TaskDescription, CancellationToken.None, workingMemoryNamespace: sessionId);

    private static string? Find(IEnumerable<ChatMessage> messages, string fragment) =>
        messages.FirstOrDefault(m => m.Role == ChatRole.System && m.Text is { } t
            && t.Contains(fragment, StringComparison.Ordinal))?.Text;

    private static AgentContextBuilder BuildBuilder()
    {
        var profileHolder = new ProfileHolder();
        var doc = new AgentProfileDocument("soul", null, [], "I am a test agent.");
        profileHolder.Update(new AgentProfile(doc, doc));

        var agentProfileOptions = Options.Create(new AgentProfileOptions
        {
            BasePath = Path.Combine(Path.GetTempPath(), "rockbot-injectionreset-test-" + Guid.NewGuid().ToString("N"))
        });
        Directory.CreateDirectory(agentProfileOptions.Value.BasePath);

        var clock = new AgentClock(
            new ConfigurationBuilder().Build(),
            agentProfileOptions,
            NullLoggerFactory.Instance.CreateLogger<AgentClock>());

        return new AgentContextBuilder(
            profileHolder: profileHolder,
            agent: new AgentIdentity("TestBot"),
            promptBuilder: new DefaultSystemPromptBuilder(profileHolder, new AgentNameHolder(), Options.Create(new AgentProfileOptions())),
            rulesStore: new StubRulesStore(),
            modelBehavior: ModelBehavior.Default,
            conversationMemory: new StubConversationMemory(),
            longTermMemory: new StubLongTermMemory(),
            injectedMemoryTracker: new InjectedMemoryTracker(),
            workingMemory: new StubWorkingMemory(),
            skillStore: new StubSkillStore(),
            skillIndexTracker: new SkillIndexTracker(),
            skillRecallTracker: new SkillRecallTracker(),
            clock: clock,
            serviceSearchIndexProviders: [],
            knowledgeGraphProviders: [],
            knowledgeGraphOptions: Options.Create(new KnowledgeGraphOptions()),
            embeddingGenerators: [],
            logger: NullLogger<AgentContextBuilder>.Instance);
    }

    // ── Stubs ────────────────────────────────────────────────────────────────

    private sealed class StubSkillStore : ISkillStore
    {
        public Task SaveAsync(Skill skill) => Task.CompletedTask;
        public Task<Skill?> GetAsync(string name) => Task.FromResult<Skill?>(null);
        public Task<IReadOnlyList<Skill>> ListAsync() => Task.FromResult<IReadOnlyList<Skill>>([EmailSkill]);
        public Task DeleteAsync(string name) => Task.CompletedTask;

        public Task<IReadOnlyList<Skill>> SearchAsync(
            string query, int maxResults, CancellationToken cancellationToken = default, float[]? queryEmbedding = null) =>
            Task.FromResult<IReadOnlyList<Skill>>([EmailSkill]);
    }

    /// <summary>Returns <see cref="ClientMemory"/> for the general recall search only.</summary>
    private sealed class StubLongTermMemory : ILongTermMemory
    {
        public Task SaveAsync(MemoryEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<MemoryEntry>> SearchAsync(MemorySearchCriteria criteria, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MemoryEntry>>(
                criteria.Category is null && criteria.Query is not null ? [ClientMemory] : []);

        public Task<MemoryEntry?> GetAsync(string id, CancellationToken cancellationToken = default) =>
            Task.FromResult<MemoryEntry?>(null);

        public Task DeleteAsync(string id, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<string>> ListTagsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<string>> ListCategoriesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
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

    private sealed class StubRulesStore : IRulesStore
    {
        public IReadOnlyList<string> Rules => [];
        public Task<IReadOnlyList<string>> ListAsync() => Task.FromResult<IReadOnlyList<string>>([]);
        public Task AddAsync(string rule) => Task.CompletedTask;
        public Task RemoveAsync(string rule) => Task.CompletedTask;
    }
}
