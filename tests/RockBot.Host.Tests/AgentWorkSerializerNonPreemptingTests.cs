namespace RockBot.Host.Tests;

/// <summary>
/// A background delivery (an A2A result or status) waits for the slot without cutting a
/// schedule short; a user turn still preempts it.
/// </summary>
[TestClass]
public class AgentWorkSerializerNonPreemptingTests
{
    [TestMethod]
    public async Task AcquireWithoutPreempting_WaitsForTheSchedule_WithoutCancellingIt()
    {
        using var serializer = new AgentWorkSerializer();
        IAgentWorkSerializer work = serializer;
        var scheduled = await work.TryAcquireForScheduledAsync("schedule 'patrol'", CancellationToken.None);
        Assert.IsNotNull(scheduled);

        var waiting = work.AcquireWithoutPreemptingAsync("A2A task result", CancellationToken.None);
        await Task.Delay(50);

        Assert.IsFalse(scheduled.Token.IsCancellationRequested, "the schedule keeps running");
        Assert.IsFalse(waiting.IsCompleted, "the delivery waits for it");

        await scheduled.DisposeAsync();
        await using var slot = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("A2A task result", work.CurrentHolder);
    }

    [TestMethod]
    public async Task AcquireForUser_StillPreemptsTheSchedule()
    {
        using var serializer = new AgentWorkSerializer();
        IAgentWorkSerializer work = serializer;
        var scheduled = await work.TryAcquireForScheduledAsync("schedule 'patrol'", CancellationToken.None);
        Assert.IsNotNull(scheduled);

        var waiting = work.AcquireForUserAsync("user session 's'", CancellationToken.None);

        Assert.IsTrue(scheduled.Token.IsCancellationRequested);
        await scheduled.DisposeAsync();
        await using var slot = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
