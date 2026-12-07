using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RockBot.Messaging;
using RockBot.UserProxy;

namespace RockBot.Host.Tests;

/// <summary>
/// #910: the dream's task domain-rules check. Its gate is recorded only once everything the model
/// found was posted, and a broken link that was fixed is reported again if it breaks again.
/// </summary>
[TestClass]
public sealed class DreamTaskDomainRulesTests
{
    private const string Finding = """
        { "findings": [ { "task": "patrol", "text": "Never archive mail from Kelly.",
          "targetSkill": "email-handling", "newSkill": false, "reason": "domain rule" } ] }
        """;

    private string _dir = "";

    [TestInitialize]
    public void Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"rb-task-domain-rules-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private static ScheduledTask Patrol() =>
        new("patrol", "0 * * * *", "Patrol.", DateTimeOffset.UtcNow, Directive: "- Never archive mail from Kelly.");

    private DreamService Service(
        ISkillStore skills, IScheduledTaskStore tasks, ILlmClient llm, IMessagePublisher publisher) =>
        new(new EmptyMemory(), [skills], llm, new AgentWorkSerializer(), new IdleMonitor(),
            new AgentClock(new ConfigurationBuilder().Build(), Options.Create(new AgentProfileOptions()),
                NullLogger<AgentClock>.Instance),
            Options.Create(new DreamOptions { Enabled = false }),
            Options.Create(new AgentProfileOptions { BasePath = _dir }),
            NullLogger<DreamService>.Instance,
            scheduledTaskStore: tasks,
            publisher: publisher,
            agentIdentity: new AgentIdentity("TestBot"));

    private static async Task<SkillBodyApplierTests.InMemorySkillStore> Skills(params Skill[] skills)
    {
        var store = new SkillBodyApplierTests.InMemorySkillStore();
        foreach (var s in skills)
            await store.SaveAsync(s);
        return store;
    }

    private static Skill S(string name, params string[] requires) =>
        new(name, "summary", "content", DateTimeOffset.UtcNow, Requires: requires.Length > 0 ? requires : null);

    [TestMethod]
    public async Task FailedPost_IsAskedAgainNextCycle_ThenPostedOnce()
    {
        var skills = await Skills(S("email-handling"));
        var tasks = new SkillRequiresTests.InMemoryTaskStore(Patrol());
        var llm = new DreamScheduledTaskEfficiencyTests.ScriptedLlm(Finding);
        var failing = new Publisher { Fail = true };

        await Service(skills, tasks, llm, failing).RunTaskDomainRulesPassAsync(CancellationToken.None);
        Assert.AreEqual(0, failing.Published.Count);

        var working = new Publisher();
        await Service(skills, tasks, llm, working).RunTaskDomainRulesPassAsync(CancellationToken.None);
        Assert.AreEqual(2, llm.Calls.Count, "the failed post did not settle the gate");
        StringAssert.Contains(working.Published.Single().Content, "Never archive mail from Kelly.");

        await Service(skills, tasks, llm, working).RunTaskDomainRulesPassAsync(CancellationToken.None);
        Assert.AreEqual(2, llm.Calls.Count, "unchanged inputs after a successful post cost no LLM call");
        Assert.AreEqual(1, working.Published.Count);
    }

    [TestMethod]
    public async Task FixedBrokenLink_IsReportedAgainWhenItBreaksAgain()
    {
        var tasks = new SkillRequiresTests.InMemoryTaskStore();
        var llm = new DreamScheduledTaskEfficiencyTests.ScriptedLlm("""{ "findings": [] }""");
        var publisher = new Publisher();

        var broken = await Skills(S("mcp/adjutant", "email-rules"));
        await Service(broken, tasks, llm, publisher).RunTaskDomainRulesPassAsync(CancellationToken.None);
        await Service(broken, tasks, llm, publisher).RunTaskDomainRulesPassAsync(CancellationToken.None);
        Assert.AreEqual(1, publisher.Published.Count, "a broken link is reported once while it stays broken");

        var fixedUp = await Skills(S("mcp/adjutant", "email-rules"), S("email-rules"));
        await Service(fixedUp, tasks, llm, publisher).RunTaskDomainRulesPassAsync(CancellationToken.None);
        Assert.AreEqual(1, publisher.Published.Count);

        await Service(broken, tasks, llm, publisher).RunTaskDomainRulesPassAsync(CancellationToken.None);
        Assert.AreEqual(2, publisher.Published.Count, "broken again after a fix: reported again");
        StringAssert.Contains(publisher.Published[1].Content, "skill 'mcp/adjutant' requires 'email-rules'");
    }

    private sealed class Publisher : IMessagePublisher
    {
        public bool Fail { get; init; }
        public List<AgentReply> Published { get; } = [];

        public Task PublishAsync(string topic, MessageEnvelope envelope, CancellationToken cancellationToken = default)
        {
            if (Fail)
                throw new InvalidOperationException("broker down");
            Published.Add(envelope.GetPayload<AgentReply>()!);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class IdleMonitor : IUserActivityMonitor
    {
        public void RecordActivity() { }
        public bool IsUserActive(TimeSpan idleThreshold) => false;
    }

    private sealed class EmptyMemory : ILongTermMemory
    {
        public Task SaveAsync(MemoryEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<MemoryEntry>> SearchAsync(MemorySearchCriteria criteria, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MemoryEntry>>([]);
        public Task<MemoryEntry?> GetAsync(string id, CancellationToken cancellationToken = default) =>
            Task.FromResult<MemoryEntry?>(null);
        public Task DeleteAsync(string id, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> ListTagsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<string>> ListCategoriesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }
}
