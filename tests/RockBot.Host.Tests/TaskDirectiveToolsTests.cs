using Microsoft.Extensions.Logging.Abstractions;

namespace RockBot.Host.Tests;

/// <summary>
/// Verifies <see cref="TaskDirectiveTools.UpdateTaskDirective"/> writes through to the store
/// for the task it was constructed against, and surfaces the new body on subsequent reads —
/// the round-trip the next fire of the scheduled task depends on.
/// </summary>
[TestClass]
public sealed class TaskDirectiveToolsTests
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
    public async Task UpdateTaskDirective_WritesContentVisibleOnNextRead()
    {
        var store = CreateStore();
        await store.SaveAsync(new ScheduledTask(
            "patrol", "0 8 * * *", "do stuff", DateTimeOffset.UtcNow, IsSystemTask: true));

        var tools = new TaskDirectiveTools(store, "patrol", NullLogger<TaskDirectiveTools>.Instance);

        var result = await tools.UpdateTaskDirective("- check email\n- check calendar");

        var retrieved = await store.GetAsync("patrol");
        Assert.IsNotNull(retrieved);
        Assert.AreEqual("- check email\n- check calendar", retrieved.Directive);
        StringAssert.Contains(result, "patrol");
    }

    [TestMethod]
    public async Task UpdateTaskDirective_OnlyAffectsTheBoundTask()
    {
        var store = CreateStore();
        await store.SaveAsync(new ScheduledTask(
            "patrol", "0 8 * * *", "do stuff", DateTimeOffset.UtcNow, IsSystemTask: true));
        await store.SaveAsync(new ScheduledTask(
            "weekly-report", "0 9 * * 1", "report", DateTimeOffset.UtcNow));

        var tools = new TaskDirectiveTools(store, "patrol", NullLogger<TaskDirectiveTools>.Instance);
        await tools.UpdateTaskDirective("patrol body");

        Assert.AreEqual("patrol body", (await store.GetAsync("patrol"))!.Directive);
        Assert.IsNull((await store.GetAsync("weekly-report"))!.Directive,
            "Updating one task's directive must not bleed into a sibling task.");
    }

    [TestMethod]
    public async Task UpdateTaskDirective_UnknownTask_DoesNotThrow()
    {
        var store = CreateStore();
        var tools = new TaskDirectiveTools(store, "missing", NullLogger<TaskDirectiveTools>.Instance);

        var result = await tools.UpdateTaskDirective("ignored");

        // Underlying UpdateDirectiveAsync is a no-op; the tool returns its acknowledgement
        // string but no task was written.
        Assert.IsNull(await store.GetAsync("missing"));
        StringAssert.Contains(result, "missing");
    }

    // ── #910: explicit task skills and where rules go ───────────────────────────

    [TestMethod]
    public async Task SetTaskSkills_StoresExistingSkills_AndRefusesUnknownOnes()
    {
        var store = CreateStore();
        await store.SaveAsync(new ScheduledTask("brief", "0 8 * * *", "brief me", DateTimeOffset.UtcNow));
        var skills = new SkillBodyApplierTests.InMemorySkillStore();
        await skills.SaveAsync(new Skill("Briefing-Format", "format", "# format", DateTimeOffset.UtcNow));
        var tools = new TaskDirectiveTools(store, "brief", NullLogger<TaskDirectiveTools>.Instance, skills);

        var refused = await tools.SetTaskSkills(["briefing-format", "nope"]);
        StringAssert.Contains(refused, "'nope'");
        Assert.IsNull((await store.GetAsync("brief"))!.Skills);

        await tools.SetTaskSkills(["briefing-format"]);
        CollectionAssert.AreEqual(new[] { "Briefing-Format" }, (await store.GetAsync("brief"))!.Skills!.ToArray(),
            "the stored skill's own spelling is kept");

        await tools.SetTaskSkills([]);
        Assert.IsNull((await store.GetAsync("brief"))!.Skills);
    }

    [TestMethod]
    public void DirectiveTools_SendDomainRulesToTheDomainSkill()
    {
        var tools = new TaskDirectiveTools(CreateStore(), "patrol", NullLogger<TaskDirectiveTools>.Instance);

        foreach (var name in new[] { "update_task_directive", "edit_task_directive" })
        {
            var tool = tools.Tools.Single(t => t.Name == name);
            StringAssert.Contains(tool.Description, "domain's skill", $"{name} must say where domain rules go");
        }
    }

    [TestMethod]
    public async Task TaskSkillInjection_InjectsNamedSkillsAndTheirRequirements()
    {
        var skills = new SkillBodyApplierTests.InMemorySkillStore();
        await skills.SaveAsync(new Skill("briefing-format", "format", "# Briefing format\nThree bullets.",
            DateTimeOffset.UtcNow, Requires: ["tone"]));
        await skills.SaveAsync(new Skill("tone", "tone", "# Tone\nPlain words.", DateTimeOffset.UtcNow));
        var task = new ScheduledTask("brief", "0 8 * * *", "brief me", DateTimeOffset.UtcNow,
            Skills: ["briefing-format", "gone"]);

        var messages = await TaskSkillInjection.BuildAsync(skills, task, [], NullLogger.Instance);

        Assert.AreEqual(3, messages.Count);
        Assert.IsTrue(messages[0].Text!.StartsWith("Skill: briefing-format\n", StringComparison.Ordinal));
        StringAssert.Contains(messages[0].Text, "the scheduled task 'brief' requires it");
        Assert.IsTrue(messages[1].Text!.StartsWith("Skill: tone\n", StringComparison.Ordinal));
        StringAssert.Contains(messages[2].Text, "'gone', which does not exist");
    }

    [TestMethod]
    public async Task TaskSkillInjection_SkipsBodiesAlreadyInContext()
    {
        var skills = new SkillBodyApplierTests.InMemorySkillStore();
        await skills.SaveAsync(new Skill("briefing-format", "format", "# format", DateTimeOffset.UtcNow));
        var task = new ScheduledTask("brief", "0 8 * * *", "brief me", DateTimeOffset.UtcNow, Skills: ["briefing-format"]);

        var messages = await TaskSkillInjection.BuildAsync(skills, task,
            [new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.System, "Skill: briefing-format\n# recalled")],
            NullLogger.Instance);

        Assert.AreEqual(0, messages.Count);
    }

    private FileScheduledTaskStore CreateStore() =>
        new(Path.Combine(_tempDir, "scheduled-tasks.json"),
            NullLogger<FileScheduledTaskStore>.Instance);
}
