using Microsoft.Extensions.AI;
using RockBot.Kernel.Store;

namespace RockBot.Kernel.Tests;

/// <summary>
/// Letting a chat control the background runs it started and let the user see and stop them:
/// <see cref="SessionRunner.StopRunAsync"/>, the <c>runs</c> tool's <see cref="RunCommands"/>, and
/// the store's run listing. A stop closes a working run and notes it, ends a queued run's wait at
/// once, recurses to child runs, and hands the run's operations on; a message sent to a run joins a
/// working run's turn or starts a finished one again on its history. The user's own message to a run
/// (<see cref="RunCommands.MessageAsync"/>, from the web UI and the CLI) follows the same rules to
/// any run, whoever started it, and its input is the user's.
/// </summary>
[TestClass]
public sealed class RunControlTests
{
    private const string Note = "Stopped: this run was stopped before it finished.";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private static ModelCatalog Catalog(params (string Alias, IChatClient Client)[] entries) =>
        new([.. entries.Select(e => new ModelEntry(e.Alias, e.Client, 100_000))]);

    private static async Task UntilAsync(Func<bool> condition, string? because = null)
    {
        using var timeout = new CancellationTokenSource(Patience);
        while (!condition())
        {
            try
            {
                await Task.Delay(20, timeout.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException(because ?? "The condition never came true.");
            }
        }
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, string? because = null)
    {
        using var timeout = new CancellationTokenSource(Patience);
        while (!await condition())
        {
            try
            {
                await Task.Delay(20, timeout.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException(because ?? "The condition never came true.");
            }
        }
    }

    // ── Stopping a working run ─────────────────────────────────────────────

    [TestMethod]
    public async Task AWorkingRunStoppedByItsParent_ClosesTheRun_NotesIt_AndSendsNoEvent()
    {
        var inModel = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var run = new ScriptedChatClient
        {
            Before = () => { inModel.TrySetResult(); return release.Task; },
            Delay = TimeSpan.FromMilliseconds(50),
        }.ReplyText("never answers");
        using var fx = await new KernelFixture(models: Catalog(("test", new ScriptedChatClient().ReplyText("Noted.")), ("runtest", run))).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "runtest", "s1");

        await fx.Runner.SubmitAsync("run-1", InputKinds.Task, "work it out", CancellationToken.None);
        await inModel.Task.WaitAsync(Patience); // the run's turn is held in the model call

        Assert.IsTrue(await fx.Runner.StopRunAsync("run-1", byUser: false));
        release.SetResult();
        await fx.Runner.IdleAsync("run-1");
        await fx.Runner.IdleAsync("s1");

        Assert.IsNull((await fx.Store.GetSessionAsync("run-1"))!.OpenRun, "the stopped run is closed");
        var last = (await fx.Store.GetMessagesAsync("run-1")).Last();
        Assert.AreEqual(ChatRole.Assistant, last.Message.Role);
        Assert.AreEqual(Note, last.Message.Text);
        Assert.IsEmpty(await fx.Store.GetMessagesAsync("s1"), "the parent stopped it itself: no event, the tool result says it");
    }

    [TestMethod]
    public async Task AWorkingRunUserStop_ClosesTheRun_AndSendsOneResultEventToTheParent()
    {
        var inModel = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var run = new ScriptedChatClient
        {
            Before = () => { inModel.TrySetResult(); return release.Task; },
            Delay = TimeSpan.FromMilliseconds(50),
        }.ReplyText("never answers");
        using var fx = await new KernelFixture(models: Catalog(("test", new ScriptedChatClient().ReplyText("Noted.")), ("runtest", run))).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "runtest", "s1");

        await fx.Runner.SubmitAsync("run-1", InputKinds.Task, "work it out", CancellationToken.None);
        await inModel.Task.WaitAsync(Patience);

        Assert.IsTrue(await fx.Runner.StopRunAsync("run-1", byUser: true));
        release.SetResult();
        await fx.Runner.IdleAsync("run-1");
        await fx.Runner.IdleAsync("s1");

        var result = (await fx.Store.GetMessagesAsync("s1")).Single(m => m.Message.Text.StartsWith("[Event: run-result]", StringComparison.Ordinal));
        StringAssert.Contains(result.Message.Text, "run-1 was stopped by the user before it finished");
        StringAssert.Contains(result.Message.Text, "Don't start it again unless they ask");
        StringAssert.Contains(result.Message.Text, "sessions/run-1.jsonl");
    }

    // ── Stopping a queued run ──────────────────────────────────────────────

    [TestMethod]
    public async Task AQueuedRun_Stop_MakesNoModelCall_EndsTheWait_AndLeavesTheSlotUsable()
    {
        var options = new KernelOptions { HomeTimeZone = "America/Chicago", MaxIterationsPerRun = 10, DefaultModel = "test", MaxConcurrentBackgroundRuns = 1 };
        var slots = new BackgroundSlots(options);
        var b = new ScriptedChatClient().ReplyText("b done");
        using var fx = await new KernelFixture(
            models: Catalog(("test", new ScriptedChatClient().ReplyText("Noted.")), ("run-b", b)),
            options: options, slots: slots).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("run-b", SessionKinds.Run, "run-b");

        // The only slot is held, so run-b's turn waits for it rather than racing another run for it.
        await slots.AcquireAsync("held", CancellationToken.None);
        await fx.Runner.SubmitAsync("run-b", InputKinds.Task, "task b", CancellationToken.None);
        await UntilAsync(() => slots.Waiting == 1); // run-b waits for the slot

        Assert.IsTrue(await fx.Runner.StopRunAsync("run-b", byUser: false));
        await UntilAsync(async () => (await fx.Store.GetMessagesAsync("run-b")).Count > 0, "the stop was noted");
        Assert.AreEqual(0, slots.Waiting, "the wait ended at once");
        Assert.HasCount(0, b.Requests, "run-b made no model call");
        Assert.AreEqual(1, slots.Running, "the held slot is untouched");
        Assert.AreEqual(Note,
            (await fx.Store.GetMessagesAsync("run-b")).Last().Message.Text, "the queued run's history says why it has no answer");

        slots.Release("held"); // the slot is given back...
        await slots.AcquireAsync("run-b", CancellationToken.None); // ...and the next run can still take it
        Assert.AreEqual(1, slots.Running);
        slots.Release("run-b");
    }

    // ── Stopping a run a restart left queued ───────────────────────────────

    [TestMethod]
    public async Task ARestartedQueuedRun_Stop_ClearsTheOpenRun_SoNoWorkerLoopsOnIt()
    {
        var run = new ScriptedChatClient().ReplyText("should not run");
        using var fx = await new KernelFixture(models: Catalog(("test", new ScriptedChatClient().ReplyText("Noted.")), ("runtest", run))).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "runtest", "s1");
        await fx.Store.SetOpenRunAsync("run-1", "cut-short"); // a restart left it open, no turn yet

        Assert.IsTrue(await fx.Runner.StopRunAsync("run-1", byUser: false));
        Assert.IsNull((await fx.Store.GetSessionAsync("run-1"))!.OpenRun, "the open run is cleared so the worker doesn't loop on it");
        Assert.AreEqual(Note,
            (await fx.Store.GetMessagesAsync("run-1")).Last().Message.Text);

        await fx.Runner.StartAsync(CancellationToken.None); // a restart finds it has no work: no loop, no model call
        Assert.HasCount(0, run.Requests);
    }

    [TestMethod]
    public async Task ARestartedRunWaitingForASlot_Stop_EndsItsWorker_WithNoModelCall()
    {
        var options = new KernelOptions { HomeTimeZone = "UTC", DefaultModel = "test", MaxConcurrentBackgroundRuns = 1 };
        var slots = new BackgroundSlots(options);
        var run = new ScriptedChatClient().ReplyText("should not run");
        using var fx = await new KernelFixture(models: Catalog(("test", run)), options: options, slots: slots).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "test");
        await fx.Store.SetOpenRunAsync("run-1", "cut-short");
        await slots.AcquireAsync("held", CancellationToken.None);
        await fx.Runner.StartAsync(CancellationToken.None); // the restart resumes it, and it waits for the slot
        await UntilAsync(() => slots.Waiting == 1);

        Assert.IsTrue(await fx.Runner.StopRunAsync("run-1", byUser: false));
        await fx.Runner.IdleAsync("run-1").WaitAsync(Patience); // its worker ends, and doesn't loop on the open run

        Assert.IsNull((await fx.Store.GetSessionAsync("run-1"))!.OpenRun);
        Assert.AreEqual(0, slots.Waiting);
        Assert.HasCount(0, run.Requests);
        Assert.HasCount(1, await fx.Store.GetMessagesAsync("run-1"), "the stop is noted once");
        slots.Release("held");
    }

    [TestMethod]
    public async Task List_KeepsAnActiveRun_OlderThanTheNewestFinishedOnes()
    {
        using var fx = await new KernelFixture().InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-old", SessionKinds.Run, "test", "s1");
        await fx.Store.EnqueueAsync("run-old", InputKinds.Task, "still waiting");
        for (var i = 0; i < 12; i++)
            await fx.Store.GetOrCreateSessionAsync($"run-done{i}", SessionKinds.Run, "test", "s1");

        var runs = await fx.Store.ListRunsAsync("s1", all: true, limit: 10);

        Assert.HasCount(10, runs);
        Assert.AreEqual(("run-old", "queued"), (runs[0].Id, runs[0].Status));

        var commands = new RunCommands(fx.Store, fx.Models, () => fx.Runner, fx.Options);
        StringAssert.Contains(await commands.ListAsync((await fx.Store.GetSessionAsync("s1"))!), "there are more");
    }

    // ── A stop recurses to child runs ──────────────────────────────────────

    [TestMethod]
    public async Task AStop_RecursesToChildRuns_AndTheStoppedRunIsNotWoken()
    {
        var inModel = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var run = new ScriptedChatClient
        {
            Before = () => { inModel.TrySetResult(); return release.Task; },
            Delay = TimeSpan.FromMilliseconds(50),
        }.ReplyText("never answers");
        using var fx = await new KernelFixture(models: Catalog(("test", new ScriptedChatClient().ReplyText("Noted.")), ("runtest", run))).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "runtest", "s1");
        await fx.Store.GetOrCreateSessionAsync("run-2", SessionKinds.Run, "runtest", "run-1"); // run-1's child, queued
        await fx.Store.EnqueueAsync("run-2", InputKinds.Task, "child task");
        await fx.Runner.SubmitAsync("run-1", InputKinds.Task, "parent task", CancellationToken.None);
        await inModel.Task.WaitAsync(Patience); // run-1 is working

        Assert.IsTrue(await fx.Runner.StopRunAsync("run-1", byUser: false));
        release.SetResult();
        await fx.Runner.IdleAsync("run-1");
        await fx.Runner.IdleAsync("run-2");

        Assert.AreEqual(Note,
            (await fx.Store.GetMessagesAsync("run-2")).Last().Message.Text, "the child was stopped too");
        Assert.IsFalse(await fx.Store.HasPendingAsync("run-2"), "the child's queued task was dropped");
        var parentTexts = (await fx.Store.GetMessagesAsync("run-1")).Select(m => m.Message.Text).ToList();
        Assert.AreEqual(Note, parentTexts.Last());
        Assert.IsFalse(parentTexts.Any(t => t.StartsWith("[Event: run-result]", StringComparison.Ordinal)),
            "the child was stopped before it could finish and wake the stopped run");
    }

    // ── A stop landing after the turn's work ───────────────────────────────

    [TestMethod]
    public async Task AStopAfterTheTurnsWork_HandsNoOutcomeOn_AndHandsTheOperationsOnce()
    {
        var inModel = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var opsGate = new TaskCompletionSource();
        var handOnReached = new TaskCompletionSource();
        var owners = new GatedOwners(handOnReached, opsGate.Task);
        var run = new ScriptedChatClient { Before = () => { inModel.TrySetResult(); return release.Task; } }.ReplyText("Answered.");
        using var fx = await new KernelFixture(models: Catalog(("test", new ScriptedChatClient().ReplyText("Noted.")), ("runtest", run)),
            operations: owners).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "runtest", "s1");

        await fx.Runner.SubmitAsync("run-1", InputKinds.Task, "work it out", CancellationToken.None);
        await inModel.Task.WaitAsync(Patience);
        release.SetResult(); // the turn's work is done; it is handing the outcome on, held at the operations
        await handOnReached.Task.WaitAsync(Patience); // the turn returned; the hand-on is under way

        Assert.IsTrue(await fx.Runner.StopRunAsync("run-1", byUser: false)); // the stop lands after the work
        opsGate.SetResult(); // the hand-on resumes: it hands the operations over and skips the outcome
        await fx.Runner.IdleAsync("run-1");
        await fx.Runner.IdleAsync("s1");

        var (from, to) = owners.HandOvers.Single();
        Assert.AreEqual("run-1", from);
        Assert.AreEqual("s1", to);
        Assert.IsEmpty(await fx.Store.GetMessagesAsync("s1"), "the stopped run handed no outcome on");
        CollectionAssert.AreEqual(new[] { "work it out", "Answered.", Note },
            (await fx.Store.GetMessagesAsync("run-1")).Select(m => m.Message.Text).ToList(), "the history says the answer was not passed on");
    }

    [TestMethod]
    public async Task AStopAfterTheOutcomeWasHandedOn_StopsNothing_AndTheParentHearsOnlyTheOutcome()
    {
        // The step's history copy fails, so the closing one, after the hand-on, has work to do: held there.
        var sandbox = new HeldSandbox("sessions/run-1.jsonl");
        var parent = new ScriptedChatClient().ReplyText("Noted.").ReplyText("Noted again.");
        using var fx = await new KernelFixture(sandbox: sandbox,
            models: Catalog(("test", parent), ("runtest", new ScriptedChatClient().ReplyText("The answer.")))).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "runtest", "s1");
        await fx.Runner.SubmitAsync("run-1", InputKinds.Task, "work it out", CancellationToken.None);
        await sandbox.Reached.Task.WaitAsync(Patience); // the outcome is handed on, and the run is closing

        var stop = fx.Runner.StopRunAsync("run-1", byUser: true);
        sandbox.Release.SetResult();
        Assert.IsFalse(await stop.WaitAsync(Patience), "it had finished");
        await fx.Runner.IdleAsync("run-1");
        await fx.Runner.IdleAsync("s1");

        var events = (await fx.Store.GetMessagesAsync("s1")).Where(m => m.Message.Text.StartsWith("[Event:", StringComparison.Ordinal)).ToList();
        StringAssert.Contains(events.Single().Message.Text, "Background run run-1 finished.");
        Assert.AreEqual("The answer.", (await fx.Store.GetMessagesAsync("run-1")).Last().Message.Text, "no stop is noted");
    }

    // ── Nothing wakes a stopped run ────────────────────────────────────────

    [TestMethod]
    public async Task AStop_ReachesARunBelowAFinishedChild()
    {
        var inChild = new TaskCompletionSource();
        var hold = new TaskCompletionSource();
        var inRun = new TaskCompletionSource();
        var run = new ScriptedChatClient { Before = () => { inRun.TrySetResult(); return hold.Task; }, Delay = TimeSpan.FromMilliseconds(50) }.ReplyText("no");
        var child = new ScriptedChatClient { Before = () => { inChild.TrySetResult(); return hold.Task; }, Delay = TimeSpan.FromMilliseconds(50) }.ReplyText("no");
        var middle = new ScriptedChatClient();
        var chat = new ScriptedChatClient().ReplyText("Noted.");
        using var fx = await new KernelFixture(models: Catalog(("test", chat), ("m1", run), ("m2", middle), ("m3", child))).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "m1", "s1");
        await fx.Store.GetOrCreateSessionAsync("run-2", SessionKinds.Run, "m2", "run-1"); // ended its turn, waiting for run-3's event
        await fx.Store.GetOrCreateSessionAsync("run-3", SessionKinds.Run, "m3", "run-2");
        await fx.Runner.SubmitAsync("run-3", InputKinds.Task, "deep", CancellationToken.None);
        await fx.Runner.SubmitAsync("run-1", InputKinds.Task, "top", CancellationToken.None);
        await inChild.Task.WaitAsync(Patience);
        await inRun.Task.WaitAsync(Patience);

        Assert.IsTrue(await fx.Runner.StopRunAsync("run-1", byUser: true)); // both are held, so both are marked by now
        hold.SetResult();
        foreach (var id in new[] { "run-3", "run-2", "run-1", "s1" })
            await fx.Runner.IdleAsync(id).WaitAsync(Patience);

        Assert.AreEqual(Note, (await fx.Store.GetMessagesAsync("run-3")).Last().Message.Text);
        Assert.HasCount(0, middle.Requests, "the finished child was not woken");
        Assert.HasCount(1, run.Requests, "the stopped run was not woken");
        Assert.HasCount(1, chat.Requests, "the chat hears of the stop, and nothing after it");
    }

    [TestMethod]
    public async Task AStop_OfARunWaitingForTheOneBelowIt_StopsBoth()
    {
        using var fx = await new KernelFixture().InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "test", "s1"); // its turn ended
        await fx.Store.GetOrCreateSessionAsync("run-2", SessionKinds.Run, "test", "run-1");
        await fx.Store.EnqueueAsync("run-2", InputKinds.Task, "below");

        Assert.IsTrue(await fx.Runner.StopRunAsync("run-1", byUser: false));
        await fx.Runner.IdleAsync("run-1");

        Assert.IsFalse(await fx.Store.HasPendingAsync("run-2"));
        Assert.AreEqual(Note, (await fx.Store.GetMessagesAsync("run-1")).Last().Message.Text);
        Assert.HasCount(0, fx.Model.Requests);
    }

    [TestMethod]
    public async Task ARunStartedWhileItsParentIsBeingStopped_IsStoppedToo()
    {
        var inTool = new TaskCompletionSource();
        var hold = new TaskCompletionSource();
        KernelFixture fx = null!;
        var spawn = AIFunctionFactory.Create(async () =>
        {
            inTool.SetResult();
            await hold.Task; // the stop has been asked for by now, and this doesn't heed it
            await fx.Store.GetOrCreateSessionAsync("run-2", SessionKinds.Run, "test", "run-1");
            await fx.Runner.SubmitAsync("run-2", InputKinds.Task, "late", CancellationToken.None);
            return "started";
        }, "late_spawn");
        var run = new ScriptedChatClient().CallTool("c1", "late_spawn").ReplyText("woken");
        var late = new ScriptedChatClient { Delay = TimeSpan.FromSeconds(30) }.ReplyText("late answer");
        using var fixture = fx = await new KernelFixture(models: Catalog(("test", late), ("m1", run)), tools: [spawn]).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "m1");
        await fx.Runner.SubmitAsync("run-1", InputKinds.Task, "top", CancellationToken.None);
        await inTool.Task.WaitAsync(Patience);

        Assert.IsTrue(await fx.Runner.StopRunAsync("run-1", byUser: false), "a slow tool doesn't hold the answer up");
        hold.SetResult();
        await fx.Runner.IdleAsync("run-1").WaitAsync(Patience);
        await fx.Runner.IdleAsync("run-2").WaitAsync(TimeSpan.FromSeconds(10));

        Assert.AreEqual(Note, (await fx.Store.GetMessagesAsync("run-2")).Last().Message.Text);
        Assert.HasCount(1, run.Requests, "the stopped run was not woken");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AShutdownDuringAStop_IsQuick_AndTheRestartEndsTheStop_NotTheRun(bool heldBelow)
    {
        var inTool = new TaskCompletionSource();
        var hold = new TaskCompletionSource();
        var slow = AIFunctionFactory.Create(async () => { inTool.TrySetResult(); await hold.Task; return "done"; }, "slow");
        var held = new ScriptedChatClient().CallTool("c1", "slow").ReplyText("carried on");
        var first = await new KernelFixture(models: Catalog(("test", held)), tools: [slow]).InitAsync();
        await first.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await first.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "test", "s1");
        await first.Store.GetOrCreateSessionAsync("run-2", SessionKinds.Run, "test", "run-1");
        await first.Runner.SubmitAsync(heldBelow ? "run-2" : "run-1", InputKinds.Task, "work", CancellationToken.None);
        await inTool.Task.WaitAsync(Patience);
        Assert.IsTrue(await first.Runner.StopRunAsync("run-1", byUser: true)); // the tool still holds on

        var down = first.Runner.StopAsync();
        hold.SetResult();
        await down.WaitAsync(TimeSpan.FromSeconds(5));

        var after = new ScriptedChatClient();
        var chat = new ScriptedChatClient().ReplyText("Noted.");
        using var second = await new KernelFixture(databasePath: first.DatabasePath, models: Catalog(("test", new ByFirstMessage(chat, after)))).InitAsync();
        await second.Runner.StartAsync(CancellationToken.None);
        foreach (var id in new[] { "run-2", "run-1", "s1" })
            await second.Runner.IdleAsync(id).WaitAsync(Patience);

        Assert.HasCount(0, after.Requests, "no stopped run went on");
        Assert.AreEqual(Note, (await second.Store.GetMessagesAsync(heldBelow ? "run-2" : "run-1")).Last().Message.Text);
        var heard = (await second.Store.GetMessagesAsync("s1")).Where(m => m.Message.Text.StartsWith("[Event:", StringComparison.Ordinal)).ToList();
        StringAssert.Contains(heard.Single().Message.Text, "run-1 was stopped by the user");
        Assert.IsEmpty(await second.Store.GetStopsAsync(), "the stop has ended");
        first.Dispose();
    }

    [TestMethod]
    public async Task ARunStillLettingGo_TakesNoMessage()
    {
        var inTool = new TaskCompletionSource();
        var hold = new TaskCompletionSource();
        var slow = AIFunctionFactory.Create(async () => { inTool.SetResult(); await hold.Task; return "done"; }, "slow");
        using var fx = await new KernelFixture(model: new ScriptedChatClient().CallTool("c1", "slow"), tools: [slow]).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "test", "s1");
        await fx.Runner.SubmitAsync("run-1", InputKinds.Task, "work", CancellationToken.None);
        await inTool.Task.WaitAsync(Patience);
        var commands = new RunCommands(fx.Store, fx.Models, () => fx.Runner, fx.Options);
        var caller = (await fx.Store.GetSessionAsync("s1"))!;
        await commands.StopAsync(caller, "run-1");

        var refused = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => commands.SendAsync(caller, [], "run-1", "and?"));
        StringAssert.Contains(refused.Message, "still stopping");

        hold.SetResult();
        await fx.Runner.IdleAsync("run-1").WaitAsync(Patience);
        Assert.IsFalse(fx.Runner.IsStopping("run-1"));
    }

    [TestMethod]
    public async Task AFailedHistoryCopy_DoesNotKeepTheStopFromTheParent()
    {
        var chat = new ScriptedChatClient().ReplyText("Noted.");
        using var fx = await new KernelFixture(model: chat, sandbox: new BrokenSandbox("sessions/run-1.jsonl")).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "test", "s1");
        await fx.Store.EnqueueAsync("run-1", InputKinds.Task, "work");

        Assert.IsTrue(await fx.Runner.StopRunAsync("run-1", byUser: true));
        await fx.Runner.IdleAsync("run-1");
        await fx.Runner.IdleAsync("s1");

        StringAssert.Contains((await fx.Store.GetMessagesAsync("s1"))[0].Message.Text, "run-1 was stopped by the user");
        Assert.IsEmpty(await fx.Store.GetStopsAsync());
    }

    [TestMethod]
    public async Task AStoppedRunsWaitingResult_SkipsAFinishedParent_AndReachesTheChat()
    {
        using var fx = await new KernelFixture(model: new ScriptedChatClient().ReplyText("Noted.")).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "test", "s1"); // finished, or its own stop has ended
        await fx.Store.GetOrCreateSessionAsync("run-2", SessionKinds.Run, "test", "run-1");
        await fx.Store.EnqueueAsync("run-2", InputKinds.OperationResult, "op-1 is done");

        Assert.IsTrue(await fx.Runner.StopRunAsync("run-2", byUser: false));
        await fx.Runner.IdleAsync("run-2");
        await fx.Runner.IdleAsync("s1");

        Assert.IsEmpty(await fx.Store.GetMessagesAsync("run-1"), "the run between them is not woken");
        StringAssert.Contains((await fx.Store.GetMessagesAsync("s1"))[0].Message.Text, "op-1 is done");
    }

    // ── What a stopped run had not taken yet ───────────────────────────────

    [TestMethod]
    public async Task AQueuedRunsInputs_AreKeptInItsHistory_TheirSenderSeesTheEnd_AndResultsGoToTheParent()
    {
        var chat = new ScriptedChatClient().ReplyText("Noted.");
        using var fx = await new KernelFixture(model: chat).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "test", "s1");
        await fx.Store.EnqueueAsync("run-1", InputKinds.Task, "the task");
        var typed = await fx.Store.EnqueueAsync("run-1", InputKinds.User, "the user's words");
        await fx.Store.EnqueueAsync("run-1", InputKinds.OperationResult, "op-1 is done");
        using var listening = fx.Runner.Subscribe("run-1", fx.Collect);

        Assert.IsTrue(await fx.Runner.StopRunAsync("run-1", byUser: false));
        await fx.Runner.IdleAsync("run-1");
        await fx.Runner.IdleAsync("s1");

        var texts = (await fx.Store.GetMessagesAsync("run-1")).Select(m => m.Message.Text).ToList();
        CollectionAssert.AreEqual(new[] { "the task", "the user's words", "[Event: operation-result]\nop-1 is done", Note }, texts);
        var delivered = fx.Events.OfType<InputDelivered>().Single(e => e.InboxId == typed);
        Assert.AreEqual(delivered.RunId, fx.Events.OfType<RunFinished>().Single().RunId, "the stream that waits for the message ends");
        StringAssert.Contains(string.Join("|", (await fx.Store.GetMessagesAsync("s1")).Select(m => m.Message.Text)), "op-1 is done");
    }

    [TestMethod]
    public async Task AStoppedRun_HandsItsOperationsToItsParent()
    {
        var inModel = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var owners = new RecordingOwners();
        var run = new ScriptedChatClient
        {
            Before = () => { inModel.TrySetResult(); return release.Task; },
            Delay = TimeSpan.FromMilliseconds(50),
        }.ReplyText("never answers");
        using var fx = await new KernelFixture(models: Catalog(("test", new ScriptedChatClient().ReplyText("Noted.")), ("runtest", run)),
            operations: owners).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "runtest", "s1");

        await fx.Runner.SubmitAsync("run-1", InputKinds.Task, "work it out", CancellationToken.None);
        await inModel.Task.WaitAsync(Patience);
        await fx.Runner.StopRunAsync("run-1", byUser: false);
        release.SetResult();
        await fx.Runner.IdleAsync("run-1");
        await fx.Runner.IdleAsync("s1");

        var (from, to) = owners.HandOvers.Single();
        Assert.AreEqual("run-1", from);
        Assert.AreEqual("s1", to, "the stopped run's operations passed to the session that started it");
    }

    // ── Sending a message to a run ─────────────────────────────────────────

    [TestMethod]
    public async Task ASendToAWorkingRun_IsTakenInTheSameTurn()
    {
        var toolStarted = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var wait = AIFunctionFactory.Create(async () =>
        {
            toolStarted.SetResult();
            await release.Task;
            return "waited";
        }, "wait");
        var run = new ScriptedChatClient().CallTool("c1", "wait").ReplyText("Both done.");
        using var fx = await new KernelFixture(models: Catalog(("test", new ScriptedChatClient().ReplyText("Noted.")), ("runtest", run)),
            tools: [wait]).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "runtest", "s1");
        await fx.Runner.SubmitAsync("run-1", InputKinds.Task, "task", CancellationToken.None);
        await toolStarted.Task.WaitAsync(Patience); // run-1 is working, held in the tool

        var commands = new RunCommands(fx.Store, fx.Models, () => fx.Runner, fx.Options);
        var caller = (await fx.Store.GetSessionAsync("s1"))!;
        var text = await commands.SendAsync(caller, [InputKinds.User], "run-1", "more instructions", CancellationToken.None);
        StringAssert.Contains(text, "joins its current turn");
        release.SetResult();
        await fx.Runner.IdleAsync("run-1");

        Assert.IsFalse(await fx.Store.HasPendingAsync("run-1"), "the running turn took the message");
        var texts = (await fx.Store.GetMessagesAsync("run-1")).Select(m => m.Message.Text).ToList();
        Assert.Contains("more instructions", texts);
        Assert.HasCount(2, run.Requests);
        Assert.IsTrue(run.Requests[1].Any(m => m.Text.Contains("more instructions")), "the turn's next model step read it");
    }

    [TestMethod]
    public async Task ASendToAFinishedRun_StartsItAgain_AndItsOutcomeReachesTheParent()
    {
        var run = new ScriptedChatClient().ReplyText("First answer.").ReplyText("Second answer.");
        using var fx = await new KernelFixture(models: Catalog(
            ("test", new ScriptedChatClient().ReplyText("Noted.").ReplyText("Noted.").ReplyText("Noted.")),
            ("runtest", run))).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "runtest", "s1");
        await fx.Runner.SubmitAsync("run-1", InputKinds.Task, "task", CancellationToken.None);
        await fx.Runner.IdleAsync("run-1");
        await fx.Runner.IdleAsync("s1"); // the first outcome reached the parent

        var commands = new RunCommands(fx.Store, fx.Models, () => fx.Runner, fx.Options);
        var caller = (await fx.Store.GetSessionAsync("s1"))!;
        var text = await commands.SendAsync(caller, [], "run-1", "follow-up", CancellationToken.None);
        StringAssert.Contains(text, "runs again");
        await fx.Runner.IdleAsync("run-1");
        await fx.Runner.IdleAsync("s1");

        var runTexts = (await fx.Store.GetMessagesAsync("run-1")).Select(m => m.Message.Text).ToList();
        Assert.Contains("follow-up", runTexts);
        Assert.Contains("Second answer.", runTexts);
        var parentTexts = (await fx.Store.GetMessagesAsync("s1")).Select(m => m.Message.Text).ToList();
        Assert.IsTrue(parentTexts.Any(t => t.StartsWith("[Event: run-result]", StringComparison.Ordinal) && t.Contains("Second answer.")),
            "the restarted run's outcome reached the parent");
    }

    [TestMethod]
    public void TheSendKind_IsTheSpawnKindRule_FactoredOut()
    {
        Assert.AreEqual(InputKinds.UserTask, KernelTools.TaskKindOf([InputKinds.User]), "a message from a session the user spoke to carries the user on");
        Assert.AreEqual(InputKinds.UserTask, KernelTools.TaskKindOf([InputKinds.UserTask, InputKinds.WatchChange]));
        Assert.AreEqual(InputKinds.Task, KernelTools.TaskKindOf([]));
        Assert.AreEqual(InputKinds.Task, KernelTools.TaskKindOf([InputKinds.Schedule]));
    }

    [TestMethod]
    public async Task TheSendWaitingRefusal_IsTheSpawnOnes_FactoredOut()
    {
        var options = new KernelOptions { HomeTimeZone = "UTC", MaxConcurrentBackgroundRuns = 1, MaxWaitingBackgroundRuns = 1 };
        var slots = new BackgroundSlots(options);
        await slots.AcquireAsync("test", CancellationToken.None); // the only slot is held
        using var cancel = new CancellationTokenSource();
        var waiting = slots.AcquireAsync("test", cancel.Token); // another waits
        await UntilAsync(() => slots.Waiting == 1);

        StringAssert.Contains(KernelTools.WaitingRefusal(slots, options) ?? "", "already waiting for a slot");
        Assert.IsNull(KernelTools.WaitingRefusal(new BackgroundSlots(new KernelOptions()), options), "with no limit there is no refusal");

        using var fx = await new KernelFixture(options: options, slots: slots).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "test", "s1");
        var commands = new RunCommands(fx.Store, fx.Models, () => fx.Runner, fx.Options);
        var caller = (await fx.Store.GetSessionAsync("s1"))!;
        var refused = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => commands.SendAsync(caller, [], "run-1", "again"));
        StringAssert.Contains(refused.Message, "already waiting for a slot");
        Assert.IsFalse(await fx.Store.HasPendingAsync("run-1"), "a refused message is not queued");

        cancel.Cancel();
        try
        {
            await waiting;
        }
        catch (OperationCanceledException)
        {
        }
        slots.Release("test");
    }

    // ── Ownership: another session's run ───────────────────────────────────

    [TestMethod]
    public async Task AnotherSessionsRun_CannotBeListedMessagedOrStopped()
    {
        using var fx = await new KernelFixture().InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("s2", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "test", "s1");
        var commands = new RunCommands(fx.Store, fx.Models, () => fx.Runner, fx.Options);
        var stranger = (await fx.Store.GetSessionAsync("s2"))!;

        Assert.AreEqual("This session has started no background runs.", await commands.ListAsync(stranger, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await commands.SendAsync(stranger, [], "run-1", "message", CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await commands.StopAsync(stranger, "run-1", CancellationToken.None));

        var owner = (await fx.Store.GetSessionAsync("s1"))!;
        Assert.Contains("run-1", await commands.ListAsync(owner, CancellationToken.None), "the session that started it sees it");
    }

    // ── A stopped run's step count ─────────────────────────────────────────

    private static async Task<Store.RunInfo> ListedAsync(KernelFixture fx, string id) =>
        (await fx.Store.ListRunsAsync(null, all: true, limit: 50)).Single(run => run.Id == id);

    [TestMethod]
    public async Task ARunStoppedBeforeItsFirstModelCall_HasNoSteps()
    {
        using var fx = await new KernelFixture(model: new ScriptedChatClient().ReplyText("should not run")).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "test", "s1");
        await fx.Store.SetOpenRunAsync("run-1", "cut-short"); // a restart left it open, and no call was made

        Assert.IsTrue(await fx.Runner.StopRunAsync("run-1", byUser: false));
        var run = await ListedAsync(fx, "run-1");
        Assert.AreEqual(0, run.Steps, "the note its stop left is no model call");
        Assert.AreEqual(Note, run.Latest, "the listing still shows the note");
    }

    [TestMethod]
    public async Task ARunStoppedTwice_CountsNeitherOfTheTwoNotes()
    {
        var inCall = new TaskCompletionSource();
        var held = new TaskCompletionSource();
        var calls = 0;
        var run = new ScriptedChatClient().ReplyText("First answer.").ReplyText("never answers");
        run.Before = () =>
        {
            if (Interlocked.Increment(ref calls) is 1)
                return Task.CompletedTask; // the run's first answer, which is a step
            inCall.TrySetResult();
            return held.Task;
        };
        using var fx = await new KernelFixture(models: Catalog(("test", new ScriptedChatClient().ReplyText("Noted.")), ("runtest", run))).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "runtest", "s1");
        await fx.Runner.SubmitAsync("run-1", InputKinds.Task, "task", CancellationToken.None);
        await fx.Runner.IdleAsync("run-1");
        Assert.AreEqual(1, (await ListedAsync(fx, "run-1")).Steps, "its one answer is a step");

        foreach (var message in new[] { "more work", "and more" })
        {
            (inCall, held) = (new TaskCompletionSource(), new TaskCompletionSource());
            await fx.Runner.SubmitAsync("run-1", InputKinds.User, message, CancellationToken.None);
            await inCall.Task.WaitAsync(Patience); // the run is held in its model call

            Assert.IsTrue(await fx.Runner.StopRunAsync("run-1", byUser: false));
            held.SetResult();
            await fx.Runner.IdleAsync("run-1");
        }

        var stopped = await ListedAsync(fx, "run-1");
        Assert.AreEqual(1, stopped.Steps, "neither note is a step, and the answer it stopped for is");
        Assert.AreEqual(Note, stopped.Latest);
        Assert.AreEqual(2, (await fx.Store.GetMessagesAsync("run-1")).Count(m => m.Message.Text == Note), "both stops are noted");
    }

    [TestMethod]
    public async Task AnAnswerWordForWordLikeTheNote_IsStillAStep()
    {
        using var fx = await new KernelFixture(model: new ScriptedChatClient().ReplyText(Note)).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "test", "s1");
        await fx.Runner.SubmitAsync("run-1", InputKinds.Task, "task", CancellationToken.None);
        await fx.Runner.IdleAsync("run-1");

        Assert.AreEqual(1, (await ListedAsync(fx, "run-1")).Steps, "the model wrote it, so it counts as it is");
    }

    // ── Listing ────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task List_ShowsActiveFirst_AndClipsTheTaskAndLatest()
    {
        using var fx = await new KernelFixture().InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-running", SessionKinds.Run, "test", "s1");
        await fx.Store.EnqueueAsync("run-running", InputKinds.Task, new string('t', 250));
        await fx.Store.AppendMessagesAsync("run-running", [new ChatMessage(ChatRole.Assistant, new string('l', 350))]);
        await fx.Store.SetOpenRunAsync("run-running", "open");
        await fx.Store.GetOrCreateSessionAsync("run-queued", SessionKinds.Run, "test", "s1");
        await fx.Store.EnqueueAsync("run-queued", InputKinds.Task, "queued task");
        await fx.Store.GetOrCreateSessionAsync("run-done", SessionKinds.Run, "test", "s1");
        await fx.Store.GetOrCreateSessionAsync("run-tool", SessionKinds.Run, "test", "s1");
        await fx.Store.AppendMessagesAsync("run-tool",
            [new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "mytool")])]);

        var commands = new RunCommands(fx.Store, fx.Models, () => fx.Runner, fx.Options);
        var caller = (await fx.Store.GetSessionAsync("s1"))!;
        var text = await commands.ListAsync(caller, CancellationToken.None);

        var running = text.IndexOf("run-running", StringComparison.Ordinal);
        var queued = text.IndexOf("run-queued", StringComparison.Ordinal);
        var done = text.IndexOf("run-done", StringComparison.Ordinal);
        var tool = text.IndexOf("run-tool", StringComparison.Ordinal);
        Assert.IsTrue(running >= 0 && queued >= 0 && done >= 0 && tool >= 0, "all four runs are listed");
        Assert.IsLessThan(Math.Min(done, tool), Math.Max(running, queued), "the running and queued runs come before the finished ones");
        StringAssert.Contains(text, new string('t', 200) + "…");
        Assert.DoesNotContain(new string('t', 250), text, "the task is clipped to 200 characters");
        StringAssert.Contains(text, new string('l', 300) + "…");
        Assert.DoesNotContain(new string('l', 350), text, "the latest is clipped to 300 characters");
        StringAssert.Contains(text, "(calling mytool)");
        StringAssert.Contains(text, "sessions/run-running.jsonl");
    }

    // ── Stopping a finished run ────────────────────────────────────────────

    [TestMethod]
    public async Task AStopOfAFinishedRun_SaysItIsNotRunning()
    {
        using var fx = await new KernelFixture().InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "test", "s1");
        var commands = new RunCommands(fx.Store, fx.Models, () => fx.Runner, fx.Options);
        var caller = (await fx.Store.GetSessionAsync("s1"))!;

        StringAssert.Contains(await commands.StopAsync(caller, "run-1", CancellationToken.None), "is not running");
        Assert.IsFalse(await fx.Runner.StopRunAsync("run-1", byUser: true), "a finished run is not stopped");
        Assert.IsFalse(await fx.Runner.StopRunAsync("no-such-run", byUser: true), "an unknown id is not a run");
        await fx.Store.GetOrCreateSessionAsync("s2", "user", "test");
        Assert.IsFalse(await fx.Runner.StopRunAsync("s2", byUser: true), "a session that is not a run is not stopped");
    }

    // ── The user's own message to a run ────────────────────────────────────

    [TestMethod]
    public async Task AUserMessageToAWorkingRun_JoinsItsTurnAndSaysSo()
    {
        var inTool = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var wait = AIFunctionFactory.Create(async () => { inTool.SetResult(); await release.Task; return "waited"; }, "wait");
        var run = new ScriptedChatClient().CallTool("c1", "wait").ReplyText("Both done.");
        using var fx = await new KernelFixture(models: Catalog(("test", new ScriptedChatClient().ReplyText("Noted.")), ("runtest", run)),
            tools: [wait]).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "runtest", "s1");
        await fx.Runner.SubmitAsync("run-1", InputKinds.Task, "task", CancellationToken.None);
        await inTool.Task.WaitAsync(Patience); // run-1 is working, held in the tool

        var commands = new RunCommands(fx.Store, fx.Models, () => fx.Runner, fx.Options);
        Assert.AreEqual(RunCommands.RunState.Working, await commands.MessageAsync("run-1", "more instructions", CancellationToken.None));
        release.SetResult();
        await fx.Runner.IdleAsync("run-1");

        Assert.IsFalse(await fx.Store.HasPendingAsync("run-1"), "the running turn took the message");
        Assert.Contains("more instructions", (await fx.Store.GetMessagesAsync("run-1")).Select(m => m.Message.Text));
        Assert.HasCount(2, run.Requests);
        Assert.IsTrue(run.Requests[1].Any(m => m.Text.Contains("more instructions")), "the turn's next model step read it");
    }

    [TestMethod]
    public async Task AUserMessageToAQueuedRun_WaitsWithIt_AndSaysSo()
    {
        var options = new KernelOptions { HomeTimeZone = "UTC", MaxConcurrentBackgroundRuns = 1 };
        var slots = new BackgroundSlots(options);
        await slots.AcquireAsync("held", CancellationToken.None); // the only slot is held, so the run waits
        var run = new ScriptedChatClient().ReplyText("Both done.");
        using var fx = await new KernelFixture(options: options, slots: slots,
            models: Catalog(("test", new ScriptedChatClient().ReplyText("Noted.")), ("runtest", run))).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "runtest", "s1");
        await fx.Runner.SubmitAsync("run-1", InputKinds.Task, "task", CancellationToken.None);
        await UntilAsync(() => slots.Waiting == 1);

        var commands = new RunCommands(fx.Store, fx.Models, () => fx.Runner, fx.Options);
        Assert.AreEqual(RunCommands.RunState.Queued, await commands.MessageAsync("run-1", "and this", CancellationToken.None));
        Assert.HasCount(0, run.Requests, "the run has not started");

        slots.Release("held");
        await fx.Runner.IdleAsync("run-1");
        Assert.Contains("and this", (await fx.Store.GetMessagesAsync("run-1")).Select(m => m.Message.Text));
    }

    [TestMethod]
    public async Task AUserMessageToAFinishedRun_RestartsIt_WithTheMessageAsTheUsersOwn()
    {
        IReadOnlyList<string>? kinds = null;
        var kindsTool = AIFunctionFactory.Create((AIFunctionArguments arguments) =>
        {
            kinds = [.. ToolSet.InputsOf(arguments)];
            return "noted";
        }, "kinds");
        var run = new ScriptedChatClient().ReplyText("First answer.").CallTool("c1", "kinds").ReplyText("Second answer.");
        using var fx = await new KernelFixture(models: Catalog(
            ("test", new ScriptedChatClient().ReplyText("Noted.").ReplyText("Noted.").ReplyText("Noted.")),
            ("runtest", run)), tools: [kindsTool]).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("s2", "user", "test"); // another session: the run is not its
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "runtest", "s1");
        await fx.Runner.SubmitAsync("run-1", InputKinds.Task, "task", CancellationToken.None);
        await fx.Runner.IdleAsync("run-1");
        await fx.Runner.IdleAsync("s1"); // the first outcome reached the session that started it

        var commands = new RunCommands(fx.Store, fx.Models, () => fx.Runner, fx.Options);
        Assert.AreEqual(RunCommands.RunState.Restarted, await commands.MessageAsync("run-1", "follow-up", CancellationToken.None));
        await fx.Runner.IdleAsync("run-1");
        await fx.Runner.IdleAsync("s1");

        Assert.HasCount(1, kinds!, "the message is the user's own, as a run from a chat takes");
        Assert.AreEqual(InputKinds.UserTask, kinds!.Single());
        var runTexts = (await fx.Store.GetMessagesAsync("run-1")).Select(m => m.Message.Text).ToList();
        Assert.Contains("follow-up", runTexts);
        Assert.Contains("Second answer.", runTexts);
        var events = (await fx.Store.GetMessagesAsync("s1")).Where(m => m.Message.Text.StartsWith("[Event: run-result]", StringComparison.Ordinal)).ToList();
        Assert.HasCount(2, events, "the restarted run's outcome reached the session that started it, as ever");
        StringAssert.Contains(events[1].Message.Text, "Second answer.");
        Assert.IsEmpty(await fx.Store.GetMessagesAsync("s2"), "the session that did not start it is told nothing");
    }

    [TestMethod]
    public async Task AUserMessageToARunBeingStopped_IsRefused()
    {
        var inTool = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var wait = AIFunctionFactory.Create(async () => { inTool.SetResult(); await release.Task; return "waited"; }, "wait");
        var run = new ScriptedChatClient().CallTool("c1", "wait").ReplyText("never answers");
        using var fx = await new KernelFixture(models: Catalog(("test", new ScriptedChatClient().ReplyText("Noted.")), ("runtest", run)),
            tools: [wait]).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "runtest", "s1");
        await fx.Runner.SubmitAsync("run-1", InputKinds.Task, "task", CancellationToken.None);
        await inTool.Task.WaitAsync(Patience);

        var stop = fx.Runner.StopRunAsync("run-1", byUser: true); // the stop is marked before it is waited on
        await UntilAsync(() => fx.Runner.IsStopping("run-1"));
        var commands = new RunCommands(fx.Store, fx.Models, () => fx.Runner, fx.Options);
        try
        {
            var refused = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => commands.MessageAsync("run-1", "one more thing", CancellationToken.None));
            StringAssert.Contains(refused.Message, "is still stopping");
            Assert.IsFalse(await fx.Store.HasPendingAsync("run-1"), "a refused message is not queued");
        }
        finally
        {
            release.SetResult(); // a failure above must not leave the run held
        }
        await stop;
        await fx.Runner.IdleAsync("run-1");
    }

    [TestMethod]
    public async Task AUserMessageThatWouldMakeARunWait_IsRefused()
    {
        var options = new KernelOptions { HomeTimeZone = "UTC", MaxConcurrentBackgroundRuns = 1, MaxWaitingBackgroundRuns = 1 };
        var slots = new BackgroundSlots(options);
        await slots.AcquireAsync("held", CancellationToken.None); // the only slot is held
        using var cancel = new CancellationTokenSource();
        var waiting = slots.AcquireAsync("held", cancel.Token); // another waits
        await UntilAsync(() => slots.Waiting == 1);

        using var fx = await new KernelFixture(options: options, slots: slots).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "test", "s1"); // finished, so a message starts it again
        var commands = new RunCommands(fx.Store, fx.Models, () => fx.Runner, fx.Options);
        var refused = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => commands.MessageAsync("run-1", "again", CancellationToken.None));
        StringAssert.Contains(refused.Message, "already waiting for a slot");
        Assert.IsFalse(await fx.Store.HasPendingAsync("run-1"), "a refused message is not queued");

        cancel.Cancel();
        try
        {
            await waiting;
        }
        catch (OperationCanceledException)
        {
        }
        slots.Release("held");
    }

    /// <summary>A workspace whose first copy to one file fails, and whose second waits to be released.</summary>
    private sealed class HeldSandbox(string file) : InMemorySandbox
    {
        private int _copies;

        public TaskCompletionSource Reached { get; } = new();

        public TaskCompletionSource Release { get; } = new();

        public override async Task AppendFileAsync(string path, string content, CancellationToken ct)
        {
            if (path == file && Interlocked.Increment(ref _copies) is var copy and <= 2)
            {
                if (copy == 1)
                    throw new Workspace.SandboxException("down");
                Reached.SetResult();
                await Release.Task;
            }
            await base.AppendFileAsync(path, content, ct);
        }
    }

    /// <summary>A workspace that fails, in a way no one expects, on every copy to one file.</summary>
    private sealed class BrokenSandbox(string file) : InMemorySandbox
    {
        public override Task AppendFileAsync(string path, string content, CancellationToken ct) =>
            path == file ? throw new InvalidOperationException("broken") : base.AppendFileAsync(path, content, ct);
    }

    /// <summary>One model for the chat, whose turns answer the stop's event, and another for every other session.</summary>
    private sealed class ByFirstMessage(ScriptedChatClient chat, ScriptedChatClient other) : IChatClient
    {
        private ScriptedChatClient Pick(IEnumerable<ChatMessage> messages) =>
            messages.Any(m => m.Text.Contains("was stopped by the user")) ? chat : other;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Pick(messages).GetResponseAsync(messages, options, cancellationToken);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Pick(messages).GetStreamingResponseAsync(messages, options, cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class RecordingOwners : Mcp.IOperationOwners
    {
        public List<(string From, string To)> HandOvers { get; } = [];

        public Task HandOverAsync(string from, string to, CancellationToken ct)
        {
            lock (HandOvers)
                HandOvers.Add((from, to));
            return Task.CompletedTask;
        }
    }

    /// <summary>Owners whose hand-over signals it has begun and then waits for a gate, so a test can
    /// hold a run's hand-on and land a stop on it.</summary>
    private sealed class GatedOwners(TaskCompletionSource reached, Task gate) : Mcp.IOperationOwners
    {
        public List<(string From, string To)> HandOvers { get; } = [];

        public async Task HandOverAsync(string from, string to, CancellationToken ct)
        {
            reached.TrySetResult();
            await gate;
            lock (HandOvers)
                HandOvers.Add((from, to));
        }
    }
}
