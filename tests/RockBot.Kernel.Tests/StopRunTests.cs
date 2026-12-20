using Microsoft.Extensions.AI;

namespace RockBot.Kernel.Tests;

/// <summary>Issue #988: stopping a run. The user's Stop cancels one turn — the run is closed and
/// the stop noted, while the worker goes on with any pending inputs. A shutdown is untouched: the
/// run stays open, to resume.</summary>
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
        Assert.IsTrue(fx.Runner.CancelTurn("s1"));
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

        Assert.IsFalse(fx.Runner.CancelTurn("s1"), "no turn is running");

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
        Assert.IsTrue(fx.Runner.CancelTurn("s1"));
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
}
