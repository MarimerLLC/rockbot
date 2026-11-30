using System.Text.Json;
using RockBot.Agent.ActionGate;
using RockBot.Host;

namespace RockBot.Agent.Tests.ActionGate;

/// <summary>
/// #880: the pending-action audit is pruned by the dream's log-retention pass. Lines past the age
/// go first, then the line cap; lines that can't be dated stay; an append during a prune survives.
/// </summary>
[TestClass]
public sealed class PendingActionAuditLogTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private string _dir = null!;
    private PendingActionAuditLog _log = null!;

    [TestInitialize]
    public void Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), "rockbot-audit-prune-" + Guid.NewGuid().ToString("N"));
        _log = new PendingActionAuditLog(Path.Combine(_dir, "audit.jsonl"), time: new FixedClock(Now));
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp */ }
    }

    private Task AppendAsync(string id, DateTimeOffset at) =>
        _log.AppendAsync(new PendingActionAuditEntry { At = at, Event = "pending", ActionId = id });

    private string[] Ids() =>
        [.. File.ReadAllLines(_log.FilePath).Select(l =>
        {
            try { return JsonDocument.Parse(l).RootElement.GetProperty("actionId").GetString()!; }
            catch (JsonException) { return l; }
        })];

    [TestMethod]
    public async Task Prune_DropsLinesOlderThanTheAge_KeepsNewerOnes()
    {
        await AppendAsync("old-1", Now.AddDays(-40));
        await AppendAsync("new-1", Now.AddDays(-10));
        await AppendAsync("old-2", Now.AddDays(-31));
        await AppendAsync("new-2", Now);

        var removed = await _log.PruneAsync(new LogRetentionPolicy(TimeSpan.FromDays(30), 0, 0));

        Assert.AreEqual(2, removed);
        CollectionAssert.AreEqual(new[] { "new-1", "new-2" }, Ids());
    }

    [TestMethod]
    public async Task Prune_ThenCapsTheLineCount()
    {
        for (var i = 0; i < 10; i++)
            await AppendAsync($"a{i}", Now.AddMinutes(i));

        var removed = await _log.PruneAsync(new LogRetentionPolicy(TimeSpan.FromDays(30), 0, 4));

        Assert.AreEqual(6, removed);
        CollectionAssert.AreEqual(new[] { "a6", "a7", "a8", "a9" }, Ids());
    }

    [TestMethod]
    public async Task Prune_KeepsALineItCannotDate()
    {
        await AppendAsync("old", Now.AddDays(-40));
        await File.AppendAllTextAsync(_log.FilePath, "not json at all\n");
        await File.AppendAllTextAsync(_log.FilePath, "{\"event\":\"pending\",\"actionId\":\"undated\"}\n");

        await _log.PruneAsync(new LogRetentionPolicy(TimeSpan.FromDays(30), 0, 0));

        CollectionAssert.AreEqual(new[] { "not json at all", "undated" }, Ids());
    }

    [TestMethod]
    public async Task Prune_DoesNotCountOrRewriteForBlankLinesAlone()
    {
        await AppendAsync("new", Now);
        await File.AppendAllTextAsync(_log.FilePath, "\n\n   \n");
        var before = await File.ReadAllBytesAsync(_log.FilePath);

        Assert.AreEqual(0, await _log.PruneAsync(new LogRetentionPolicy(TimeSpan.FromDays(30), 0, 0)));
        CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(_log.FilePath), "nothing old, so no rewrite");

        await AppendAsync("old", Now.AddDays(-40));
        Assert.AreEqual(1, await _log.PruneAsync(new LogRetentionPolicy(TimeSpan.FromDays(30), 0, 0)),
            "only the dated line counts; the blank ones go with the rewrite");
        CollectionAssert.AreEqual(new[] { "new" }, Ids());
    }

    [TestMethod]
    public async Task Prune_WithNonPositivePolicy_IsANoOp()
    {
        await AppendAsync("old", Now.AddDays(-400));
        var before = await File.ReadAllBytesAsync(_log.FilePath);

        Assert.AreEqual(0, await _log.PruneAsync(new LogRetentionPolicy(TimeSpan.Zero, 0, 0)));
        Assert.AreEqual(0, await _log.PruneAsync(new LogRetentionPolicy(TimeSpan.FromDays(-1), 5, -1)));

        CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(_log.FilePath));
    }

    [TestMethod]
    public async Task Prune_OnAMissingFile_ReturnsZero() =>
        Assert.AreEqual(0, await _log.PruneAsync(new LogRetentionPolicy(TimeSpan.FromDays(30), 0, 100)));

    [TestMethod]
    public async Task AnAppendDuringAPrune_IsNotLost()
    {
        for (var i = 0; i < 2_000; i++)
            await AppendAsync($"old-{i}", Now.AddDays(-60));

        var appends = Enumerable.Range(0, 50).Select(i => Task.Run(() => AppendAsync($"new-{i}", Now))).ToList();
        var prunes = Enumerable.Range(0, 3).Select(_ =>
            Task.Run(() => _log.PruneAsync(new LogRetentionPolicy(TimeSpan.FromDays(30), 0, 0)))).ToList();
        await Task.WhenAll([.. appends, .. prunes]);

        var ids = Ids();
        Assert.AreEqual(50, ids.Length, string.Join(",", ids.Take(5)));
        Assert.IsTrue(ids.All(id => id.StartsWith("new-", StringComparison.Ordinal)));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
