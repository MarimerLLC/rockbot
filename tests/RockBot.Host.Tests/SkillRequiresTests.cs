using RockBot.Host;

namespace RockBot.Host.Tests;

/// <summary>
/// #910: how Requires links expand (depth, cycles, cap, size) and how they are kept pointing at real
/// skills when skills are renamed, merged or deleted.
/// </summary>
[TestClass]
public class SkillRequiresTests
{
    private static Skill S(string name, params string[] requires) =>
        new(name, $"{name} summary", $"# {name}\nbody of {name}", DateTimeOffset.UtcNow,
            Requires: requires.Length > 0 ? requires : null);

    private static SkillBodyApplierTests.InMemorySkillStore Store(params Skill[] skills)
    {
        var store = new SkillBodyApplierTests.InMemorySkillStore();
        foreach (var s in skills)
            store.SaveAsync(s).GetAwaiter().GetResult();
        return store;
    }

    [TestMethod]
    public async Task Expand_ReturnsDirectRequirements()
    {
        var guide = S("mcp/adjutant", "email-handling");
        var store = Store(guide, S("email-handling"));

        var expansion = await SkillRequires.ExpandAsync(store, [guide]);

        Assert.AreEqual(1, expansion.Skills.Count);
        Assert.AreEqual("email-handling", expansion.Skills[0].Skill.Name);
        Assert.AreEqual("mcp/adjutant", expansion.Skills[0].RequiredBy);
        Assert.AreEqual(0, expansion.Missing.Count);
    }

    [TestMethod]
    public async Task Expand_FollowsTwoLinksDeep_AndNoFurther()
    {
        var a = S("a", "b");
        var store = Store(a, S("b", "c"), S("c", "d"), S("d"));

        var expansion = await SkillRequires.ExpandAsync(store, [a]);

        CollectionAssert.AreEqual(new[] { "b", "c" }, expansion.Skills.Select(s => s.Skill.Name).ToArray());
        Assert.AreEqual("b", expansion.Skills[1].RequiredBy);
    }

    [TestMethod]
    public async Task Expand_StopsAtCycles()
    {
        var a = S("a", "b");
        var store = Store(a, S("b", "a"));

        var expansion = await SkillRequires.ExpandAsync(store, [a]);

        CollectionAssert.AreEqual(new[] { "b" }, expansion.Skills.Select(s => s.Skill.Name).ToArray());
    }

    [TestMethod]
    public async Task Expand_CapsTheNumberOfSkills()
    {
        var guide = S("guide", "r1", "r2", "r3", "r4", "r5", "r6");
        var store = Store(guide, S("r1"), S("r2"), S("r3"), S("r4"), S("r5"), S("r6"));

        var expansion = await SkillRequires.ExpandAsync(store, [guide]);

        Assert.AreEqual(SkillRequires.MaxSkillsPerTrigger, expansion.Skills.Count);
    }

    [TestMethod]
    public async Task Expand_SkipsLoadedSkills_ButFollowsTheirRequirements()
    {
        var guide = S("guide", "loaded");
        var store = Store(guide, S("loaded", "deeper"), S("deeper"));

        var expansion = await SkillRequires.ExpandAsync(store, [guide],
            new HashSet<string>(["loaded"], StringComparer.OrdinalIgnoreCase));

        CollectionAssert.AreEqual(new[] { "deeper" }, expansion.Skills.Select(s => s.Skill.Name).ToArray());
    }

    [TestMethod]
    public async Task Expand_ReportsMissingNames()
    {
        var guide = S("mcp/adjutant", "email-handling", "gone");
        var store = Store(guide, S("email-handling"));

        var expansion = await SkillRequires.ExpandAsync(store, [guide]);

        Assert.AreEqual(1, expansion.Skills.Count);
        Assert.AreEqual(1, expansion.Missing.Count);
        Assert.AreEqual("gone", expansion.Missing[0].Name);
        Assert.AreEqual("mcp/adjutant", expansion.Missing[0].RequiredBy);
        StringAssert.Contains(SkillRequires.MissingNote(expansion.Missing), "'mcp/adjutant' requires 'gone'");
    }

    [TestMethod]
    public async Task Expand_DoesNotReturnARoot()
    {
        var a = S("a", "b");
        var b = S("b");
        var store = Store(a, b);

        var expansion = await SkillRequires.ExpandAsync(store, [a, b]);

        Assert.AreEqual(0, expansion.Skills.Count);
    }

    [TestMethod]
    public void BodyOf_LongSkill_IsSummaryAndPointer()
    {
        var big = S("big") with { Content = new string('x', SkillRequires.InlineLimit + 1) };

        var body = SkillRequires.BodyOf(big);

        StringAssert.Contains(body, "big summary");
        StringAssert.Contains(body, "get_skill(\"big\")");
        Assert.IsTrue(body.Length < 500);
    }

    [TestMethod]
    public async Task RewriteReferences_Rename_PointsLinksAtTheNewName()
    {
        var store = Store(S("mcp/adjutant", "email-rules"), S("email-rules"), S("other", "email-rules", "x"), S("x"));

        var changed = await SkillRequires.RewriteReferencesAsync(store, "email-rules", "email-handling");

        CollectionAssert.AreEquivalent(new[] { "mcp/adjutant", "other" }, changed.ToArray());
        CollectionAssert.AreEqual(new[] { "email-handling" }, (await store.GetAsync("mcp/adjutant"))!.Requires!.ToArray());
        CollectionAssert.AreEqual(new[] { "email-handling", "x" }, (await store.GetAsync("other"))!.Requires!.ToArray());
    }

    [TestMethod]
    public async Task RewriteReferences_Delete_RemovesLinks_AndClearsEmptyLists()
    {
        var store = Store(S("mcp/adjutant", "email-handling"), S("email-handling"));

        var changed = await SkillRequires.RewriteReferencesAsync(store, "email-handling", newName: null);

        CollectionAssert.AreEqual(new[] { "mcp/adjutant" }, changed.ToArray());
        Assert.IsNull((await store.GetAsync("mcp/adjutant"))!.Requires);
    }

    [TestMethod]
    public async Task RewriteReferences_MergeIntoTheOwner_DropsTheSelfLink()
    {
        // b is merged into a, which required b: a must not end up requiring itself.
        var store = Store(S("a", "b", "c"), S("c"));

        await SkillRequires.RewriteReferencesAsync(store, "b", "a");

        CollectionAssert.AreEqual(new[] { "c" }, (await store.GetAsync("a"))!.Requires!.ToArray());
    }

    [TestMethod]
    public void UsersOf_ListsSkillsThatRequireAName()
    {
        var users = SkillRequires.UsersOf([S("a", "x"), S("b"), S("c", "X")], "x");

        CollectionAssert.AreEqual(new[] { "a", "c" }, users.ToArray());
    }

    [TestMethod]
    public void MergedRequires_UnionsSourcesAndProposal_WithoutMergedNames()
    {
        var byName = new Dictionary<string, IReadOnlyList<string>?>(StringComparer.OrdinalIgnoreCase)
        {
            ["mail-a"] = ["email-handling", "mail-b"],
            ["mail-b"] = ["calendar-rules"],
        };

        var merged = DreamService.MergedRequires("mail", ["extra", "mail-a"], ["mail-a", "mail-b"], byName);

        CollectionAssert.AreEqual(new[] { "extra", "email-handling", "calendar-rules" }, merged.ToArray());
    }

    [TestMethod]
    public async Task ScheduledTaskSkills_Rewrite_FollowsRenameAndDelete()
    {
        var tasks = new InMemoryTaskStore(
            new ScheduledTask("brief", "0 8 * * *", "brief me", DateTimeOffset.UtcNow, Skills: ["briefing-format", "x"]),
            new ScheduledTask("other", "0 9 * * *", "other", DateTimeOffset.UtcNow));

        var renamed = await ScheduledTaskSkills.RewriteReferencesAsync(tasks, "briefing-format", "brief-format");
        CollectionAssert.AreEqual(new[] { "brief" }, renamed.ToArray());
        CollectionAssert.AreEqual(new[] { "brief-format", "x" }, (await tasks.GetAsync("brief"))!.Skills!.ToArray());

        await ScheduledTaskSkills.RewriteReferencesAsync(tasks, "x", null);
        CollectionAssert.AreEqual(new[] { "brief-format" }, (await tasks.GetAsync("brief"))!.Skills!.ToArray());
    }

    internal sealed class InMemoryTaskStore(params ScheduledTask[] tasks) : IScheduledTaskStore
    {
        private readonly Dictionary<string, ScheduledTask> _tasks =
            tasks.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);

        public Task SaveAsync(ScheduledTask task) { _tasks[task.Name] = task; return Task.CompletedTask; }
        public Task<ScheduledTask?> GetAsync(string name) => Task.FromResult(_tasks.GetValueOrDefault(name));
        public Task<IReadOnlyList<ScheduledTask>> ListAsync() =>
            Task.FromResult<IReadOnlyList<ScheduledTask>>(_tasks.Values.OrderBy(t => t.Name).ToList());
        public Task<bool> DeleteAsync(string name) => Task.FromResult(_tasks.Remove(name));
        public Task UpdateLastFiredAsync(string name, DateTimeOffset firedAt) => Task.CompletedTask;
        public Task UpdateDirectiveAsync(string name, string directive)
        {
            if (_tasks.TryGetValue(name, out var t)) _tasks[name] = t with { Directive = directive };
            return Task.CompletedTask;
        }
        public Task<bool> UpdateSkillsAsync(string name, IReadOnlyList<string>? skills)
        {
            if (!_tasks.TryGetValue(name, out var t)) return Task.FromResult(false);
            _tasks[name] = t with { Skills = skills is { Count: > 0 } ? skills : null };
            return Task.FromResult(true);
        }
    }
}
