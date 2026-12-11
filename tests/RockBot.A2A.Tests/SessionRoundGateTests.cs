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
    public async Task IsBusy_SaysWhetherARoundHoldsOrWaitsForTheSession()
    {
        // #948: an entering round phrases its progress report with this — queued behind another
        // round if the session's gate is taken, else answering its question.
        var gate = new SessionRoundGate();
        Assert.IsFalse(gate.IsBusy("s1"), "nothing is running");

        var held = await gate.EnterAsync("s1", CancellationToken.None);
        Assert.IsTrue(gate.IsBusy("s1"), "a running round holds it");
        Assert.IsFalse(gate.IsBusy("s2"), "other sessions are free");

        var waiting = gate.EnterAsync("s1", CancellationToken.None);
        await Task.Delay(50);
        Assert.IsTrue(gate.IsBusy("s1"), "a waiting round keeps it busy");

        held.Dispose();
        using var next = await waiting.WaitAsync(Wait);
        Assert.IsTrue(gate.IsBusy("s1"), "the round that took over holds it");
    }
}
