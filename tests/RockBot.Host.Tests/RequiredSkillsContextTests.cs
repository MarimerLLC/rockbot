using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Host;
using RockBot.Tools;

namespace RockBot.Host.Tests;

/// <summary>
/// #910: the first call to a guide's tools loads the skills the guide requires, once per run,
/// whatever started the run, and keeps them loaded while those tools are used.
/// </summary>
[TestClass]
public class RequiredSkillsContextTests
{
    private static Skill S(string name, params string[] requires) =>
        new(name, $"{name} summary", $"# {name}\nrules of {name}", DateTimeOffset.UtcNow,
            Requires: requires.Length > 0 ? requires : null);

    private static SkillBodyApplierTests.InMemorySkillStore Store(params Skill[] skills)
    {
        var store = new SkillBodyApplierTests.InMemorySkillStore();
        foreach (var s in skills)
            store.SaveAsync(s).GetAwaiter().GetResult();
        return store;
    }

    private static RequiredSkillsContext.State NewState(ISkillStore store, params IToolSkillProvider[] providers) =>
        new(store, new ToolGuideResolver(providers), NullLogger.Instance, "session-1");

    private static Dictionary<string, object?> Args(params (string Key, object? Value)[] args) =>
        args.ToDictionary(a => a.Key, a => a.Value);

    private static List<string> LoadedNames(IEnumerable<ChatMessage> notes) =>
        notes.Select(n => AgentLoopRunner.TryExtractLoadedSkillName(n, out var name) ? name : null)
             .OfType<string>()
             .ToList();

    private static SkillBodyApplierTests.InMemorySkillStore EmailStore() =>
        Store(S("mcp/adjutant", "email-handling"), S("email-handling"));

    [TestMethod]
    public async Task McpInvokeTool_LoadsTheRequiredSkill()
    {
        var state = NewState(EmailStore());

        await state.ObserveAsync("mcp_invoke_tool", Args(("server_name", "adjutant"), ("tool_name", "search_emails")));

        var notes = state.TakePending();
        CollectionAssert.AreEqual(new[] { "email-handling" }, LoadedNames(notes));
        StringAssert.Contains(notes[0].Text, "rules of email-handling");
        StringAssert.Contains(notes[0].Text, "'mcp/adjutant' requires it");
        Assert.AreEqual(ChatRole.System, notes[0].Role);
    }

    [TestMethod]
    public async Task TypedMcpTool_LoadsTheRequiredSkill()
    {
        var state = NewState(EmailStore());

        await state.ObserveAsync("adjutant__search_emails", Args(("query", "from:bob")));

        CollectionAssert.AreEqual(new[] { "email-handling" }, LoadedNames(state.TakePending()));
    }

    [TestMethod]
    public async Task ServerName_IsMatchedCaseInsensitively()
    {
        var state = NewState(EmailStore());

        await state.ObserveAsync("mcp_get_service_details", Args(("server_name", "Adjutant")));

        CollectionAssert.AreEqual(new[] { "email-handling" }, LoadedNames(state.TakePending()));
    }

    [TestMethod]
    public async Task SecondCall_DoesNotLoadItAgain()
    {
        var state = NewState(EmailStore());

        await state.ObserveAsync("adjutant__search_emails", null);
        state.TakePending();
        await state.ObserveAsync("adjutant__get_email", null);

        Assert.AreEqual(0, state.TakePending().Count);
    }

    [TestMethod]
    public async Task SkillAlreadyInContext_IsNotLoadedAgain()
    {
        var state = NewState(EmailStore());
        state.Seed([new ChatMessage(ChatRole.System, "Skill: email-handling\n# already recalled")]);

        await state.ObserveAsync("adjutant__search_emails", null);

        Assert.AreEqual(0, state.TakePending().Count);
    }

    [TestMethod]
    public async Task UnrelatedTool_LoadsNothing()
    {
        var state = NewState(EmailStore());

        await state.ObserveAsync("search_memory", Args(("query", "adjutant")));
        await state.ObserveAsync("mcp_invoke_tool", Args(("server_name", "todo"), ("tool_name", "list")));

        Assert.AreEqual(0, state.TakePending().Count);
    }

    [TestMethod]
    public async Task GetSkill_OfAGuide_LoadsWhatItRequires()
    {
        var state = NewState(EmailStore());

        await state.ObserveAsync("get_skill", Args(("name", "mcp/adjutant")));

        CollectionAssert.AreEqual(new[] { "email-handling" }, LoadedNames(state.TakePending()));
    }

    [TestMethod]
    public async Task NestedCallOfABatchTool_LoadsTheRequiredSkill()
    {
        var state = NewState(EmailStore());

        await state.ObserveAsync("spawn_wisps", Args(("wisps", "[]")),
            [new LoopToolCall("mcp_invoke_tool", "server_name=adjutant, tool_name=search_emails", true)]);

        CollectionAssert.AreEqual(new[] { "email-handling" }, LoadedNames(state.TakePending()));
    }

    [TestMethod]
    public async Task SubSkillOfTheServer_CountsAsItsGuide()
    {
        var state = NewState(Store(S("mcp/adjutant"), S("mcp/adjutant/mail", "email-handling"), S("email-handling")));

        await state.ObserveAsync("adjutant__search_emails", null);

        CollectionAssert.AreEqual(new[] { "email-handling" }, LoadedNames(state.TakePending()));
    }

    [TestMethod]
    public async Task NonMcpToolGroup_LoadsWhatItsGuideRequires()
    {
        var provider = new GuideProvider("files", ["file_*", "analyze_file"]);
        var state = NewState(Store(S("files", "file-naming"), S("file-naming")), provider);

        await state.ObserveAsync("file_write", Args(("path", "a.txt")));

        CollectionAssert.AreEqual(new[] { "file-naming" }, LoadedNames(state.TakePending()));
    }

    [TestMethod]
    public async Task MissingRequiredSkill_IsReportedOnce()
    {
        var state = NewState(Store(S("mcp/adjutant", "email-handling")));

        await state.ObserveAsync("adjutant__search_emails", null);
        var notes = state.TakePending();

        Assert.AreEqual(1, notes.Count);
        StringAssert.Contains(notes[0].Text, "'mcp/adjutant' requires 'email-handling', which does not exist");
        Assert.AreEqual(0, LoadedNames(notes).Count, "A missing-skill note is not a skill body.");

        await state.ObserveAsync("adjutant__get_email", null);
        Assert.AreEqual(0, state.TakePending().Count);
    }

    [TestMethod]
    public async Task Loading_TouchesLastUsed()
    {
        var store = EmailStore();
        var state = NewState(store);

        await state.ObserveAsync("adjutant__search_emails", null);

        Assert.IsNotNull((await store.GetAsync("email-handling"))!.LastUsedAt);
    }

    [TestMethod]
    public async Task RefreshNames_CoverTheGuideAndItsRequiredSkills()
    {
        var state = NewState(EmailStore());
        Assert.AreEqual(0, state.RefreshNamesFor("adjutant__search_emails", null).Count);

        await state.ObserveAsync("adjutant__search_emails", null);

        CollectionAssert.AreEquivalent(new[] { "mcp/adjutant", "email-handling" },
            state.RefreshNamesFor("mcp_invoke_tool", Args(("server_name", "adjutant"))).ToArray());
        Assert.AreEqual(0, state.RefreshNamesFor("web_search", null).Count);
    }

    [TestMethod]
    public async Task AfterUnload_TheNextCallLoadsItAgain()
    {
        var state = NewState(EmailStore());
        await state.ObserveAsync("adjutant__search_emails", null);
        state.TakePending();

        state.MarkUnloaded("email-handling");
        await state.ObserveAsync("adjutant__get_email", null);

        CollectionAssert.AreEqual(new[] { "email-handling" }, LoadedNames(state.TakePending()));
    }

    [TestMethod]
    public async Task AfterUnload_ASubSkillsRequirementLoadsAgainToo()
    {
        var state = NewState(Store(S("mcp/adjutant"), S("mcp/adjutant/mail", "email-handling"), S("email-handling")));
        await state.ObserveAsync("adjutant__search_emails", null);
        state.TakePending();

        state.MarkUnloaded("email-handling");
        await state.ObserveAsync("adjutant__get_email", null);

        CollectionAssert.AreEqual(new[] { "email-handling" }, LoadedNames(state.TakePending()));
    }

    [TestMethod]
    public async Task AggregatorInvokeTool_LoadsTheDownstreamServersRequirements()
    {
        var state = NewState(EmailStore());
        var inner = System.Text.Json.JsonDocument.Parse("""{"serverName":"adjutant","toolName":"search_emails"}""").RootElement;

        await state.ObserveAsync("mcp_invoke_tool",
            Args(("server_name", "mcp-aggregator"), ("tool_name", "invoke_tool"), ("arguments", inner)));

        CollectionAssert.AreEqual(new[] { "email-handling" }, LoadedNames(state.TakePending()));
    }

    [TestMethod]
    public async Task AggregatorTypedTool_LoadsTheDownstreamServersRequirements()
    {
        var state = NewState(EmailStore());

        await state.ObserveAsync("mcp-aggregator__adjutant__search_emails", null);

        CollectionAssert.AreEqual(new[] { "email-handling" }, LoadedNames(state.TakePending()));
    }

    [TestMethod]
    public async Task AggregatorCall_InANestedCallSummary_IsUnwrapped()
    {
        var state = NewState(EmailStore());

        await state.ObserveAsync("spawn_wisps", null,
            [new LoopToolCall("mcp_invoke_tool",
                """{"server_name":"mcp-aggregator","tool_name":"invoke_tool","arguments":{"serverName":"adjutant"}}""", true)]);

        CollectionAssert.AreEqual(new[] { "email-handling" }, LoadedNames(state.TakePending()));
    }

    [TestMethod]
    public async Task GuideLinkedLaterInTheRun_LoadsItsRequirementsOnTheNextCall()
    {
        var store = Store(S("mcp/adjutant"), S("email-handling"));
        var state = NewState(store);

        await state.ObserveAsync("adjutant__search_emails", null);
        Assert.AreEqual(0, state.TakePending().Count);

        await store.SaveAsync(S("mcp/adjutant", "email-handling"));   // set_skill_requires mid-run
        await state.ObserveAsync("adjutant__move_email", null);

        CollectionAssert.AreEqual(new[] { "email-handling" }, LoadedNames(state.TakePending()));
    }

    [TestMethod]
    public void Aging_LeavesPinnedTaskSkillsLoaded()
    {
        var loaded = new LoadedSkillsContext.State();
        var pinned = new ChatMessage(ChatRole.System,
            RequiredSkillFraming.Wrap(S("briefing-format"), "the scheduled task 'brief'", pinned: true));
        var messages = new List<ChatMessage> { new(ChatRole.System, "prompt"), pinned };

        var removed = 0;
        for (var i = 0; i < 10; i++)
            removed += AgentLoopRunner.RegisterAndAgeSkillBodies(messages, loaded, "web_search", null,
                unloadAfter: 2, NullLogger.Instance);

        Assert.AreEqual(0, removed);
        Assert.IsTrue(messages.Contains(pinned));
        Assert.IsTrue(AgentLoopRunner.TryExtractLoadedSkillName(pinned, out var name) && name == "briefing-format",
            "still recognised as loaded, so it isn't injected a second time");
    }

    [TestMethod]
    public void Aging_UnloadsEveryCopyOfABody()
    {
        var loaded = new LoadedSkillsContext.State();
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "Skill: email-handling\nfirst copy"),
            new(ChatRole.User, "go"),
            new(ChatRole.System, "Skill: email-handling\nsecond copy"),
        };

        var removed = 0;
        for (var i = 0; i < 5; i++)
            removed += AgentLoopRunner.RegisterAndAgeSkillBodies(messages, loaded, "web_search", null,
                unloadAfter: 2, NullLogger.Instance);

        Assert.AreEqual(2, removed);
        Assert.AreEqual(1, messages.Count);
    }

    [TestMethod]
    public void DropDuplicateSkillBodies_KeepsTheFirstCopy()
    {
        var first = new ChatMessage(ChatRole.System, "Skill: email-handling\noriginal");
        var messages = new List<ChatMessage>
        {
            first,
            new(ChatRole.User, "go"),
            new(ChatRole.System, "Skill: email-handling\n[Required skill]\n\nre-loaded"),
            new(ChatRole.System, "Skill: other\nbody"),
        };

        AgentLoopRunner.DropDuplicateSkillBodies(messages);

        Assert.AreEqual(3, messages.Count);
        Assert.AreSame(first, messages[0]);
    }

    [TestMethod]
    public async Task SeedAfterAPass_BodyBackInContext_IsNotLoadedAgain()
    {
        var state = NewState(EmailStore());
        await state.ObserveAsync("adjutant__search_emails", null);
        state.TakePending();
        state.MarkUnloaded("email-handling");

        // Next pass: the outer list still holds the body the inner loop aged out.
        state.Seed([new ChatMessage(ChatRole.System, "Skill: email-handling\nbody")]);
        await state.ObserveAsync("adjutant__get_email", null);

        Assert.AreEqual(0, state.TakePending().Count);
    }

    [TestMethod]
    public void ContextNoteChatClient_PlacesPendingSkillsAfterTheLastMessage()
    {
        var root = new ChatMessage(ChatRole.System, "system prompt");
        var toolResult = new ChatMessage(ChatRole.Tool, "result");
        var stash = new AgentLoopStashContext.State { SessionId = "s", NoteRoot = root };
        var state = NewState(EmailStore());
        state.ObserveAsync("adjutant__search_emails", null).GetAwaiter().GetResult();

        using var stashScope = AgentLoopStashContext.Set(stash);
        using var requiredScope = RequiredSkillsContext.Set(state);
        var sent = ContextNoteChatClient.WithNotes([root, new ChatMessage(ChatRole.User, "go"), toolResult]).ToList();

        Assert.AreEqual(4, sent.Count);
        Assert.AreSame(toolResult, sent[2]);
        Assert.IsTrue(AgentLoopRunner.TryExtractLoadedSkillName(sent[3], out var name));
        Assert.AreEqual("email-handling", name);

        // The note stays at that position on later requests and is not added twice.
        var next = ContextNoteChatClient.WithNotes(
            [root, new ChatMessage(ChatRole.User, "go"), toolResult, new ChatMessage(ChatRole.Assistant, "more")]).ToList();
        Assert.AreEqual(5, next.Count);
        Assert.AreSame(sent[3], next[3]);
    }

    [TestMethod]
    public void Aging_RefreshKeepsRequiredBodies_AndUnloadsPlacedNotes()
    {
        var anchor = new ChatMessage(ChatRole.Tool, "result");
        var note = new ChatMessage(ChatRole.System, "Skill: email-handling\n[Required skill]\n\nrules");
        var placed = new List<ContextNotes.Placed> { new(anchor, note) };
        var loaded = new LoadedSkillsContext.State();
        var messages = new List<ChatMessage> { new(ChatRole.System, "prompt"), anchor };
        var required = NewState(EmailStore());
        required.Seed([note]);

        // Kept while the guide's tools are in use.
        for (var i = 0; i < 6; i++)
        {
            AgentLoopRunner.RegisterAndAgeSkillBodies(messages, loaded, "adjutant__search_emails", null,
                unloadAfter: 2, NullLogger.Instance, refresh: ["email-handling"], placedNotes: placed,
                requiredSkills: required);
        }
        Assert.AreEqual(1, placed.Count);

        // Unloaded once the work moves on, and free to load again.
        var removed = 0;
        for (var i = 0; i < 4; i++)
        {
            removed += AgentLoopRunner.RegisterAndAgeSkillBodies(messages, loaded, "web_search", null,
                unloadAfter: 2, NullLogger.Instance, placedNotes: placed, requiredSkills: required);
        }
        Assert.AreEqual(1, removed);
        Assert.AreEqual(0, placed.Count);
        Assert.IsFalse(required.IsLoaded("email-handling"));
    }

    private sealed class GuideProvider(string name, IReadOnlyList<string> toolNames) : IToolSkillProvider
    {
        public string Name => name;
        public string Summary => name;
        public string GetDocument() => name;
        public IReadOnlyList<string> ToolNames => toolNames;
    }
}
