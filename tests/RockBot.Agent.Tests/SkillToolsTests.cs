using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Host;
using RockBot.Skills;

namespace RockBot.Agent.Tests;

[TestClass]
public class SkillToolsTests
{
    // ── FormatIndex ───────────────────────────────────────────────────────────

    [TestMethod]
    public void FormatIndex_EmptyList_ReturnsNoSkillsMessage()
    {
        var result = SkillTools.FormatIndex([]);
        Assert.AreEqual("No skills saved yet.", result);
    }

    [TestMethod]
    public void FormatIndex_WithSkills_ListsNamesAndSummaries()
    {
        var skills = new List<Skill>
        {
            new("plan-meeting", "Schedule meetings efficiently", "content", DateTimeOffset.UtcNow),
            new("research/summarize", "Summarize research papers", "content", DateTimeOffset.UtcNow)
        };

        var result = SkillTools.FormatIndex(skills);

        Assert.IsTrue(result.Contains("plan-meeting"));
        Assert.IsTrue(result.Contains("Schedule meetings efficiently"));
        Assert.IsTrue(result.Contains("research/summarize"));
        Assert.IsTrue(result.Contains("Summarize research papers"));
    }

    [TestMethod]
    public void FormatIndex_EmptySummary_ShowsPending()
    {
        var skills = new List<Skill>
        {
            new("new-skill", "", "content", DateTimeOffset.UtcNow)
        };

        var result = SkillTools.FormatIndex(skills);

        Assert.IsTrue(result.Contains("(summary pending)"));
    }

    // ── GetSkill ──────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task GetSkill_ExistingSkill_ReturnsContent()
    {
        var store = new StubSkillStore();
        store.Add(new Skill("plan-meeting", "summary", "# Plan Meeting\n\nStep 1.", DateTimeOffset.UtcNow));

        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);
        var result = await tools.GetSkill("plan-meeting");

        Assert.AreEqual("# Plan Meeting\n\nStep 1.", result);
    }

    [TestMethod]
    public async Task GetSkill_SkillWithManifest_IncludesResourceSection()
    {
        var store = new StubSkillStore();
        var manifest = new List<SkillResource>
        {
            new("script.py", SkillResourceType.Python, "Helper script")
        };
        store.Add(new Skill("my-skill", "summary", "# My Skill", DateTimeOffset.UtcNow, Manifest: manifest));

        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);
        var result = await tools.GetSkill("my-skill");

        Assert.IsTrue(result.Contains("# My Skill"), "Should contain skill content");
        Assert.IsTrue(result.Contains("Resources"), "Should contain resource section header");
        Assert.IsTrue(result.Contains("script.py"), "Should list resource filename");
        Assert.IsTrue(result.Contains("Python"), "Should include resource type");
        Assert.IsTrue(result.Contains("Helper script"), "Should include resource description");
        Assert.IsTrue(result.Contains("get_skill_resource"), "Should reference the resource tool");
    }

    [TestMethod]
    public async Task GetSkill_SkillWithEmptyManifest_ReturnsContentOnly()
    {
        var store = new StubSkillStore();
        store.Add(new Skill("my-skill", "summary", "# My Skill", DateTimeOffset.UtcNow, Manifest: []));

        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);
        var result = await tools.GetSkill("my-skill");

        Assert.AreEqual("# My Skill", result);
    }

    [TestMethod]
    public async Task GetSkill_UnknownSkill_ReturnsNotFound()
    {
        var tools = new SkillTools(new StubSkillStore(), new StubChatClient(), NullLogger<SkillTools>.Instance);
        var result = await tools.GetSkill("nonexistent");

        Assert.IsTrue(result.Contains("not found"));
    }

    // ── EditSkill ─────────────────────────────────────────────────────────────

    [TestMethod]
    public void Tools_ExposeEditSkill()
    {
        var tools = new SkillTools(new StubSkillStore(), new StubChatClient(), NullLogger<SkillTools>.Instance);

        var names = tools.Tools.OfType<AIFunction>().Select(f => f.Name).ToList();

        CollectionAssert.Contains(names, "edit_skill");
    }

    [TestMethod]
    public async Task EditSkill_AppliesTheEdit_AndKeepsTheSummary()
    {
        var store = new StubSkillStore();
        store.Add(new Skill("plan-meeting", "Plans meetings", "1. Book the room.", DateTimeOffset.UtcNow));
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);

        var result = await tools.EditSkill("plan-meeting", "1. Book the room.", "1. Book the room.\n2. Send the invite.");

        StringAssert.Contains(result, "replaced 1 occurrence");
        var skill = await store.GetAsync("plan-meeting");
        StringAssert.Contains(skill!.Content, "2. Send the invite.");
        Assert.AreEqual("Plans meetings", skill.Summary,
            "A body edit must not blank the summary the way save_skill does.");
    }

    [TestMethod]
    public async Task EditSkill_Refusal_ReachesTheModelVerbatim()
    {
        const string refusal = "oldText was not found. It must match the content exactly.";
        var store = new StubSkillStore { EditResult = ContentEditResult.Failed(refusal) };
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);

        var result = await tools.EditSkill("plan-meeting", "missing", "replacement");

        StringAssert.Contains(result, refusal);
    }

    [TestMethod]
    public async Task EditSkill_UnknownSkill_ReturnsNotFound()
    {
        var tools = new SkillTools(new StubSkillStore(), new StubChatClient(), NullLogger<SkillTools>.Instance);

        var result = await tools.EditSkill("nonexistent", "a", "b");

        StringAssert.Contains(result, "not found");
    }

    // ── GetSkillResource ──────────────────────────────────────────────────────

    [TestMethod]
    public async Task GetSkillResource_ExistingResource_ReturnsContent()
    {
        var store = new StubSkillStore();
        store.Add(new Skill("my-skill", "summary", "content", DateTimeOffset.UtcNow));
        store.AddResource("my-skill", "script.py", "print('hello')");

        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);
        var result = await tools.GetSkillResource("my-skill", "script.py");

        Assert.AreEqual("print('hello')", result);
    }

    [TestMethod]
    public async Task GetSkillResource_UnknownSkill_ReturnsNotFound()
    {
        var tools = new SkillTools(new StubSkillStore(), new StubChatClient(), NullLogger<SkillTools>.Instance);
        var result = await tools.GetSkillResource("nonexistent", "script.py");

        Assert.IsTrue(result.Contains("not found"));
    }

    [TestMethod]
    public async Task GetSkillResource_UnknownResource_ReturnsNotFound()
    {
        var store = new StubSkillStore();
        store.Add(new Skill("my-skill", "summary", "content", DateTimeOffset.UtcNow));

        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);
        var result = await tools.GetSkillResource("my-skill", "ghost.py");

        Assert.IsTrue(result.Contains("not found"));
        Assert.IsTrue(result.Contains("get_skill"));
    }

    // ── ListSkills ────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task ListSkills_NoSkills_ReturnsEmptyMessage()
    {
        var tools = new SkillTools(new StubSkillStore(), new StubChatClient(), NullLogger<SkillTools>.Instance);
        var result = await tools.ListSkills();

        Assert.AreEqual("No skills saved yet.", result);
    }

    [TestMethod]
    public async Task ListSkills_WithSkills_IncludesNamesAndSummaries()
    {
        var store = new StubSkillStore();
        store.Add(new Skill("plan-meeting", "Schedule a meeting", "content", DateTimeOffset.UtcNow));

        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);
        var result = await tools.ListSkills();

        Assert.IsTrue(result.Contains("plan-meeting"));
        Assert.IsTrue(result.Contains("Schedule a meeting"));
    }

    // ── SaveSkill – manifest preservation ────────────────────────────────────

    [TestMethod]
    public async Task SaveSkill_WithoutResources_PreservesExistingManifest()
    {
        var store = new StubSkillStore();
        var manifest = new List<SkillResource>
        {
            new("script.py", SkillResourceType.Python, "Helper script")
        };
        store.Add(new Skill("my-skill", "summary", "v1 content", DateTimeOffset.UtcNow, Manifest: manifest));

        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);

        // Re-save without supplying resources — manifest should be preserved
        await tools.SaveSkill("my-skill", "v2 content");

        var result = await store.GetAsync("my-skill");
        Assert.IsNotNull(result);
        Assert.AreEqual("v2 content", result!.Content);
        Assert.IsNotNull(result.Manifest, "Manifest should be preserved when no resources are provided");
        Assert.AreEqual(1, result.Manifest!.Count);
        Assert.AreEqual("script.py", result.Manifest[0].Filename);
    }

    [TestMethod]
    public async Task SaveSkill_WithResources_ReplacesManifest()
    {
        var store = new StubSkillStore();
        var oldManifest = new List<SkillResource>
        {
            new("old.py", SkillResourceType.Python, "Old script")
        };
        store.Add(new Skill("my-skill", "summary", "content", DateTimeOffset.UtcNow, Manifest: oldManifest));

        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);

        // Re-save with new resources — manifest should be replaced
        await tools.SaveSkill("my-skill", "content",
            resources: [new SkillResourceInput("new.py", SkillResourceType.Python, "New script", "# new")]);

        var result = await store.GetAsync("my-skill");
        Assert.IsNotNull(result?.Manifest);
        Assert.AreEqual(1, result!.Manifest!.Count);
        Assert.AreEqual("new.py", result.Manifest[0].Filename);
    }

    // ── DeleteSkill ───────────────────────────────────────────────────────────

    [TestMethod]
    public async Task DeleteSkill_ExistingSkill_ReturnsConfirmationAndUpdatedIndex()
    {
        var store = new StubSkillStore();
        store.Add(new Skill("plan-meeting", "summary", "content", DateTimeOffset.UtcNow));

        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);
        var result = await tools.DeleteSkill("plan-meeting");

        Assert.IsTrue(result.Contains("plan-meeting"));
        Assert.IsTrue(result.Contains("deleted"));
        Assert.IsNull(await store.GetAsync("plan-meeting"));
    }

    [TestMethod]
    public async Task DeleteSkill_UnknownSkill_ReturnsNotFound()
    {
        var tools = new SkillTools(new StubSkillStore(), new StubChatClient(), NullLogger<SkillTools>.Instance);
        var result = await tools.DeleteSkill("ghost");

        Assert.IsTrue(result.Contains("not found"));
    }

    // ── SkillIndexTracker ─────────────────────────────────────────────────────

    [TestMethod]
    public void SkillIndexTracker_FirstCall_ReturnsTrue()
    {
        var tracker = new SkillIndexTracker();
        Assert.IsTrue(tracker.TryMarkAsInjected("session-1"));
    }

    [TestMethod]
    public void SkillIndexTracker_SubsequentCalls_ReturnFalse()
    {
        var tracker = new SkillIndexTracker();
        tracker.TryMarkAsInjected("session-1");
        Assert.IsFalse(tracker.TryMarkAsInjected("session-1"));
    }

    [TestMethod]
    public void SkillIndexTracker_Clear_AllowsReInjection()
    {
        var tracker = new SkillIndexTracker();
        tracker.TryMarkAsInjected("session-1");
        tracker.Clear("session-1");
        Assert.IsTrue(tracker.TryMarkAsInjected("session-1"));
    }

    [TestMethod]
    public void SkillIndexTracker_DifferentSessions_AreIndependent()
    {
        var tracker = new SkillIndexTracker();
        Assert.IsTrue(tracker.TryMarkAsInjected("session-1"));
        Assert.IsTrue(tracker.TryMarkAsInjected("session-2"));
    }

    // ── SkillRecallTracker ────────────────────────────────────────────────────

    [TestMethod]
    public void SkillRecallTracker_FirstCall_ReturnsTrue()
    {
        var tracker = new SkillRecallTracker();
        Assert.IsTrue(tracker.TryMarkAsRecalled("session-1", "plan-meeting"));
    }

    [TestMethod]
    public void SkillRecallTracker_SecondCall_ReturnsFalse()
    {
        var tracker = new SkillRecallTracker();
        tracker.TryMarkAsRecalled("session-1", "plan-meeting");
        Assert.IsFalse(tracker.TryMarkAsRecalled("session-1", "plan-meeting"));
    }

    [TestMethod]
    public void SkillRecallTracker_SameSkillDifferentSessions_BothReturnTrue()
    {
        var tracker = new SkillRecallTracker();
        Assert.IsTrue(tracker.TryMarkAsRecalled("session-1", "plan-meeting"));
        Assert.IsTrue(tracker.TryMarkAsRecalled("session-2", "plan-meeting"));
    }

    [TestMethod]
    public void SkillRecallTracker_DifferentSkillsInSameSession_AllReturnTrue()
    {
        var tracker = new SkillRecallTracker();
        Assert.IsTrue(tracker.TryMarkAsRecalled("session-1", "plan-meeting"));
        Assert.IsTrue(tracker.TryMarkAsRecalled("session-1", "send-email"));
        Assert.IsTrue(tracker.TryMarkAsRecalled("session-1", "summarize-paper"));
    }

    [TestMethod]
    public void SkillRecallTracker_Clear_AllowsReRecall()
    {
        var tracker = new SkillRecallTracker();
        tracker.TryMarkAsRecalled("session-1", "plan-meeting");
        tracker.Clear("session-1");
        Assert.IsTrue(tracker.TryMarkAsRecalled("session-1", "plan-meeting"));
    }

    [TestMethod]
    public void SkillRecallTracker_Clear_OnlyAffectsTargetSession()
    {
        var tracker = new SkillRecallTracker();
        tracker.TryMarkAsRecalled("session-1", "plan-meeting");
        tracker.TryMarkAsRecalled("session-2", "plan-meeting");
        tracker.Clear("session-1");

        Assert.IsTrue(tracker.TryMarkAsRecalled("session-1", "plan-meeting"));
        Assert.IsFalse(tracker.TryMarkAsRecalled("session-2", "plan-meeting"));
    }

    // ── PromoteSkillAsset (Phase 2b: skill-asset promotion) ──────────────────

    [TestMethod]
    public async Task SkillTools_DefaultCtor_DoesNotIncludePromote()
    {
        var tools = new SkillTools(new StubSkillStore(), new StubChatClient(), NullLogger<SkillTools>.Instance);

        var names = tools.Tools.OfType<AIFunction>().Select(f => f.Name).ToList();
        Assert.IsFalse(names.Any(n => n.Contains("promote", StringComparison.OrdinalIgnoreCase)),
            "promote_skill_asset is opt-in: handlers that only present a result leave it off");
    }

    [TestMethod]
    public async Task SkillTools_EnablePromote_IncludesPromoteTool()
    {
        var tools = new SkillTools(new StubSkillStore(), new StubChatClient(), NullLogger<SkillTools>.Instance,
            enablePromote: true);

        var names = tools.Tools.OfType<AIFunction>().Select(f => f.Name).ToList();
        Assert.IsTrue(names.Any(n => n.Contains("promote", StringComparison.OrdinalIgnoreCase)),
            $"promote_skill_asset should be in the tool list. Got: {string.Join(", ", names)}");
    }

    [TestMethod]
    public async Task PromoteSkillAsset_AttachesProvisionalManifestEntry()
    {
        var store = new StubSkillStore();
        store.Add(new Skill("calendar/scan", "Scan", "# Scan", DateTimeOffset.UtcNow));

        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance,
            enablePromote: true);

        var body = """{"description":"x","steps":[]}""";
        var result = await tools.PromoteSkillAsset(
            "calendar/scan", "fanout.json", SkillResourceType.Wisp,
            "Per-account fan-out", body,
            verifyHint: "exercises both accounts");

        Assert.IsTrue(result.Contains("attached"), result);

        var saved = await store.GetAsync("calendar/scan");
        var entry = saved!.Manifest!.Single();
        Assert.AreEqual("fanout.json", entry.Filename);
        Assert.AreEqual(SkillResourceType.Wisp, entry.Type);
        Assert.IsTrue(entry.Provisional);
        Assert.IsNotNull(entry.CreatedAt);
        Assert.AreEqual("exercises both accounts", entry.VerifyHint);
        Assert.IsNotNull(entry.DefinitionHash);
        Assert.AreEqual(16, entry.DefinitionHash!.Length);

        // DefinitionHash should match SHA-256-hex16 of the body
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(body));
        var expected = Convert.ToHexStringLower(bytes)[..16];
        Assert.AreEqual(expected, entry.DefinitionHash);
    }

    [TestMethod]
    public async Task PromoteSkillAsset_UnknownSkill_ReturnsHelpfulError()
    {
        var tools = new SkillTools(new StubSkillStore(), new StubChatClient(), NullLogger<SkillTools>.Instance,
            enablePromote: true);

        var result = await tools.PromoteSkillAsset(
            "nope", "x.json", SkillResourceType.Wisp, "x", "{}");

        Assert.IsTrue(result.Contains("not found"));
        Assert.IsTrue(result.Contains("save_skill"));
    }

    [TestMethod]
    public async Task PromoteSkillAsset_TwiceSameFilename_ReplacesPreservingOthers()
    {
        var store = new StubSkillStore();
        store.Add(new Skill("calendar/scan", "Scan", "# Scan", DateTimeOffset.UtcNow));

        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance,
            enablePromote: true);

        await tools.PromoteSkillAsset("calendar/scan", "a.json", SkillResourceType.Wisp, "first", "{\"v\":1}");
        await tools.PromoteSkillAsset("calendar/scan", "b.py", SkillResourceType.Python, "second", "print('b')");
        await tools.PromoteSkillAsset("calendar/scan", "a.json", SkillResourceType.Wisp, "first-v2", "{\"v\":2}");

        var saved = await store.GetAsync("calendar/scan");
        Assert.AreEqual(2, saved!.Manifest!.Count);
        Assert.AreEqual("first-v2", saved.Manifest.Single(r => r.Filename == "a.json").Description);

        // b.py is preserved
        var bBody = await store.GetResourceAsync("calendar/scan", "b.py");
        Assert.AreEqual("print('b')", bBody);
    }

    // ── FormatResourceTag — provisional asterisk ─────────────────────────────

    [TestMethod]
    public void FormatResourceTag_ProvisionalEntry_AppendsAsterisk()
    {
        var manifest = new List<SkillResource>
        {
            new("a.json", SkillResourceType.Wisp, "x", Provisional: true),
        };
        var tag = SkillTools.FormatResourceTag(manifest);
        Assert.AreEqual(" [Wisp*]", tag);
    }

    [TestMethod]
    public void FormatResourceTag_MixedProvisionalAndValidated_OnlyMarksAffectedTypes()
    {
        var manifest = new List<SkillResource>
        {
            new("a.json", SkillResourceType.Wisp, "x", Provisional: true),
            new("script.py", SkillResourceType.Python, "y"),
            new("schema.json", SkillResourceType.JsonSchema, "z"),
        };
        var tag = SkillTools.FormatResourceTag(manifest);
        Assert.AreEqual(" [JsonSchema, Python, Wisp*]", tag);
    }

    [TestMethod]
    public void FormatResourceTag_ProvisionalAndValidatedSameType_UsesAsterisk()
    {
        var manifest = new List<SkillResource>
        {
            new("a.json", SkillResourceType.Wisp, "x", Provisional: true),
            new("b.json", SkillResourceType.Wisp, "y"),  // validated
        };
        var tag = SkillTools.FormatResourceTag(manifest);
        Assert.AreEqual(" [Wisp*]", tag);
    }

    [TestMethod]
    public void FormatResourceTag_AllValidated_NoAsterisk()
    {
        var manifest = new List<SkillResource>
        {
            new("a.json", SkillResourceType.Wisp, "x"),
            new("b.py", SkillResourceType.Python, "y"),
        };
        var tag = SkillTools.FormatResourceTag(manifest);
        Assert.AreEqual(" [Python, Wisp]", tag);
    }

    [TestMethod]
    public async Task PromoteSkillAsset_Wisp_RecordsTheToolFingerprintsOfTheMcpToolsItCalls()
    {
        var store = new StubSkillStore();
        store.Add(new Skill("calendar/scan", "Scan", "# Scan", DateTimeOffset.UtcNow));
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance,
            enablePromote: true, mcpToolDirectory: new OneToolDirectory());

        await tools.PromoteSkillAsset("calendar/scan", "events.json", SkillResourceType.Wisp, "Events",
            """{"description":"x","steps":[{"id":"e","mode":"Direct","gateway":"Mcp","tool":"calendar-mcp__get_events"}]}""");

        var entry = (await store.GetAsync("calendar/scan"))!.Manifest!.Single();
        Assert.AreEqual("fp-events", entry.ToolFingerprints!["calendar-mcp/get_events"]);
    }

    private sealed class OneToolDirectory : RockBot.Tools.IMcpToolDirectory
    {
        public RockBot.Tools.IToolExecutor WrapperExecutor => throw new NotSupportedException();
        public RockBot.Tools.McpToolEntry? Resolve(string? serverName, string tool) =>
            tool is "calendar-mcp__get_events" or "get_events"
                ? new RockBot.Tools.McpToolEntry("calendar-mcp", "get_events", null, "fp-events")
                : null;
        public IReadOnlyList<RockBot.Tools.McpToolEntry> ForServer(string serverName) => [];
        public bool IsServerIndexed(string serverName) => serverName == "calendar-mcp";
    }

    // ── MCP surface baselines (#615) ──────────────────────────────────────────

    private static readonly SkillSurfaceBaseline OldBaseline =
        new("adjutant", "id-a", "fp-old", "1.0.0", "ident-a", DateTimeOffset.UtcNow.AddDays(-10));

    private static readonly SkillSurfaceBaseline NewBaseline =
        new("adjutant", "id-a", "fp-new", "1.1.0", "ident-a", DateTimeOffset.UtcNow);

    [TestMethod]
    public async Task SaveSkill_McpSkill_RecordsTheCurrentSurface()
    {
        var store = new StubSkillStore();
        var surface = new StubSkillSurface { Capture = SkillBaselineCapture.Recorded(NewBaseline) };
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance, mcpSkillSurface: surface);

        var result = await tools.SaveSkill("mcp/adjutant", "# Adjutant");

        Assert.AreEqual(NewBaseline, (await store.GetAsync("mcp/adjutant"))!.SurfaceBaseline);
        Assert.IsFalse(result.Contains("No MCP surface baseline"));
    }

    [TestMethod]
    public async Task SaveSkill_McpSkill_UnreadableSurface_RecordsNothing_AndSaysSo()
    {
        var store = new StubSkillStore();
        store.Add(new Skill("mcp/adjutant", "s", "old", DateTimeOffset.UtcNow, SurfaceBaseline: OldBaseline));
        var surface = new StubSkillSurface { Capture = SkillBaselineCapture.NotRecorded("MCP server 'adjutant' isn't connected") };
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance, mcpSkillSurface: surface);

        var result = await tools.SaveSkill("mcp/adjutant", "# Adjutant rewritten");

        Assert.IsNull((await store.GetAsync("mcp/adjutant"))!.SurfaceBaseline,
            "a failed read is never stored, and the old baseline no longer describes the new text");
        StringAssert.Contains(result, "No MCP surface baseline recorded (MCP server 'adjutant' isn't connected)");
    }

    [TestMethod]
    public async Task SaveSkill_NonMcpSkill_NeverAsksForABaseline()
    {
        var store = new StubSkillStore();
        var surface = new StubSkillSurface { Capture = SkillBaselineCapture.Recorded(NewBaseline) };
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance, mcpSkillSurface: surface);

        await tools.SaveSkill("plan-meeting", "# Plan");
        await tools.SaveSkill("mcp", "# MCP guide");

        Assert.AreEqual(0, surface.CaptureCalls);
        Assert.IsNull((await store.GetAsync("plan-meeting"))!.SurfaceBaseline);
    }

    [TestMethod]
    public async Task EditSkill_McpSkill_ReBaselines()
    {
        var store = new StubSkillStore();
        store.Add(new Skill("mcp/adjutant/calendar", "kept summary", "Use `start`.", DateTimeOffset.UtcNow, SurfaceBaseline: OldBaseline));
        var surface = new StubSkillSurface { Capture = SkillBaselineCapture.Recorded(NewBaseline) };
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance, mcpSkillSurface: surface);

        await tools.EditSkill("mcp/adjutant/calendar", "`start`", "`from`");

        var saved = (await store.GetAsync("mcp/adjutant/calendar"))!;
        Assert.AreEqual("Use `from`.", saved.Content);
        Assert.AreEqual("kept summary", saved.Summary);
        Assert.AreEqual(NewBaseline, saved.SurfaceBaseline);
    }

    [TestMethod]
    public async Task EditSkill_McpSkill_UnreadableSurface_ClearsTheOldBaseline_AndSaysSo()
    {
        var store = new StubSkillStore();
        store.Add(new Skill("mcp/adjutant", "s", "Use `start`.", DateTimeOffset.UtcNow, SurfaceBaseline: OldBaseline));
        var surface = new StubSkillSurface { Capture = SkillBaselineCapture.NotRecorded("MCP server 'adjutant' surface couldn't be read in full") };
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance, mcpSkillSurface: surface);

        var result = await tools.EditSkill("mcp/adjutant", "`start`", "`from`");

        Assert.IsNull((await store.GetAsync("mcp/adjutant"))!.SurfaceBaseline);
        StringAssert.Contains(result, "No MCP surface baseline recorded");
    }

    [TestMethod]
    public async Task GetSkill_KeepsTheBaseline()
    {
        var store = new StubSkillStore();
        store.Add(new Skill("mcp/adjutant", "s", "body", DateTimeOffset.UtcNow, SurfaceBaseline: OldBaseline));
        var surface = new StubSkillSurface { Capture = SkillBaselineCapture.Recorded(NewBaseline) };
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance, mcpSkillSurface: surface);

        await tools.GetSkill("mcp/adjutant");

        Assert.AreEqual(OldBaseline, (await store.GetAsync("mcp/adjutant"))!.SurfaceBaseline,
            "reading a skill is not writing it; a stale skill must not turn fresh by being loaded");
        Assert.AreEqual(0, surface.CaptureCalls);
    }

    // ── Code-owned skills (#699) ──────────────────────────────────────────────

    private static Skill Guide(string content = "# Memory guide") =>
        new("memory", "guide summary", content, DateTimeOffset.UtcNow, CodeOwned: true);

    [TestMethod]
    public async Task SaveSkill_CodeOwned_IsRefused_AndWritesNothing()
    {
        var store = new StubSkillStore();
        var guide = Guide();
        store.Add(guide);
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);

        var result = await tools.SaveSkill("memory", "my rewrite");

        Assert.AreEqual(CodeOwnedSkills.RefusalMessage("memory"), result);
        StringAssert.Contains(result, "memory-learned");
        Assert.AreSame(guide, await store.GetAsync("memory"));
    }

    [TestMethod]
    public async Task EditSkill_CodeOwned_IsRefused_AndWritesNothing()
    {
        var store = new StubSkillStore();
        store.Add(Guide());
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);

        var result = await tools.EditSkill("memory", "guide", "notes");

        Assert.AreEqual(CodeOwnedSkills.RefusalMessage("memory"), result);
        Assert.AreEqual("# Memory guide", (await store.GetAsync("memory"))!.Content);
    }

    [TestMethod]
    public async Task DeleteSkill_CodeOwned_IsRefused_AndWritesNothing()
    {
        var store = new StubSkillStore();
        store.Add(Guide());
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);

        var result = await tools.DeleteSkill("memory");

        Assert.AreEqual(CodeOwnedSkills.RefusalMessage("memory"), result);
        Assert.IsNotNull(await store.GetAsync("memory"));
    }

    [TestMethod]
    public async Task GetSkill_CodeOwned_StillWorks_AndKeepsTheFlag()
    {
        var store = new StubSkillStore();
        store.Add(Guide());
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);

        var result = await tools.GetSkill("memory");

        Assert.AreEqual("# Memory guide", result);
        var stored = (await store.GetAsync("memory"))!;
        Assert.IsTrue(stored.CodeOwned);
        Assert.IsNotNull(stored.LastUsedAt);
    }

    [TestMethod]
    public async Task GetSkill_CodeOwned_AppendsItsCompanionsLessons()
    {
        var store = new StubSkillStore();
        store.Add(Guide());
        store.Add(new Skill("memory-learned", "s", "Search before saving.", DateTimeOffset.UtcNow));
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);

        var result = await tools.GetSkill("memory");

        StringAssert.StartsWith(result, "# Memory guide");
        StringAssert.Contains(result, "## Lessons learned (skill: memory-learned)\n\nSearch before saving.");
        Assert.IsNotNull((await store.GetAsync("memory-learned"))!.LastUsedAt, "loading the guide counts as using its lessons");
    }

    [TestMethod]
    public async Task GetSkill_OrdinarySkill_DoesNotLookForACompanion()
    {
        var store = new StubSkillStore();
        store.Add(new Skill("plan", "s", "# Plan", DateTimeOffset.UtcNow));
        store.Add(new Skill("plan-learned", "s", "Not a guide's companion.", DateTimeOffset.UtcNow));
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);

        Assert.AreEqual("# Plan", await tools.GetSkill("plan"));
    }

    [TestMethod]
    public async Task SkillWrites_OrdinarySkill_AreUnaffected()
    {
        var store = new StubSkillStore();
        store.Add(Guide());
        store.Add(new Skill("memory-learned", "s", "lesson one", DateTimeOffset.UtcNow));
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);

        StringAssert.Contains(await tools.EditSkill("memory-learned", "one", "two"), "edited");
        Assert.AreEqual("lesson two", (await store.GetAsync("memory-learned"))!.Content);

        StringAssert.Contains(await tools.SaveSkill("memory-learned", "rewritten"), "saved");
        Assert.AreEqual("rewritten", (await store.GetAsync("memory-learned"))!.Content);

        StringAssert.Contains(await tools.DeleteSkill("memory-learned"), "deleted");
        Assert.IsNull(await store.GetAsync("memory-learned"));
    }

    private sealed class StubSkillSurface : IMcpSkillSurface
    {
        public SkillBaselineCapture Capture { get; set; } = SkillBaselineCapture.NotRecorded("not configured");
        public int CaptureCalls { get; private set; }

        public SkillBaselineCapture CaptureBaseline(string skillName)
        {
            CaptureCalls++;
            return Capture;
        }

        public SkillFreshness Evaluate(Skill skill) => new(SkillFreshnessStatus.Unknown);

        public Task<string?> GetLiveSurfaceTextAsync(string serverName, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    // ── Stubs ─────────────────────────────────────────────────────────────────

    // ── Requires links (#910) ────────────────────────────────────────────────

    [TestMethod]
    public async Task SetSkillRequires_LinksExistingSkills_EvenOnACodeOwnedGuide()
    {
        var store = new StubSkillStore();
        store.Add(new Skill("files", "File tools", "# files guide", DateTimeOffset.UtcNow, CodeOwned: true));
        store.Add(new Skill("File-Naming", "naming", "# naming", DateTimeOffset.UtcNow));
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);

        var result = await tools.SetSkillRequires("files", ["file-naming"]);

        StringAssert.Contains(result, "now requires: File-Naming");
        var guide = (await store.GetAsync("files"))!;
        CollectionAssert.AreEqual(new[] { "File-Naming" }, guide.Requires!.ToArray());
        Assert.AreEqual("# files guide", guide.Content, "content is untouched");
        Assert.IsTrue(guide.CodeOwned);
    }

    [TestMethod]
    public async Task SetSkillRequires_RefusesUnknownNamesAndSelf_ChangingNothing()
    {
        var store = new StubSkillStore();
        store.Add(new Skill("mcp/adjutant", "s", "# a", DateTimeOffset.UtcNow, Requires: ["email-handling"]));
        store.Add(new Skill("email-handling", "s", "# e", DateTimeOffset.UtcNow));
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);

        StringAssert.Contains(await tools.SetSkillRequires("mcp/adjutant", ["email-handling", "nope"]), "'nope'");
        StringAssert.Contains(await tools.SetSkillRequires("mcp/adjutant", ["mcp/adjutant"]), "can't require itself");
        CollectionAssert.AreEqual(new[] { "email-handling" }, (await store.GetAsync("mcp/adjutant"))!.Requires!.ToArray());

        await tools.SetSkillRequires("mcp/adjutant", []);
        Assert.IsNull((await store.GetAsync("mcp/adjutant"))!.Requires);
    }

    [TestMethod]
    public async Task SaveSkill_Overwrite_KeepsRequiresAndSeeAlso()
    {
        var store = new StubSkillStore();
        store.Add(new Skill("mcp/adjutant", "s", "# old", DateTimeOffset.UtcNow,
            SeeAlso: ["mcp/calendar"], Requires: ["email-handling"]));
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);

        await tools.SaveSkill("mcp/adjutant", "# new");

        var saved = (await store.GetAsync("mcp/adjutant"))!;
        Assert.AreEqual("# new", saved.Content);
        CollectionAssert.AreEqual(new[] { "email-handling" }, saved.Requires!.ToArray());
        CollectionAssert.AreEqual(new[] { "mcp/calendar" }, saved.SeeAlso!.ToArray());
    }

    [TestMethod]
    public async Task DeleteSkill_RemovesItFromRequiresLists_AndSaysWhere()
    {
        var store = new StubSkillStore();
        store.Add(new Skill("mcp/adjutant", "s", "# a", DateTimeOffset.UtcNow, Requires: ["email-handling"]));
        store.Add(new Skill("email-handling", "s", "# e", DateTimeOffset.UtcNow));
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);

        var result = await tools.DeleteSkill("email-handling");

        StringAssert.Contains(result, "Removed it from the requires list of: mcp/adjutant");
        Assert.IsNull((await store.GetAsync("mcp/adjutant"))!.Requires);
    }

    [TestMethod]
    public async Task GetSkill_ShowsItsRequires()
    {
        var store = new StubSkillStore();
        store.Add(new Skill("mcp/adjutant", "s", "# a", DateTimeOffset.UtcNow, Requires: ["email-handling"]));
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);

        StringAssert.Contains(await tools.GetSkill("mcp/adjutant"), "Requires (loaded with this skill): email-handling");
    }

    // ── remove_skill_resource and save_skill resources (#918) ────────────────

    private static StubSkillStore StoreWithResources(string skillName, params string[] filenames)
    {
        var store = new StubSkillStore();
        store.Add(new Skill(skillName, "s", "# body", DateTimeOffset.UtcNow,
            Manifest: filenames.Select(f => new SkillResource(f, SkillResourceType.Wisp, $"{f} wisp")).ToList()));
        foreach (var f in filenames)
            store.AddResource(skillName, f, $"{{ \"file\": \"{f}\" }}");
        return store;
    }

    private static ScheduledTask GatedTask(string name, string skill, string resource) =>
        new(name, "0 * * * *", "Check things", DateTimeOffset.UtcNow, Gate: new TaskGate(skill, resource));

    [TestMethod]
    public void Tools_ExposeRemoveSkillResource()
    {
        var tools = new SkillTools(new StubSkillStore(), new StubChatClient(), NullLogger<SkillTools>.Instance);

        CollectionAssert.Contains(tools.Tools.OfType<AIFunction>().Select(f => f.Name).ToList(), "remove_skill_resource");
    }

    [TestMethod]
    public async Task RemoveSkillResource_RemovesTheEntry_AndReportsWhatRemains()
    {
        var store = StoreWithResources("social/mentions", "good.json", "bad-wisp-shape.json");
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);

        var result = await tools.RemoveSkillResource("social/mentions", "bad-wisp-shape.json");

        StringAssert.Contains(result, "Removed resource 'bad-wisp-shape.json' from skill 'social/mentions'");
        StringAssert.Contains(result, "Remaining resources: good.json");
        var skill = (await store.GetAsync("social/mentions"))!;
        CollectionAssert.AreEqual(new[] { "good.json" }, skill.Manifest!.Select(r => r.Filename).ToArray());
        Assert.IsNull(await store.GetResourceAsync("social/mentions", "bad-wisp-shape.json"));
        Assert.AreEqual("# body", skill.Content, "the body is untouched");
    }

    [TestMethod]
    public async Task RemoveSkillResource_LastOne_SaysNoneLeft()
    {
        var store = StoreWithResources("my-skill", "only.json");
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);

        var result = await tools.RemoveSkillResource("my-skill", "ONLY.json");

        StringAssert.Contains(result, "Removed resource 'only.json'");
        StringAssert.Contains(result, "no resources left");
        Assert.IsNull((await store.GetAsync("my-skill"))!.Manifest);
    }

    [TestMethod]
    public async Task RemoveSkillResource_UnknownSkill_ReturnsNotFound()
    {
        var tools = new SkillTools(new StubSkillStore(), new StubChatClient(), NullLogger<SkillTools>.Instance);

        var result = await tools.RemoveSkillResource("nope", "a.json");

        StringAssert.Contains(result, "Skill 'nope' not found");
        StringAssert.Contains(result, "list_skills");
    }

    [TestMethod]
    public async Task RemoveSkillResource_UnknownFile_ListsTheExistingOnes()
    {
        var store = StoreWithResources("my-skill", "a.json", "b.py");
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);

        var result = await tools.RemoveSkillResource("my-skill", "c.json");

        StringAssert.Contains(result, "Resource 'c.json' not found in skill 'my-skill'");
        StringAssert.Contains(result, "Its resources are: a.json, b.py");
        Assert.AreEqual(2, (await store.GetAsync("my-skill"))!.Manifest!.Count);
    }

    [TestMethod]
    public async Task RemoveSkillResource_SkillWithNoResources_SaysSo()
    {
        var store = new StubSkillStore();
        store.Add(new Skill("plain", "s", "# plain", DateTimeOffset.UtcNow));
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);

        StringAssert.Contains(await tools.RemoveSkillResource("plain", "a.json"), "It has no resources.");
    }

    [TestMethod]
    public async Task RemoveSkillResource_CodeOwned_IsRefused()
    {
        var store = new StubSkillStore();
        store.Add(Guide() with { Manifest = [new SkillResource("a.json", SkillResourceType.Wisp, "w")] });
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);

        var result = await tools.RemoveSkillResource("memory", "a.json");

        Assert.AreEqual(CodeOwnedSkills.RefusalMessage("memory"), result);
        Assert.AreEqual(1, (await store.GetAsync("memory"))!.Manifest!.Count);
    }

    [TestMethod]
    public async Task RemoveSkillResource_TaskGate_IsRemoved_AndWarnsNamingTheTask()
    {
        var store = StoreWithResources("mail/unread", "unread.json");
        var tasks = new InMemoryTaskStore(GatedTask("mail-sweep", "Mail/Unread", "UNREAD.json"));
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance,
            scheduledTaskStore: tasks);

        var result = await tools.RemoveSkillResource("mail/unread", "unread.json");

        StringAssert.Contains(result, "Removed resource 'unread.json'");
        StringAssert.Contains(result, "Warning: task 'mail-sweep' (gate Mail/Unread/UNREAD.json) has lost its gate wisp");
        StringAssert.Contains(result, "set_task_gate");
        Assert.IsNull((await store.GetAsync("mail/unread"))!.Manifest, "removed");
        Assert.IsNull(await store.GetResourceAsync("mail/unread", "unread.json"));
        Assert.IsNotNull((await tasks.GetAsync("mail-sweep"))!.Gate, "the gate itself is left for the agent to fix");
    }

    [TestMethod]
    public async Task RemoveSkillResource_NoGate_HasNoWarning()
    {
        var store = StoreWithResources("mail/unread", "unread.json", "other.json");
        var tasks = new InMemoryTaskStore(GatedTask("mail-sweep", "mail/unread", "other.json"));
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance,
            scheduledTaskStore: tasks);

        Assert.IsFalse((await tools.RemoveSkillResource("mail/unread", "unread.json")).Contains("Warning"));
    }

    [TestMethod]
    public async Task RemoveSkillResource_TextMentions_AreReported_AndDoNotBlock()
    {
        var store = StoreWithResources("mail/unread", "unread.json", "other.json");
        store.Add(new Skill("mail/triage", "s", "Run `mail/unread/unread.json` first.", DateTimeOffset.UtcNow));
        var tasks = new InMemoryTaskStore(
            new ScheduledTask("morning", "0 7 * * *", "Spawn mail/unread/unread.json", DateTimeOffset.UtcNow),
            new ScheduledTask("patrol", "0 * * * *", "Patrol", DateTimeOffset.UtcNow,
                Directive: "- run mail/unread/unread.json"),
            new ScheduledTask("other-gate", "0 * * * *", "x", DateTimeOffset.UtcNow,
                Gate: new TaskGate("mail/unread", "other.json")));
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance,
            scheduledTaskStore: tasks);

        var result = await tools.RemoveSkillResource("mail/unread", "unread.json");

        StringAssert.Contains(result, "Removed resource 'unread.json'");
        StringAssert.Contains(result, "Still mentioned in: skill mail/triage, task morning, task patrol");
        Assert.IsFalse(result.Contains("other-gate"), "a gate on another resource is not a mention");
        CollectionAssert.AreEqual(new[] { "other.json" },
            (await store.GetAsync("mail/unread"))!.Manifest!.Select(r => r.Filename).ToArray());
    }

    [TestMethod]
    public async Task SaveSkill_EmptyResources_RemovesThemAll()
    {
        var store = StoreWithResources("my-skill", "a.json", "b.json");
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);

        var result = await tools.SaveSkill("my-skill", "# new body", []);

        StringAssert.Contains(result, "Removed all 2 resources");
        var skill = (await store.GetAsync("my-skill"))!;
        Assert.AreEqual("# new body", skill.Content);
        Assert.IsTrue(skill.Manifest is null or { Count: 0 });
        Assert.IsNull(await store.GetResourceAsync("my-skill", "a.json"));
        Assert.IsNull(await store.GetResourceAsync("my-skill", "b.json"));
    }

    [TestMethod]
    public async Task SaveSkill_OmittedResources_KeepsThem()
    {
        var store = StoreWithResources("my-skill", "a.json");
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance);

        var result = await tools.SaveSkill("my-skill", "# new body");

        Assert.IsFalse(result.Contains("Removed"));
        Assert.AreEqual(1, (await store.GetAsync("my-skill"))!.Manifest!.Count);
        Assert.IsNotNull(await store.GetResourceAsync("my-skill", "a.json"));
    }

    [TestMethod]
    public async Task SaveSkill_EmptyResourcesThatDropAGatedFile_RemovesThem_AndWarns()
    {
        var store = StoreWithResources("mail/unread", "unread.json");
        var tasks = new InMemoryTaskStore(GatedTask("mail-sweep", "mail/unread", "unread.json"));
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance,
            scheduledTaskStore: tasks);

        var result = await tools.SaveSkill("mail/unread", "# new", []);

        StringAssert.Contains(result, "Removed all 1 resource.");
        StringAssert.Contains(result, "Warning: task 'mail-sweep'");
        StringAssert.Contains(result, "set_task_gate");
        var skill = (await store.GetAsync("mail/unread"))!;
        Assert.AreEqual("# new", skill.Content);
        Assert.IsNull(skill.Manifest);
    }

    [TestMethod]
    public async Task SaveSkill_ResourceListThatDropsAGatedFile_ReplacesThem_AndWarns()
    {
        var store = StoreWithResources("mail/unread", "unread.json");
        var tasks = new InMemoryTaskStore(GatedTask("mail-sweep", "mail/unread", "unread.json"));
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance,
            scheduledTaskStore: tasks);

        var result = await tools.SaveSkill("mail/unread", "# new",
            [new SkillResourceInput("new.json", SkillResourceType.Wisp, "w", "{}")]);

        StringAssert.Contains(result, "Warning: task 'mail-sweep'");
        CollectionAssert.AreEqual(new[] { "new.json" },
            (await store.GetAsync("mail/unread"))!.Manifest!.Select(r => r.Filename).ToArray());
    }

    [TestMethod]
    public async Task SaveSkill_ResourcesThatKeepTheGatedFile_AreSaved()
    {
        var store = StoreWithResources("mail/unread", "unread.json");
        var tasks = new InMemoryTaskStore(GatedTask("mail-sweep", "mail/unread", "unread.json"));
        var tools = new SkillTools(store, new StubChatClient(), NullLogger<SkillTools>.Instance,
            scheduledTaskStore: tasks);

        var result = await tools.SaveSkill("mail/unread", "# new",
            [new SkillResourceInput("unread.json", SkillResourceType.Wisp, "w", "{}")]);

        StringAssert.Contains(result, "saved");
        Assert.IsFalse(result.Contains("Warning"), "the gate wisp is kept");
        Assert.AreEqual("# new", (await store.GetAsync("mail/unread"))!.Content);
    }

    private sealed class InMemoryTaskStore(params ScheduledTask[] tasks) : IScheduledTaskStore
    {
        private readonly List<ScheduledTask> _tasks = [.. tasks];

        public Task SaveAsync(ScheduledTask task) { _tasks.RemoveAll(t => t.Name == task.Name); _tasks.Add(task); return Task.CompletedTask; }
        public Task<ScheduledTask?> GetAsync(string name) => Task.FromResult(_tasks.FirstOrDefault(t => t.Name == name));
        public Task<IReadOnlyList<ScheduledTask>> ListAsync() =>
            Task.FromResult<IReadOnlyList<ScheduledTask>>(_tasks.OrderBy(t => t.Name).ToList());
        public Task<bool> DeleteAsync(string name) => Task.FromResult(_tasks.RemoveAll(t => t.Name == name) > 0);
        public Task UpdateLastFiredAsync(string name, DateTimeOffset firedAt) => Task.CompletedTask;
        public Task UpdateDirectiveAsync(string name, string directive) => Task.CompletedTask;
    }

    private sealed class StubSkillStore : ISkillStore
    {
        private readonly Dictionary<string, Skill> _skills = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Dictionary<string, string>> _resources = new(StringComparer.OrdinalIgnoreCase);

        public void Add(Skill skill) => _skills[skill.Name] = skill;
        public void AddResource(string skillName, string filename, string content)
        {
            if (!_resources.TryGetValue(skillName, out var files))
                _resources[skillName] = files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            files[filename] = content;
        }

        public Task SaveAsync(Skill skill) { _skills[skill.Name] = skill; return Task.CompletedTask; }
        public Task SaveAsync(Skill skill, IReadOnlyList<SkillResourceInput>? resources)
        {
            if (resources is null || resources.Count == 0)
            {
                // Preserve the existing manifest when no resources are provided,
                // mirroring FileSkillStore's behaviour.
                var existing = _skills.GetValueOrDefault(skill.Name);
                var skillToSave = skill.Manifest is null && existing?.Manifest is not null
                    ? skill with { Manifest = existing.Manifest }
                    : skill;
                _skills[skill.Name] = skillToSave;
                return Task.CompletedTask;
            }
            var manifest = resources.Select(r => new SkillResource(r.Filename, r.Type, r.Description)).ToList();
            _skills[skill.Name] = skill with { Manifest = manifest };
            return Task.CompletedTask;
        }
        public Task<Skill?> GetAsync(string name) => Task.FromResult(_skills.GetValueOrDefault(name));

        /// <summary>When set, <see cref="EditContentAsync"/> returns this instead of editing.</summary>
        public ContentEditResult? EditResult { get; set; }

        public Task<ContentEditResult> EditContentAsync(string name, string oldText, string newText, bool replaceAll = false)
        {
            if (EditResult is { } canned)
                return Task.FromResult(canned);

            if (!_skills.TryGetValue(name, out var existing))
                return Task.FromResult(ContentEditResult.Failed($"Skill '{name}' not found."));

            var edit = TextEdit.Apply(existing.Content, oldText, newText, replaceAll);
            if (!edit.IsSuccess)
                return Task.FromResult(ContentEditResult.Failed(edit.Error!));

            _skills[name] = existing with { Content = edit.Content!, UpdatedAt = DateTimeOffset.UtcNow };
            return Task.FromResult(ContentEditResult.Applied(
                edit.ReplacementCount, existing.Content.Length, edit.Content!.Length));
        }
        public Task<IReadOnlyList<Skill>> ListAsync() =>
            Task.FromResult<IReadOnlyList<Skill>>(_skills.Values.OrderBy(s => s.Name).ToList());
        public Task DeleteAsync(string name) { _skills.Remove(name); return Task.CompletedTask; }
        public Task<IReadOnlyList<Skill>> SearchAsync(string query, int maxResults, CancellationToken cancellationToken = default, float[]? queryEmbedding = null) =>
            Task.FromResult<IReadOnlyList<Skill>>([]);
        public Task<string?> GetResourceAsync(string skillName, string filename)
        {
            if (_resources.TryGetValue(skillName, out var files) && files.TryGetValue(filename, out var content))
                return Task.FromResult<string?>(content);
            return Task.FromResult<string?>(null);
        }

        public Task<bool> AttachResourceAsync(string skillName, SkillResourceInput resource, SkillResource? manifestEntry = null)
        {
            if (!_skills.TryGetValue(skillName, out var existing))
                return Task.FromResult(false);

            if (!_resources.TryGetValue(skillName, out var files))
                _resources[skillName] = files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            files[resource.Filename] = resource.Content;

            var entry = manifestEntry ?? new SkillResource(
                resource.Filename, resource.Type, resource.Description,
                Provisional: resource.Provisional,
                CreatedAt: DateTimeOffset.UtcNow,
                VerifyHint: resource.VerifyHint);

            var oldManifest = existing.Manifest ?? [];
            var newManifest = new List<SkillResource>(oldManifest.Count + 1);
            var replaced = false;
            foreach (var old in oldManifest)
            {
                if (string.Equals(old.Filename, resource.Filename, StringComparison.OrdinalIgnoreCase))
                {
                    newManifest.Add(entry);
                    replaced = true;
                }
                else
                {
                    newManifest.Add(old);
                }
            }
            if (!replaced)
                newManifest.Add(entry);

            _skills[skillName] = existing with { Manifest = newManifest };
            return Task.FromResult(true);
        }

        public Task<bool> RemoveResourceAsync(string skillName, string filename)
        {
            if (!_skills.TryGetValue(skillName, out var existing) || existing.Manifest is null)
                return Task.FromResult(false);

            var oldManifest = existing.Manifest;
            var newManifest = oldManifest
                .Where(r => !string.Equals(r.Filename, filename, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (newManifest.Count == oldManifest.Count)
                return Task.FromResult(false);

            if (_resources.TryGetValue(skillName, out var files))
                files.Remove(filename);

            _skills[skillName] = existing with { Manifest = newManifest.Count == 0 ? null : newManifest };
            return Task.FromResult(true);
        }

        public Task<bool> UpdateResourceMetadataAsync(string skillName, SkillResource updated)
        {
            if (!_skills.TryGetValue(skillName, out var existing) || existing.Manifest is null)
                return Task.FromResult(false);

            var oldManifest = existing.Manifest;
            var newManifest = new List<SkillResource>(oldManifest.Count);
            var matched = false;
            foreach (var old in oldManifest)
            {
                if (string.Equals(old.Filename, updated.Filename, StringComparison.OrdinalIgnoreCase))
                {
                    newManifest.Add(updated);
                    matched = true;
                }
                else
                {
                    newManifest.Add(old);
                }
            }
            if (!matched)
                return Task.FromResult(false);
            _skills[skillName] = existing with { Manifest = newManifest };
            return Task.FromResult(true);
        }
    }

    private sealed class StubChatClient : ILlmClient
    {
        public bool IsIdle => true;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse([new ChatMessage(ChatRole.Assistant, "stub summary")]));

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ModelTier tier, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            GetResponseAsync(messages, options, cancellationToken);
    }
}
