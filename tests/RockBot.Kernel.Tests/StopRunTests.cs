using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;

namespace RockBot.Kernel.Tests;

/// <summary>Issue #988: stopping a run. The user's Stop cancels one turn — the run is closed and
/// the stop noted, while the worker goes on with any pending inputs. Only a user thread's open run
/// can be stopped; a stop that lands after the turn's work leaves a finished run alone. A shutdown
/// is untouched: the run stays open, to resume.</summary>
[TestClass]
public sealed class StopRunTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    [TestMethod]
    public async Task AUserStop_ClosesTheRun_NotesIt_AndEndsTheStream()
    {
        var inModel = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var model = new ScriptedChatClient
        {
            Before = () => { inModel.TrySetResult(); return release.Task; },
            Delay = TimeSpan.FromMilliseconds(50),
        }.ReplyText("never answers");
        using var fx = await new KernelFixture(model).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        using var _ = fx.Runner.Subscribe("s1", fx.Collect);

        await fx.Runner.SubmitAsync("s1", "user", "one", CancellationToken.None);
        await inModel.Task.WaitAsync(Patience); // the turn is held in the model call
        Assert.IsTrue(await fx.Runner.CancelTurnAsync("s1"));
        release.SetResult();
        await fx.Runner.IdleAsync("s1");

        Assert.IsNull((await fx.Store.GetSessionAsync("s1"))!.OpenRun, "the stopped run is closed, as an ended run's is");
        var last = (await fx.Store.GetMessagesAsync("s1")).Last();
        Assert.AreEqual(ChatRole.Assistant, last.Message.Role);
        Assert.AreEqual("Stopped: the user stopped this run.", last.Message.Text);
        Assert.AreEqual("The user stopped the run.", fx.Events.OfType<RunFinished>().Single().StopReason);
        StringAssert.Contains(fx.Sandbox.Files["sessions/s1.jsonl"], "Stopped: the user stopped this run.",
            "the stop is noted in the mirrored history too");
    }

    [TestMethod]
    public async Task ACancel_WhenNothingRuns_SaysSo_AndTheSessionStillRuns()
    {
        var model = new ScriptedChatClient().ReplyText("Answered.");
        using var fx = await new KernelFixture(model).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");

        Assert.IsFalse(await fx.Runner.CancelTurnAsync("s1"), "no turn is running");

        await fx.Runner.SubmitAsync("s1", "user", "one", CancellationToken.None);
        await fx.Runner.IdleAsync("s1");

        Assert.AreEqual("Answered.", (await fx.Store.GetMessagesAsync("s1")).Last().Message.Text);
        Assert.IsNull((await fx.Store.GetSessionAsync("s1"))!.OpenRun);
    }

    [TestMethod]
    public async Task AUserStop_LeavesPendingInputs_ToRunInTheNextTurn()
    {
        var inModel = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var model = new ScriptedChatClient
        {
            Before = () => { inModel.TrySetResult(); return release.Task; },
            Delay = TimeSpan.FromMilliseconds(50),
        }.ReplyText("Second answered.");
        using var fx = await new KernelFixture(model).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        using var _ = fx.Runner.Subscribe("s1", fx.Collect);

        await fx.Runner.SubmitAsync("s1", "user", "one", CancellationToken.None);
        await inModel.Task.WaitAsync(Patience);
        await fx.Runner.SubmitAsync("s1", "user", "two", CancellationToken.None); // waits in the inbox
        Assert.IsTrue(await fx.Runner.CancelTurnAsync("s1"));
        release.SetResult();
        await fx.Runner.IdleAsync("s1");

        var texts = (await fx.Store.GetMessagesAsync("s1")).Select(m => m.Message.Text).ToList();
        Assert.Contains("Stopped: the user stopped this run.", texts);
        Assert.AreEqual("Second answered.", texts.Last(), "the input that waited runs in the next turn");
        Assert.HasCount(2, fx.Events.OfType<RunFinished>().ToList(), "the stop ended one run; the next turn ended another");
    }

    [TestMethod]
    public async Task AShutdown_LeavesTheRunOpen_ForARestartToResume()
    {
        var model = new ScriptedChatClient { Delay = TimeSpan.FromSeconds(30) }.ReplyText("never answers");
        using var fx = await new KernelFixture(model).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        using var _ = fx.Runner.Subscribe("s1", fx.Collect);

        await fx.Runner.SubmitAsync("s1", "user", "one", CancellationToken.None);
        while (model.Requests.Count == 0)
            await Task.Delay(10); // the turn is in its model call
        await fx.Runner.StopAsync(); // a shutdown, not a user stop: the run stays open, to resume

        Assert.IsNotNull((await fx.Store.GetSessionAsync("s1"))!.OpenRun, "shutdown leaves the run open");
        Assert.DoesNotContain("Stopped: the user stopped this run.",
            (await fx.Store.GetMessagesAsync("s1")).Select(m => m.Message.Text));
        Assert.IsEmpty(fx.Events.OfType<RunFinished>().ToList(), "no end was announced: the run did not end");
    }

    [TestMethod]
    public async Task AStopAfterTheTurnsWork_ClosesTheRun_AndNothingReRunsIt()
    {
        var model = new ScriptedChatClient().ReplyText("Answered.");
        using var fx = await new KernelFixture(model).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.EnqueueAsync("s1", "user", "one");

        // The turn runs on a source of its own, linked to a shutdown that does not cancel: a stop,
        // not a shutdown — the wiring SessionRunner gives every turn.
        var turn = new CancellationTokenSource();
        using var shutdown = new CancellationTokenSource();
        var inHandOn = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var run = fx.Loop.RunTurnAsync("s1", fx.Collect, turn.Token,
            async _ => { inHandOn.TrySetResult(); await release.Task; }, shutdown.Token);

        await inHandOn.Task.WaitAsync(Patience); // the turn's work is done; it is handing the outcome on
        turn.Cancel(); // the stop lands late, after the work
        release.SetResult();
        await run;

        Assert.IsNull((await fx.Store.GetSessionAsync("s1"))!.OpenRun, "the finished run is closed, late stop or not");
        Assert.DoesNotContain("Stopped: the user stopped this run.",
            (await fx.Store.GetMessagesAsync("s1")).Select(m => m.Message.Text), "a finished run carries no stop note");
        await fx.Runner.StartAsync(CancellationToken.None); // a restart wakes sessions with work: the open run would re-run it
        await fx.Runner.IdleAsync("s1");
        Assert.HasCount(1, fx.Events.OfType<RunStarted>().ToList(), "the turn is not re-run");
    }

    [TestMethod]
    public async Task AStopForABackgroundRunsTurn_IsNotStopped_ItsOutcomeIsHandedOn()
    {
        var inModel = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var model = new ScriptedChatClient
        {
            Before = () => { inModel.TrySetResult(); return release.Task; },
        }.ReplyText("Run answered.").ReplyText("Noted.");
        using var fx = await new KernelFixture(model).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "test", "s1");

        await fx.Runner.SubmitAsync("run-1", InputKinds.Task, "work it out", CancellationToken.None);
        await inModel.Task.WaitAsync(Patience); // the run's turn is held in the model call

        Assert.IsFalse(await fx.Runner.CancelTurnAsync("run-1"), "a background run hands its outcome on");
        release.SetResult();
        await fx.Runner.IdleAsync("run-1");
        await fx.Runner.IdleAsync("s1");

        Assert.AreEqual("Run answered.", (await fx.Store.GetMessagesAsync("run-1")).Last().Message.Text, "the run was not stopped");
        Assert.DoesNotContain("Stopped: the user stopped this run.",
            (await fx.Store.GetMessagesAsync("run-1")).Select(m => m.Message.Text));
        Assert.AreEqual("Noted.", (await fx.Store.GetMessagesAsync("s1")).Last().Message.Text,
            "the outcome was handed on to the session that started the run");
    }

    [TestMethod]
    public async Task AnEarlyStop_ForATurnThatHasNotOpenedItsRun_SaysThereIsNothingToStopYet()
    {
        var model = new ScriptedChatClient().ReplyText("Answered.");
        using var fx = await new KernelFixture(model).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.EnqueueAsync("s1", "user", "one"); // the input waits; no worker yet, no run open

        // Hold the database's write lock, then wake the worker: its turn registers itself, but its
        // SetOpenRunAsync cannot commit until the lock is released — so the session has no open
        // run while the stop is asked, the state an early stop lands in. WAL readers are not held,
        // so the worker's reads and the store check still work.
        await using var blocker = new SqliteConnection($"Data Source={fx.DatabasePath}");
        await blocker.OpenAsync();
        var hold = blocker.CreateCommand();
        hold.CommandText = "BEGIN IMMEDIATE;";
        await hold.ExecuteNonQueryAsync();
        hold.CommandText = "UPDATE sessions SET mirrored_seq = mirrored_seq WHERE id = 's1';";
        await hold.ExecuteNonQueryAsync();

        fx.Runner.Wake("s1"); // a turn starts; it parks on the lock before opening its run
        Assert.IsFalse(await fx.Runner.CancelTurnAsync("s1"), "the turn has not opened its run yet");

        hold.CommandText = "COMMIT;";
        await hold.ExecuteNonQueryAsync(); // let the turn through: it opens its run and answers
        await fx.Runner.IdleAsync("s1");

        Assert.AreEqual("Answered.", (await fx.Store.GetMessagesAsync("s1")).Last().Message.Text,
            "the refused stop left the turn alone");
        Assert.IsNull((await fx.Store.GetSessionAsync("s1"))!.OpenRun);
    }
}
