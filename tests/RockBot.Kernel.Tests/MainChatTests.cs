using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using RockBot.Kernel.Store;

namespace RockBot.Kernel.Tests;

/// <summary>The Main conversation, the paged history, the stored feed's window and the runner's all-session listener.</summary>
[TestClass]
public sealed class MainChatTests
{
    [TestMethod]
    public async Task ADatabaseFromBeforeTheSettingsTable_IsMigrated_AndItsDataStays()
    {
        var time = new ManualTime(new DateTimeOffset(2026, 12, 31, 9, 0, 0, TimeSpan.Zero));
        using var fx = await new KernelFixture(time: time).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", SessionKinds.User, "test");
        await fx.Store.AppendMessagesAsync("s1", [new ChatMessage(ChatRole.User, "from before")]);
        await fx.Store.AddNotificationAsync("s1", "r", "user", "an old note");
        // The schema as it was: the settings table is the migration after these.
        await SqlAsync(fx, "DROP TABLE settings; PRAGMA user_version = 11;");
        SqliteConnection.ClearAllPools(); // a restart: pooled connections still know the old schema

        await fx.Store.InitializeAsync();

        Assert.AreEqual("from before", (await fx.Store.GetMessagesAsync("s1"))[0].Message.Text);
        Assert.AreEqual("an old note", (await fx.Store.GetNotificationsBetweenAsync(time.Now - TimeSpan.FromDays(1), null))[0].Text);
        await fx.Store.SetMainThreadAsync("s1");
        Assert.AreEqual("s1", await fx.Store.GetMainThreadAsync());
    }

    [TestMethod]
    public async Task TheMainPointer_IsSet_Replaced_AndCleared()
    {
        using var fx = await new KernelFixture().InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", SessionKinds.User, "test");
        await fx.Store.GetOrCreateSessionAsync("s2", SessionKinds.User, "test");

        Assert.IsNull(await fx.Store.GetMainThreadAsync());
        await fx.Store.SetMainThreadAsync("s1");
        Assert.AreEqual("s1", await fx.Store.GetMainThreadAsync());
        await fx.Store.SetMainThreadAsync("s2"); // one at a time: the new one replaces it
        Assert.AreEqual("s2", await fx.Store.GetMainThreadAsync());
        await fx.Store.ClearMainThreadAsync("s1"); // not the one it is: nothing changes
        Assert.AreEqual("s2", await fx.Store.GetMainThreadAsync());
        await fx.Store.ClearMainThreadAsync("s2");
        Assert.IsNull(await fx.Store.GetMainThreadAsync());
    }

    [TestMethod]
    public async Task TheMainPointer_IsIgnored_OnceItsSessionIsGoneOrArchived()
    {
        using var fx = await new KernelFixture().InitAsync();
        await fx.Store.SetMainThreadAsync("never-existed");
        Assert.IsNull(await fx.Store.GetMainThreadAsync(), "no such session");

        await fx.Store.GetOrCreateSessionAsync("s1", SessionKinds.User, "test");
        await fx.Store.SetMainThreadAsync("s1");
        await fx.Store.ArchiveSessionAsync("s1");
        Assert.IsNull(await fx.Store.GetMainThreadAsync(), "archived");
    }

    [TestMethod]
    public async Task TheMainThread_IsListedFirst_EvenBeyondTheLimit()
    {
        var time = new ManualTime(new DateTimeOffset(2026, 12, 31, 9, 0, 0, TimeSpan.Zero));
        using var fx = await new KernelFixture(time: time).InitAsync();
        var store = new KernelStore(fx.DatabasePath, time); // the clock the messages are stamped with
        for (var i = 1; i <= 4; i++)
        {
            await store.GetOrCreateSessionAsync($"s{i}", SessionKinds.User, "test");
            time.Now += TimeSpan.FromMinutes(1);
            await store.AppendMessagesAsync($"s{i}", [new ChatMessage(ChatRole.User, $"message {i}")]);
        }
        await store.SetMainThreadAsync("s1"); // the thread with the oldest last activity

        var list = await store.ListSessionsAsync([SessionKinds.User], 3, CancellationToken.None);

        Assert.HasCount(3, list);
        Assert.AreEqual("s1", list[0].Session.Id, "Main comes first whatever its last activity");
        CollectionAssert.AreEqual(new[] { "s4", "s3" }, list.Skip(1).Select(s => s.Session.Id).ToArray(), "the rest stay newest first");
    }

    [TestMethod]
    public async Task TheHistoryPage_TakesTheNewestVisibleMessagesOldestFirst()
    {
        using var fx = await new KernelFixture().InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", SessionKinds.User, "test");
        await fx.Store.AppendMessagesAsync("s1",
        [
            new ChatMessage(ChatRole.User, "one"),                                        // seq 1, shown
            new ChatMessage(ChatRole.Assistant, ""),                                       // seq 2, no text: not counted
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", "result")]), // seq 3, not shown
            new ChatMessage(ChatRole.User, "two"),                                         // seq 4, shown
            new ChatMessage(ChatRole.Assistant, "three"),                                  // seq 5, shown
        ]);

        var newest = await fx.Store.GetHistoryPageAsync("s1", 2);
        CollectionAssert.AreEqual(new long[] { 4, 5 }, newest.Select(m => m.Sequence).ToArray());
        CollectionAssert.AreEqual(new[] { "two", "three" }, newest.Select(m => m.Message.Text).ToArray());

        var before = await fx.Store.GetHistoryPageAsync("s1", 10, before: 4);
        CollectionAssert.AreEqual(new[] { "one" }, before.Select(m => m.Message.Text).ToArray(), "only the sequences below `before`");

        var whole = await fx.Store.GetHistoryPageAsync("s1", 10);
        CollectionAssert.AreEqual(new[] { "one", "two", "three" }, whole.Select(m => m.Message.Text).ToArray(), "fewer than the limit at the start");

        await fx.Store.CompactAsync("s1", 2, "The user greeted.");
        var compacted = await fx.Store.GetHistoryPageAsync("s1", 10);
        Assert.HasCount(3, compacted, "compacted messages are still shown");
        Assert.IsTrue(compacted[0].Compacted);
    }

    [TestMethod]
    public async Task NotificationsBetween_TakesTheBounds_TheNewestAndOldestFirst()
    {
        var time = new ManualTime(new DateTimeOffset(2026, 12, 31, 9, 0, 0, TimeSpan.Zero));
        using var fx = await new KernelFixture(time: time).InitAsync();
        var store = new KernelStore(fx.DatabasePath, time); // the clock the feed is stamped with
        for (var i = 1; i <= 4; i++)
        {
            await store.AddNotificationAsync("s1", $"r{i}", "schedule", $"note {i}");
            time.Now += TimeSpan.FromMinutes(10);
        }
        // note 1 at 09:00, note 2 at 09:10, note 3 at 09:20, note 4 at 09:30.

        var all = await store.GetNotificationsBetweenAsync(time.Now - TimeSpan.FromHours(1), null);
        CollectionAssert.AreEqual(new[] { "note 1", "note 2", "note 3", "note 4" }, all.Select(n => n.Text).ToArray(), "oldest first");

        var bounded = await store.GetNotificationsBetweenAsync(
            new DateTimeOffset(2026, 12, 31, 9, 10, 0, TimeSpan.Zero), // from, included
            new DateTimeOffset(2026, 12, 31, 9, 30, 0, TimeSpan.Zero), // to, excluded
            limit: 10);
        CollectionAssert.AreEqual(new[] { "note 2", "note 3" }, bounded.Select(n => n.Text).ToArray());

        var limit = await store.GetNotificationsBetweenAsync(time.Now - TimeSpan.FromHours(1), null, limit: 2);
        CollectionAssert.AreEqual(new[] { "note 3", "note 4" }, limit.Select(n => n.Text).ToArray(), "the limit keeps the newest");
    }

    [TestMethod]
    public async Task SubscribeAll_HearsEverySession_AndStopsAfterDispose()
    {
        using var fx = await new KernelFixture(new ScriptedChatClient().ReplyText("one").ReplyText("two").ReplyText("three")).InitAsync();
        var heard = new ConcurrentQueue<TurnEvent>();
        var openAtEnd = new ConcurrentQueue<string?>();
        using var subscription = fx.Runner.SubscribeAll(async e =>
        {
            heard.Enqueue(e);
            if (e is RunFinished)
                openAtEnd.Enqueue((await fx.Store.GetSessionAsync(e.SessionId))!.OpenRun);
        });

        foreach (var id in new[] { "s1", "s2" })
        {
            await fx.Store.GetOrCreateSessionAsync(id, SessionKinds.User, "test");
            await fx.Store.EnqueueAsync(id, InputKinds.User, "hello");
            fx.Runner.Wake(id);
            await fx.Runner.IdleAsync(id);
        }

        CollectionAssert.AreEqual(new[] { "s1", "s2" }, heard.OfType<RunFinished>().Select(e => e.SessionId).ToArray(),
            "both sessions' events reach the listener");
        CollectionAssert.AreEqual(new string?[] { null, null }, openAtEnd.ToArray(), "a run is closed by the time its end is heard");

        subscription.Dispose();
        await fx.Store.EnqueueAsync("s1", InputKinds.User, "again");
        fx.Runner.Wake("s1");
        await fx.Runner.IdleAsync("s1");
        Assert.HasCount(2, heard.OfType<RunFinished>(), "the disposed listener hears nothing more");
    }

    [TestMethod]
    public async Task MainCompactsAtItsLowerLimit_TheOthersAndZeroDoNot()
    {
        // The fixed prompt is near 1,600 tokens; five messages of 8,000 characters push the prompt
        // past 8,000 tokens — the Main limit here — but well under the 60,000 the window's fraction gives.
        var options = new KernelOptions { HomeTimeZone = "UTC", DefaultModel = "test", MainCompactAtTokens = 8_000 };
        var model = new ScriptedChatClient().ReplyText("the summary").ReplyText("main reply").ReplyText("other reply");
        using var fx = await new KernelFixture(model, options: options).InitAsync();
        await SeedLongHistoryAsync(fx, "main");
        await fx.Store.SetMainThreadAsync("main");
        await SeedLongHistoryAsync(fx, "other");

        await fx.RunAsync("go", "main");
        await fx.RunAsync("go", "other");

        Assert.AreEqual("the summary", (await fx.Store.GetSessionAsync("main"))!.Summary, "Main compacted at its lower limit");
        Assert.IsNull((await fx.Store.GetSessionAsync("other"))!.Summary, "another chat keeps the window's fraction");
    }

    [TestMethod]
    public async Task AZeroMainLimit_KeepsTheSameLimitForEveryConversation()
    {
        var options = new KernelOptions { HomeTimeZone = "UTC", DefaultModel = "test", MainCompactAtTokens = 0 };
        var model = new ScriptedChatClient().ReplyText("reply");
        using var fx = await new KernelFixture(model, options: options).InitAsync();
        await SeedLongHistoryAsync(fx, "main");
        await fx.Store.SetMainThreadAsync("main");

        await fx.RunAsync("go", "main");

        Assert.IsNull((await fx.Store.GetSessionAsync("main"))!.Summary, "0: the same limit as every conversation");
    }

    [TestMethod]
    public async Task AMainLimitTheFixedPromptHasOutgrown_LeavesTheUsualLimit()
    {
        var options = new KernelOptions { HomeTimeZone = "UTC", DefaultModel = "test", MainCompactAtTokens = 500 };
        var model = new ScriptedChatClient().ReplyText("short reply").ReplyText("the summary").ReplyText("long reply");
        using var fx = await new KernelFixture(model, options: options).InitAsync();
        await SeedLongHistoryAsync(fx, "main");
        await fx.Store.SetMainThreadAsync("main");

        await fx.RunAsync("go", "main");
        Assert.IsNull((await fx.Store.GetSessionAsync("main"))!.Summary, "under the usual limit, and 500 is below the fixed prompt");

        for (var i = 0; i < 5; i++) // past the 60,000 tokens the window's fraction gives
            await SeedLongHistoryAsync(fx, "main");
        await fx.RunAsync("go", "main");
        Assert.AreEqual("the summary", (await fx.Store.GetSessionAsync("main"))!.Summary, "the usual limit still compacts");
    }

    /// <summary>Five messages of 8,000 characters: a history worth compacting at 8,000 tokens.</summary>
    private static async Task SeedLongHistoryAsync(KernelFixture fx, string sessionId)
    {
        await fx.Store.GetOrCreateSessionAsync(sessionId, SessionKinds.User, "test");
        await fx.Store.AppendMessagesAsync(sessionId,
            [.. Enumerable.Range(0, 5).Select(i => new ChatMessage(ChatRole.User, new string((char)('a' + i), 8_000)))]);
    }

    private static async Task<object?> SqlAsync(KernelFixture fx, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={fx.DatabasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }
}
