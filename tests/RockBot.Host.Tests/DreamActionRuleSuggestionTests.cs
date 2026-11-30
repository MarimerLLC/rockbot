using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RockBot.Messaging;
using RockBot.UserProxy;

namespace RockBot.Host.Tests;

/// <summary>
/// #880: the dream pass that proposes autonomy rules from repeated approval decisions. It posts the
/// exact rule with its evidence, never writes a rule, and stays quiet about what it already said
/// until the pattern changes.
/// </summary>
[TestClass]
public sealed class DreamActionRuleSuggestionTests
{
    private const string AgentName = "TestBot";
    private string _dir = "";

    [TestInitialize]
    public void Setup() => _dir = Path.Combine(Path.GetTempPath(), $"rb-rule-suggestions-{Guid.NewGuid():N}");

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private string AuditPath => Path.Combine(_dir, ActionGateAudit.RelativePath);
    private string RulesPath => Path.Combine(_dir, ActionRuleStore.RelativePath);
    private string SuggestionsPath => Path.Combine(_dir, ActionRuleSuggestionStore.RelativePath);

    /// <summary>Writes <paramref name="count"/> approved todo completions from chat turns, dated <paramref name="at"/> onwards.</summary>
    private void Approvals(int count, DateTimeOffset? at = null, string prefix = "a")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AuditPath)!);
        var start = at ?? DateTimeOffset.UtcNow.AddDays(-count - 1);
        var lines = Enumerable.Range(0, count).SelectMany(i =>
        {
            var t = start.AddHours(i);
            return new[] { Line($"{prefix}{i}", "pending", t.AddMinutes(-1)), Line($"{prefix}{i}", "approved", t), Line($"{prefix}{i}", "executed", t.AddSeconds(2)) };
        });
        File.AppendAllLines(AuditPath, lines);
    }

    private static string Line(string id, string @event, DateTimeOffset at) =>
        JsonSerializer.Serialize(new
        {
            at,
            @event,
            actionId = id,
            tool = "complete_task",
            target = "todo",
            origin = "user-turn",
            sessionId = "blazor-session",
            reason = "not-asked",
            summary = "complete_task on todo (id)",
        });

    private (DreamService Service, RecordingPublisher Publisher, ActionRuleStore Rules, ActionRuleSuggestionStore Suggestions,
        DreamScheduledTaskEfficiencyTests.ScriptedLlm Llm) Arrange(DreamOptions? options = null, IMessagePublisher? publisher = null)
    {
        Directory.CreateDirectory(_dir);
        var rules = new ActionRuleStore(RulesPath);
        var suggestions = new ActionRuleSuggestionStore(SuggestionsPath);
        var recording = new RecordingPublisher();
        var llm = new DreamScheduledTaskEfficiencyTests.ScriptedLlm("{}");
        var service = new DreamService(
            new EmptyMemory(),
            [],
            llm,
            new AgentWorkSerializer(),
            new IdleMonitor(),
            new AgentClock(new ConfigurationBuilder().Build(), Options.Create(new AgentProfileOptions()),
                NullLogger<AgentClock>.Instance),
            Options.Create(options ?? new DreamOptions { Enabled = false }),
            Options.Create(new AgentProfileOptions { BasePath = _dir }),
            NullLogger<DreamService>.Instance,
            actionRuleSource: rules,
            actionRuleSuggestionStore: suggestions,
            publisher: publisher ?? recording,
            agentIdentity: new AgentIdentity(AgentName));
        return (service, recording, rules, suggestions, llm);
    }

    [TestMethod]
    public async Task Pass_PostsOneMessage_WithTheCountsAndTheExactRule()
    {
        Approvals(6);
        var (service, publisher, _, suggestions, llm) = Arrange();

        await service.RunActionRuleSuggestionPassAsync(CancellationToken.None);

        var (topic, reply) = publisher.Published.Single();
        Assert.AreEqual($"{UserProxyTopics.UserResponse}.{AgentName}", topic);
        Assert.AreEqual(WellKnownSessions.Scheduled, reply.SessionId,
            "a question for the person: scheduled-system is background detail the default chat view hides");
        Assert.AreEqual(WellKnownSessions.Scheduled, reply.Origin!.SessionId);
        Assert.AreEqual(DreamService.ActionRuleSuggestionChannel, reply.Origin!.Channel);
        StringAssert.Contains(reply.Content, "nothing has been changed");
        StringAssert.Contains(reply.Content, "You approved `complete_task` on todo 6 time(s) in the last 14 days (0 rejected), from your chat turns.");
        StringAssert.Contains(reply.Content, "Say so and I'll set: tool=complete_task server=todo origins=user-turn → auto");
        StringAssert.Contains(reply.Content, "complete_task on todo (id)");
        StringAssert.Contains(reply.Content, "Or tell me no and I won't ask again unless this changes.");
        Assert.AreEqual(0, llm.Calls.Count, "deterministic: no model call");

        var stored = (await suggestions.ListAsync()).Single();
        Assert.AreEqual(ActionRuleSuggestionStatus.Open, stored.Status);
        Assert.AreEqual(6, stored.EvidenceCount);
        Assert.AreEqual(1, stored.OfferedCount);
        StringAssert.Contains(reply.Content, stored.Id);
    }

    [TestMethod]
    public async Task Pass_NeverWritesARule()
    {
        Approvals(6);
        var (service, _, _, _, _) = Arrange();

        await service.RunActionRuleSuggestionPassAsync(CancellationToken.None);

        Assert.IsFalse(File.Exists(RulesPath), "no rules file before, none after");
    }

    [TestMethod]
    public async Task Pass_LeavesAnExistingRulesFileByteForByte()
    {
        Approvals(6);
        var (service, publisher, rules, _, _) = Arrange();
        await rules.SetAsync(new ActionRule { Id = "mine", Server = "mail", Level = ActionAutonomyLevel.Ask, Note = "mail asks" });
        var before = await File.ReadAllBytesAsync(RulesPath);
        var stamp = File.GetLastWriteTimeUtc(RulesPath);

        await service.RunActionRuleSuggestionPassAsync(CancellationToken.None);

        Assert.AreEqual(1, publisher.Published.Count, "the pass did run");
        CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(RulesPath));
        Assert.AreEqual(stamp, File.GetLastWriteTimeUtc(RulesPath));
    }

    [TestMethod]
    public async Task Pass_DoesNotRepost_OnTheNextRun()
    {
        Approvals(6);
        var (service, publisher, _, _, _) = Arrange();

        await service.RunActionRuleSuggestionPassAsync(CancellationToken.None);
        await service.RunActionRuleSuggestionPassAsync(CancellationToken.None);

        Assert.AreEqual(1, publisher.Published.Count);
    }

    [TestMethod]
    public async Task Pass_NewEvidence_WaitsForRepeatAfter()
    {
        Approvals(6);
        var (service, publisher, _, _, _) = Arrange();
        await service.RunActionRuleSuggestionPassAsync(CancellationToken.None);

        Approvals(5, DateTimeOffset.UtcNow.AddSeconds(1), "n");
        await service.RunActionRuleSuggestionPassAsync(CancellationToken.None);

        Assert.AreEqual(1, publisher.Published.Count, "offered moments ago; the default waits a week");
    }

    [TestMethod]
    public async Task Pass_Reposts_AfterAMaterialChange_AndRepeatAfter()
    {
        Approvals(6);
        var (service, publisher, _, suggestions, _) = Arrange(new DreamOptions { Enabled = false, ActionRuleSuggestionRepeatAfter = TimeSpan.Zero });
        await service.RunActionRuleSuggestionPassAsync(CancellationToken.None);
        await service.RunActionRuleSuggestionPassAsync(CancellationToken.None);
        Assert.AreEqual(1, publisher.Published.Count, "nothing new since the offer");

        Approvals(5, DateTimeOffset.UtcNow.AddSeconds(1), "n");
        await service.RunActionRuleSuggestionPassAsync(CancellationToken.None);

        Assert.AreEqual(2, publisher.Published.Count);
        StringAssert.Contains(publisher.Published[1].Reply.Content, "11 time(s)");
        Assert.AreEqual(2, (await suggestions.ListAsync()).Single().OfferedCount);
    }

    [TestMethod]
    public async Task Pass_ADeclinedSuggestion_IsNotRepeatedWithinTheWindow()
    {
        Approvals(6);
        var (service, publisher, _, suggestions, _) = Arrange(new DreamOptions { Enabled = false, ActionRuleSuggestionRepeatAfter = TimeSpan.Zero });
        await service.RunActionRuleSuggestionPassAsync(CancellationToken.None);
        var id = (await suggestions.ListAsync()).Single().Id;

        var tools = new ActionRuleTools(new ActionRuleStore(RulesPath), suggestions: suggestions);
        using (ActionGateContext.Set(ActionGateScope.ForUserMessage with { UserAskedFor = UserRequestKind.Instruction },
                   new ConsequentialActionGate(Options.Create(new AgentHostOptions()))))
            StringAssert.StartsWith(await tools.DismissRuleSuggestion(id, "I like checking these"), $"Suggestion {id} dismissed");

        Approvals(10, DateTimeOffset.UtcNow.AddSeconds(1), "n");
        await service.RunActionRuleSuggestionPassAsync(CancellationToken.None);

        Assert.AreEqual(1, publisher.Published.Count, "a no holds for the window, however many approvals follow");
        var stored = (await suggestions.ListAsync()).Single();
        Assert.AreEqual(ActionRuleSuggestionStatus.Declined, stored.Status);
        Assert.AreEqual("I like checking these", stored.DeclineReason);
        Assert.IsFalse(File.Exists(RulesPath), "declining touches no rule");
    }

    [TestMethod]
    public async Task Pass_AdoptedByTheUser_IsMarkedAndNotListed()
    {
        Approvals(6);
        var (service, _, rules, suggestions, _) = Arrange();
        await service.RunActionRuleSuggestionPassAsync(CancellationToken.None);

        await rules.SetAsync(new ActionRule { Id = "u1", Tool = "complete_task", Server = "todo", Origins = ["user-turn"], Level = ActionAutonomyLevel.Auto });
        Assert.AreEqual(0, (await suggestions.ListOpenAsync(await rules.GetCurrentAsync())).Count, "covered now, so not listed");

        await service.RunActionRuleSuggestionPassAsync(CancellationToken.None);
        Assert.AreEqual(ActionRuleSuggestionStatus.Adopted, (await suggestions.ListAsync()).Single().Status);
    }

    [TestMethod]
    public async Task Pass_Disabled_ReadsAndPostsNothing()
    {
        Approvals(6);
        var (service, publisher, _, _, _) = Arrange(new DreamOptions { Enabled = false, ActionRuleSuggestionsEnabled = false });

        await service.RunActionRuleSuggestionPassAsync(CancellationToken.None);

        Assert.AreEqual(0, publisher.Published.Count);
        Assert.IsFalse(File.Exists(SuggestionsPath), "no bookkeeping either");
    }

    [TestMethod]
    public async Task Pass_PublishFailure_IsNotMarkedOffered()
    {
        Approvals(6);
        var (failing, _, _, suggestions, _) = Arrange(publisher: new ThrowingPublisher());

        await failing.RunActionRuleSuggestionPassAsync(CancellationToken.None);
        Assert.AreEqual(0, (await suggestions.ListAsync()).Count, "nothing was sent, so nothing is recorded as offered");

        var (service, publisher, _, _, _) = Arrange();
        await service.RunActionRuleSuggestionPassAsync(CancellationToken.None);
        Assert.AreEqual(1, publisher.Published.Count, "the next run tries again");
    }

    [TestMethod]
    public async Task Pass_AnUnreadableSuggestionsFile_IsNotOverwritten()
    {
        Approvals(6);
        Directory.CreateDirectory(Path.GetDirectoryName(SuggestionsPath)!);
        // One good declined entry, one hand-edited entry that lost its required tool.
        const string file = """
            {"version":1,"suggestions":[
              {"id":"sugg-kept","tool":"send_mail","target":"mail","server":"mail","origins":["user-turn"],"level":"never",
               "kind":"tighten","status":"declined","declinedAt":"2026-11-28T00:00:00+00:00","offeredAt":"2026-11-27T00:00:00+00:00"},
              {"id":"sugg-broken","target":"todo","level":"auto","kind":"loosen","status":"open"}
            ]}
            """;
        await File.WriteAllTextAsync(SuggestionsPath, file);
        var (service, publisher, _, suggestions, _) = Arrange();

        await service.RunActionRuleSuggestionPassAsync(CancellationToken.None);

        Assert.AreEqual(0, publisher.Published.Count, "can't tell what the user declined, so offer nothing");
        Assert.AreEqual(file, await File.ReadAllTextAsync(SuggestionsPath), "the file is left for the user to fix");
        Assert.AreEqual("sugg-kept", (await suggestions.ListAsync()).Single().Id, "the readable entries still list");

        var tools = new ActionRuleTools(new ActionRuleStore(RulesPath), suggestions: suggestions);
        using (ActionGateContext.Set(ActionGateScope.ForUserMessage with { UserAskedFor = UserRequestKind.Instruction },
                   new ConsequentialActionGate(Options.Create(new AgentHostOptions()))))
            StringAssert.StartsWith(await tools.DismissRuleSuggestion("sugg-kept"), "Not changed: The rule suggestions file");
        Assert.AreEqual(file, await File.ReadAllTextAsync(SuggestionsPath));
    }

    [TestMethod]
    public void Window_IsCappedAtWhatLogRetentionKeeps()
    {
        var (capped, _, _, _, _) = Arrange(new DreamOptions
        {
            Enabled = false,
            ActionRuleSuggestionWindow = TimeSpan.FromDays(14),
            LogRetentionMaxFileAge = TimeSpan.FromDays(7),
        });
        var (uncapped, _, _, _, _) = Arrange(new DreamOptions
        {
            Enabled = false,
            ActionRuleSuggestionWindow = TimeSpan.FromDays(14),
            LogRetentionMaxFileAge = TimeSpan.Zero,
        });

        Assert.AreEqual(TimeSpan.FromDays(7), capped.ActionRuleSuggestionWindow);
        Assert.AreEqual(TimeSpan.FromDays(14), uncapped.ActionRuleSuggestionWindow, "age retention off keeps everything");
    }

    [TestMethod]
    public async Task SuggestionsFile_IsVersioned()
    {
        Approvals(6);
        var (service, _, _, _, _) = Arrange();
        await service.RunActionRuleSuggestionPassAsync(CancellationToken.None);

        var json = JsonNode.Parse(await File.ReadAllTextAsync(SuggestionsPath))!;
        Assert.AreEqual(ActionRuleSuggestionStore.CurrentVersion, (int)json["version"]!);
        var entry = json["suggestions"]![0]!;
        Assert.AreEqual("auto", (string?)entry["level"]);
        Assert.AreEqual("loosen", (string?)entry["kind"]);
        Assert.AreEqual("open", (string?)entry["status"]);
    }

    private sealed class RecordingPublisher : IMessagePublisher
    {
        public List<(string Topic, AgentReply Reply)> Published { get; } = [];

        public Task PublishAsync(string topic, MessageEnvelope envelope, CancellationToken cancellationToken = default)
        {
            Published.Add((topic, envelope.GetPayload<AgentReply>()!));
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ThrowingPublisher : IMessagePublisher
    {
        public Task PublishAsync(string topic, MessageEnvelope envelope, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("broker down");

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
