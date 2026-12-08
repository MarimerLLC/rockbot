using Microsoft.Extensions.Logging.Abstractions;

namespace RockBot.Host.Tests;

/// <summary>
/// Verifies <see cref="ScheduleDirectiveTools.UpdateScheduleDirective"/> writes through to the store
/// for the task it was constructed against, and surfaces the new body on subsequent reads —
/// the round-trip the next fire of the schedule depends on.
/// </summary>
[TestClass]
public sealed class ScheduleDirectiveToolsTests
{
    private string _tempDir = string.Empty;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"rockbot-task-dir-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [TestMethod]
    public async Task UpdateScheduleDirective_WritesContentVisibleOnNextRead()
    {
        var store = CreateStore();
        await store.SaveAsync(new Schedule(
            "patrol", "0 8 * * *", "do stuff", DateTimeOffset.UtcNow, IsSystem: true));

        var tools = new ScheduleDirectiveTools(store, "patrol", NullLogger<ScheduleDirectiveTools>.Instance);

        var result = await tools.UpdateScheduleDirective("- check email\n- check calendar");

        var retrieved = await store.GetAsync("patrol");
        Assert.IsNotNull(retrieved);
        Assert.AreEqual("- check email\n- check calendar", retrieved.Directive);
        StringAssert.Contains(result, "patrol");
    }

    [TestMethod]
    public async Task UpdateScheduleDirective_OnlyAffectsTheBoundTask()
    {
        var store = CreateStore();
        await store.SaveAsync(new Schedule(
            "patrol", "0 8 * * *", "do stuff", DateTimeOffset.UtcNow, IsSystem: true));
        await store.SaveAsync(new Schedule(
            "weekly-report", "0 9 * * 1", "report", DateTimeOffset.UtcNow));

        var tools = new ScheduleDirectiveTools(store, "patrol", NullLogger<ScheduleDirectiveTools>.Instance);
        await tools.UpdateScheduleDirective("patrol body");

        Assert.AreEqual("patrol body", (await store.GetAsync("patrol"))!.Directive);
        Assert.IsNull((await store.GetAsync("weekly-report"))!.Directive,
            "Updating one task's directive must not bleed into a sibling task.");
    }

    [TestMethod]
    public async Task UpdateScheduleDirective_UnknownTask_DoesNotThrow()
    {
        var store = CreateStore();
        var tools = new ScheduleDirectiveTools(store, "missing", NullLogger<ScheduleDirectiveTools>.Instance);

        var result = await tools.UpdateScheduleDirective("ignored");

        // Underlying UpdateDirectiveAsync is a no-op; the tool returns its acknowledgement
        // string but no task was written.
        Assert.IsNull(await store.GetAsync("missing"));
        StringAssert.Contains(result, "missing");
    }

    // ── #910: explicit task skills and where rules go ───────────────────────────

    [TestMethod]
    public void DirectiveTools_SendDomainRulesToTheDomainSkill()
    {
        var tools = new ScheduleDirectiveTools(CreateStore(), "patrol", NullLogger<ScheduleDirectiveTools>.Instance);

        foreach (var name in new[] { "update_schedule_directive", "edit_schedule_directive" })
        {
            var tool = tools.Tools.Single(t => t.Name == name);
            StringAssert.Contains(tool.Description, "domain's skill", $"{name} must say where domain rules go");
        }
    }

    [TestMethod]
    public async Task ScheduleSkillInjection_InjectsNamedSkillsAndTheirRequirements()
    {
        var skills = new SkillBodyApplierTests.InMemorySkillStore();
        await skills.SaveAsync(new Skill("briefing-format", "format", "# Briefing format\nThree bullets.",
            DateTimeOffset.UtcNow, Requires: ["tone"]));
        await skills.SaveAsync(new Skill("tone", "tone", "# Tone\nPlain words.", DateTimeOffset.UtcNow));
        var task = new Schedule("brief", "0 8 * * *", "brief me", DateTimeOffset.UtcNow,
            Skills: ["briefing-format", "gone"]);

        var messages = await ScheduleSkillInjection.BuildAsync(skills, task, [], NullLogger.Instance);

        Assert.AreEqual(3, messages.Count);
        Assert.IsTrue(messages[0].Text!.StartsWith("Skill: briefing-format\n", StringComparison.Ordinal));
        StringAssert.Contains(messages[0].Text, "the schedule 'brief' requires it");
        Assert.IsTrue(messages[1].Text!.StartsWith("Skill: tone\n", StringComparison.Ordinal));
        StringAssert.Contains(messages[2].Text, "'gone', which does not exist");
    }

    [TestMethod]
    public async Task ScheduleSkillInjection_SkipsBodiesAlreadyInContext()
    {
        var skills = new SkillBodyApplierTests.InMemorySkillStore();
        await skills.SaveAsync(new Skill("briefing-format", "format", "# format", DateTimeOffset.UtcNow));
        var task = new Schedule("brief", "0 8 * * *", "brief me", DateTimeOffset.UtcNow, Skills: ["briefing-format"]);

        var messages = await ScheduleSkillInjection.BuildAsync(skills, task,
            [new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.System, "Skill: briefing-format\n# recalled")],
            NullLogger.Instance);

        Assert.AreEqual(0, messages.Count);
    }

    private FileScheduleStore CreateStore() =>
        new(Path.Combine(_tempDir, "scheduled-tasks.json"),
            NullLogger<FileScheduleStore>.Instance);
}
