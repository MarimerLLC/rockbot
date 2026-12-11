namespace RockBot.A2A.Tests;

/// <summary>
/// <see cref="SessionRoundGate"/> (#914): InputRequired rounds for one session run one at a time,
/// so concurrent agent calls from a wisp don't interleave their turns in its conversation.
/// </summary>
[TestClass]
public class SessionRoundGateTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [TestMethod]
    public async Task TwoRoundsForOneSession_DoNotOverlap()
    {
        var gate = new SessionRoundGate();

        var first = await gate.EnterAsync("s1", CancellationToken.None);
        var second = gate.EnterAsync("s1", CancellationToken.None);
        await Task.Delay(50);
        Assert.IsFalse(second.IsCompleted, "the second round waits for the first");

        first.Dispose();
        using var held = await second.WaitAsync(Wait);
    }

    [TestMethod]
    public async Task RoundsForDifferentSessions_RunAtTheSameTime()
    {
        var gate = new SessionRoundGate();

        using var one = await gate.EnterAsync("s1", CancellationToken.None);
        using var two = await gate.EnterAsync("s2", CancellationToken.None).WaitAsync(Wait);

        Assert.AreEqual(2, gate.ActiveSessions);
    }

    [TestMethod]
    public async Task ManyConcurrentRounds_OneSession_AtMostOneInside()
    {
        var gate = new SessionRoundGate();
        var inside = 0;
        var maxInside = 0;

        await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            using var round = await gate.EnterAsync("s1", CancellationToken.None);
            var now = Interlocked.Increment(ref inside);
            lock (gate) maxInside = Math.Max(maxInside, now);
            await Task.Delay(5);
            Interlocked.Decrement(ref inside);
        })).WaitAsync(Wait);

        Assert.AreEqual(1, maxInside);
        Assert.AreEqual(0, gate.ActiveSessions, "an entry is dropped once no round holds or waits for it");
    }

    [TestMethod]
    public async Task CancelledWaiter_LeavesNoEntry_AndDoesNotBlockTheNextRound()
    {
        var gate = new SessionRoundGate();
        using var cts = new CancellationTokenSource();

        var first = await gate.EnterAsync("s1", CancellationToken.None);
        var cancelled = gate.EnterAsync("s1", cts.Token);
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled);

        first.Dispose();
        Assert.AreEqual(0, gate.ActiveSessions);
        using var next = await gate.EnterAsync("s1", CancellationToken.None).WaitAsync(Wait);
    }

    [TestMethod]
    public async Task DisposingTwice_ReleasesOnce()
    {
        var gate = new SessionRoundGate();

        var first = await gate.EnterAsync("s1", CancellationToken.None);
        var second = gate.EnterAsync("s1", CancellationToken.None);
        first.Dispose();
        first.Dispose();
        using var held = await second.WaitAsync(Wait);

        var third = gate.EnterAsync("s1", CancellationToken.None);
        await Task.Delay(50);
        Assert.IsFalse(third.IsCompleted, "a second Dispose must not let another round in");
    }

    [TestMethod]
    public async Task OnQueued_FiresOnlyWhenTheRoundHasToWait()
    {
        // #948: an entering round is told whether it queued through the callback, at the moment
        // the gate is decided — a pre-check could go stale before the round enters.
        var gate = new SessionRoundGate();

        var freeQueued = 0;
        using var free = await gate.EnterAsync("s1", CancellationToken.None, () => freeQueued++);
        Assert.AreEqual(0, freeQueued, "the gate was free when the round entered");

        var held = await gate.EnterAsync("s2", CancellationToken.None);
        var queued = 0;
        var waiting = gate.EnterAsync("s2", CancellationToken.None, () => queued++);
        Assert.AreEqual(1, queued, "the round behind a held gate is told once, before it waits");

        held.Dispose();
        using var next = await waiting.WaitAsync(Wait);
        Assert.AreEqual(1, queued, "the callback does not fire again once the gate frees up");
    }

    [TestMethod]
    public async Task CancelledQueuedWait_LeavesNoEntry_Behind()
    {
        // #948: a round cancelled while queued still reported QueuedBehindRound; the gate must
        // not keep its entry alive for it.
        var gate = new SessionRoundGate();
        using var cts = new CancellationTokenSource();

        var held = await gate.EnterAsync("s1", CancellationToken.None);
        var queued = 0;
        var waiting = gate.EnterAsync("s1", cts.Token, () => queued++);
        Assert.AreEqual(1, queued, "it queued behind the held round");
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => waiting);

        held.Dispose();
        Assert.AreEqual(0, gate.ActiveSessions, "the cancelled waiter left no entry behind");
    }

    [TestMethod]
    public async Task AlreadyCancelledToken_DoesNotEnterAFreeGate()
    {
        // #948: a round whose token is already cancelled fails at the door — it must not slip
        // through the fast path into a free gate and report a round it never runs.
        var gate = new SessionRoundGate();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var queued = 0;
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => gate.EnterAsync("s1", cts.Token, () => queued++));

        Assert.AreEqual(0, queued, "the round never queued");
        Assert.AreEqual(0, gate.ActiveSessions, "the entry was dropped again");
    }
}
