using Microsoft.Extensions.AI;
using RockBot.Kernel.Store;

namespace RockBot.Kernel.Tests;

/// <summary>The cap on background runs at once: the slots, the turns that take them and `spawn` (#976).</summary>
[TestClass]
public sealed class BackgroundSlotsTests
{
    // A full `dotnet test` runs every test project at once; on a loaded machine a test that is
    // working, only slowly, failed. The same patience as BackgroundTests.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private static KernelOptions Options(int concurrent = 3, int waiting = 10) => new()
    {
        HomeTimeZone = "America/Chicago",
        MaxIterationsPerRun = 10,
        DefaultModel = "test",
        MaxConcurrentBackgroundRuns = concurrent,
        MaxWaitingBackgroundRuns = waiting,
    };

    [TestMethod]
    public async Task TheGlobalCap_HoldsTheSecondTurnUntilTheFirstReleases()
    {
        var slots = new BackgroundSlots(new KernelOptions { MaxConcurrentBackgroundRuns = 1 });
        await slots.AcquireAsync("strong", CancellationToken.None);
        Assert.AreEqual(1, slots.Running);

        var second = slots.AcquireAsync("strong", CancellationToken.None);
        await UntilAsync(() => slots.Waiting == 1);
        Assert.IsFalse(second.IsCompleted, "the second turn waits for the slot");

        slots.Release("strong");
        await second;
        Assert.AreEqual(1, slots.Running, "the second turn holds the freed slot");
        slots.Release("strong");
        Assert.AreEqual(0, slots.Running);
    }

    [TestMethod]
    public async Task ThePerModelCap_Holds_ATurnOnTheSameModel_WithAGlobalCapThatHasRoom()
    {
        var slots = new BackgroundSlots(new KernelOptions { MaxConcurrentBackgroundRuns = 3, MaxConcurrentRunsPerModel = { ["local"] = 1 } });
        await slots.AcquireAsync("local", CancellationToken.None);
        Assert.AreEqual(1, slots.Running);

        // The global cap has room, but the model's own is full, so the turn waits. The alias is
        // compared case-insensitively.
        var second = slots.AcquireAsync("LOCAL", CancellationToken.None);
        await UntilAsync(() => slots.Waiting == 1);
        Assert.IsFalse(second.IsCompleted, "the model's own cap holds it");

        slots.Release("local"); // frees the model's slot, and one global slot with it
        await second;
        Assert.AreEqual(1, slots.Running, "the waiting turn now holds the freed slot");
        Assert.AreEqual(0, slots.Waiting);
        slots.Release("local");
        Assert.AreEqual(0, slots.Running);
    }

    [TestMethod]
    public async Task AnUncappedAlias_OnlyObeysTheGlobalCap()
    {
        var slots = new BackgroundSlots(new KernelOptions { MaxConcurrentBackgroundRuns = 2, MaxConcurrentRunsPerModel = { ["local"] = 1 } });
        await slots.AcquireAsync("strong", CancellationToken.None);
        await slots.AcquireAsync("strong", CancellationToken.None);
        Assert.AreEqual(2, slots.Running, "another model's cap does not hold these");

        var third = slots.AcquireAsync("strong", CancellationToken.None);
        await UntilAsync(() => slots.Waiting == 1);
        Assert.IsFalse(third.IsCompleted, "the global cap holds it");

        slots.Release("strong");
        await third;
        slots.Release("strong");
        slots.Release("strong");
        Assert.AreEqual(0, slots.Running);
    }

    [TestMethod]
    public async Task ATurnWaitingOnAFullModel_HoldsNoGlobalSlot()
    {
        var slots = new BackgroundSlots(new KernelOptions { MaxConcurrentBackgroundRuns = 2, MaxConcurrentRunsPerModel = { ["local"] = 1 } });
        await slots.AcquireAsync("local", CancellationToken.None);
        var second = slots.AcquireAsync("local", CancellationToken.None);
        await UntilAsync(() => slots.Waiting == 1);

        var other = slots.AcquireAsync("strong", CancellationToken.None);
        Assert.IsTrue(other.IsCompletedSuccessfully, "the waiting local turn does not hold the second global slot");

        slots.Release("strong");
        slots.Release("local");
        await second;
        slots.Release("local");
        Assert.AreEqual(0, slots.Running);
    }

    [TestMethod]
    public async Task NoLimit_MeansTurnsNeverWait()
    {
        var slots = new BackgroundSlots(new KernelOptions { MaxConcurrentBackgroundRuns = 0, MaxConcurrentRunsPerModel = { ["local"] = 0 } });
        for (var i = 0; i < 5; i++)
            await slots.AcquireAsync("local", CancellationToken.None);
        Assert.AreEqual(0, slots.Waiting, "nothing waits when there is no cap");
        Assert.AreEqual(0, slots.Running, "no slot is held when there is no cap");

        for (var i = 0; i < 5; i++)
            slots.Release("local");
        Assert.AreEqual(0, slots.Running);
    }

    [TestMethod]
    public async Task AWaitingAcquire_IsCancelledByItsToken()
    {
        var slots = new BackgroundSlots(new KernelOptions { MaxConcurrentBackgroundRuns = 1 });
        await slots.AcquireAsync("strong", CancellationToken.None);
        using var cancel = new CancellationTokenSource();
        var waiting = slots.AcquireAsync("strong", cancel.Token);
        await UntilAsync(() => slots.Waiting == 1);

        cancel.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await waiting);
        Assert.AreEqual(1, slots.Running, "the cancelled turn holds nothing");
        Assert.AreEqual(0, slots.Waiting);

        slots.Release("strong");
    }

    [TestMethod]
    public async Task ACancelledAcquire_GivesBackWhatItTook()
    {
        var slots = new BackgroundSlots(new KernelOptions { MaxConcurrentBackgroundRuns = 2, MaxConcurrentRunsPerModel = { ["local"] = 1 } });
        await slots.AcquireAsync("local", CancellationToken.None); // takes the model's only slot and one global slot
        using var cancel = new CancellationTokenSource();
        var waiting = slots.AcquireAsync("local", cancel.Token); // takes the last global slot, waits on the model's
        await UntilAsync(() => slots.Waiting == 1);

        cancel.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await waiting);
        Assert.AreEqual(0, slots.Waiting);

        // The global slot it took on the way is back: another model's turn runs at once.
        await slots.AcquireAsync("strong", CancellationToken.None);
        Assert.AreEqual(2, slots.Running);
        slots.Release("local");
        slots.Release("strong");
    }

    [TestMethod]
    public async Task RunningAndWaiting_CountTheTurns()
    {
        var slots = new BackgroundSlots(new KernelOptions { MaxConcurrentBackgroundRuns = 1 });
        Assert.AreEqual(0, slots.Running);
        Assert.AreEqual(0, slots.Waiting);

        await slots.AcquireAsync("strong", CancellationToken.None);
        Assert.AreEqual(1, slots.Running);
        Assert.AreEqual(0, slots.Waiting);

        var waiting = slots.AcquireAsync("strong", CancellationToken.None);
        await UntilAsync(() => slots.Waiting == 1);
        Assert.AreEqual(1, slots.Running, "the waiting turn does not run");
        Assert.AreEqual(1, slots.Waiting);

        slots.Release("strong");
        await waiting;
        Assert.AreEqual(1, slots.Running);
        Assert.AreEqual(0, slots.Waiting);
        slots.Release("strong");
        Assert.AreEqual(0, slots.Running);
    }

    [TestMethod]
    public async Task TwoBackgroundRuns_NeverRunTurnsAtTheSameTime_UnderOneSlot()
    {
        var slots = new BackgroundSlots(Options(concurrent: 1));
        var run = new ScriptedChatClient().ReplyText("a done").ReplyText("b done");
        var entered = 0;
        var gate = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var secondChecked = new TaskCompletionSource();
        var firstTask = "";
        var secondSawFirstFinished = false;
        using var fx = await new KernelFixture(client: new ByKind(new ScriptedChatClient(), run), options: Options(concurrent: 1), slots: slots).InitAsync();
        // Hold the first turn in the model until the test releases it, so the slot is held while it runs.
        run.Before = async () =>
        {
            if (Interlocked.Increment(ref entered) == 1)
            {
                firstTask = LastMessage(run);
                gate.TrySetResult();
                await release.Task;
            }
            else
            {
                secondSawFirstFinished = (await fx.Store.GetSessionAsync(firstTask.Contains("for a") ? "run-a" : "run-b"))!.OpenRun is null;
                secondChecked.TrySetResult();
            }
        };
        await fx.Store.GetOrCreateSessionAsync("run-a", SessionKinds.Run, "test");
        await fx.Store.GetOrCreateSessionAsync("run-b", SessionKinds.Run, "test");

        await fx.Runner.SubmitAsync("run-a", InputKinds.Task, "task for a", CancellationToken.None);
        await fx.Runner.SubmitAsync("run-b", InputKinds.Task, "task for b", CancellationToken.None);
        await gate.Task.WaitAsync(Patience); // the first run's turn is in the model, holding the slot

        // The second turn waits for the slot: it has not called the model.
        await UntilAsync(() => slots.Waiting == 1);
        Assert.AreEqual(1, Requests(run), "the second turn has not called the model");

        // The model records a request before the hook runs, so wait for the hook's own signal,
        // not for the request count: the second turn has reached the model once it fires.
        release.SetResult();
        await secondChecked.Task.WaitAsync(Patience);
        Assert.IsTrue(secondSawFirstFinished, "the second turn started only after the first one finished");
        await fx.Runner.IdleAsync("run-a");
        await fx.Runner.IdleAsync("run-b");
    }

    [TestMethod]
    public async Task AUserSession_RunsWhileABackgroundSlotIsHeld()
    {
        var slots = new BackgroundSlots(Options(concurrent: 1));
        var user = new ScriptedChatClient().ReplyText("Answered.");
        var run = new ScriptedChatClient().ReplyText("Held.");
        var inModel = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        run.Before = () =>
        {
            inModel.TrySetResult();
            return release.Task;
        };
        using var fx = await new KernelFixture(client: new ByKind(user, run), options: Options(concurrent: 1), slots: slots).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("run-hold", SessionKinds.Run, "test");
        await fx.Runner.SubmitAsync("run-hold", InputKinds.Task, "hold the slot", CancellationToken.None);
        await inModel.Task.WaitAsync(Patience); // the run holds the only slot

        await fx.RunAsync("hello"); // a user session never waits for a slot

        Assert.AreEqual("Answered.", (await fx.Store.GetMessagesAsync("s1")).Last().Message.Text);
        Assert.IsNotNull((await fx.Store.GetSessionAsync("run-hold"))!.OpenRun, "the run still holds the slot");

        release.SetResult();
        await fx.Runner.StopAsync();
    }

    [TestMethod]
    public async Task ASpawn_SaysTheRunIsQueued_WhenEverySlotIsBusy()
    {
        var options = Options(concurrent: 1);
        var slots = new BackgroundSlots(options);
        var user = new ScriptedChatClient().ReplyText("Noted.");
        var child = new ScriptedChatClient().ReplyText("Held.").ReplyText("Done.");
        var inModel = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        child.Before = () =>
        {
            inModel.TrySetResult();
            return release.Task;
        };
        using var fx = await new KernelFixture(client: new ByKind(user, child), options: options, slots: slots).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-hold", SessionKinds.Run, "test");
        await fx.Runner.SubmitAsync("run-hold", InputKinds.Task, "hold the slot", CancellationToken.None);
        await inModel.Task.WaitAsync(Patience); // the only slot is held

        var spawn = KernelTools.Create(fx.Store, fx.Models, () => fx.Runner, fx.Options, fx.Time).Single(t => t.Name == "spawn");
        var result = await spawn.InvokeAsync(await SpawnArgumentsAsync(fx, "s1", "Work it out."), CancellationToken.None);

        StringAssert.Contains(result?.ToString(), "Started background run run-");
        StringAssert.Contains(result?.ToString(), $"All {options.MaxConcurrentBackgroundRuns} background slots are busy");
        StringAssert.Contains(result?.ToString(), "queued and starts when one frees");

        release.SetResult();
        await UntilAsync(() => Requests(child) == 2, "the queued run starts when the slot frees");
        await fx.Runner.StopAsync();
    }

    [TestMethod]
    public async Task ASpawn_IsRefused_WhenTooManyRunsAreAlreadyWaiting()
    {
        var options = Options(concurrent: 1, waiting: 1);
        var slots = new BackgroundSlots(options);
        var user = new ScriptedChatClient().ReplyText("Noted.");
        var child = new ScriptedChatClient().ReplyText("Held.").ReplyText("Done.");
        var inModel = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        child.Before = () =>
        {
            inModel.TrySetResult();
            return release.Task;
        };
        using var fx = await new KernelFixture(client: new ByKind(user, child), options: options, slots: slots).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-hold", SessionKinds.Run, "test");
        await fx.Runner.SubmitAsync("run-hold", InputKinds.Task, "hold the slot", CancellationToken.None);
        await inModel.Task.WaitAsync(Patience); // the only slot is held

        var spawn = KernelTools.Create(fx.Store, fx.Models, () => fx.Runner, fx.Options, fx.Time).Single(t => t.Name == "spawn");
        var first = await spawn.InvokeAsync(await SpawnArgumentsAsync(fx, "s1", "First."), CancellationToken.None);
        StringAssert.Contains(first?.ToString(), "queued and starts when one frees");
        await UntilAsync(() => slots.Waiting == 1); // the started run waits for the slot

        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            async () => await spawn.InvokeAsync(await SpawnArgumentsAsync(fx, "s1", "Second."), CancellationToken.None));
        StringAssert.Contains(error.Message, "Not started: 1 background runs are already waiting for a slot");

        release.SetResult();
        await fx.Runner.StopAsync();
    }

    /// <summary>The arguments a tool call gets from the loop, so a test can call `spawn` itself.</summary>
    private static async Task<AIFunctionArguments> SpawnArgumentsAsync(KernelFixture fx, string sessionId, string prompt) =>
        new(new Dictionary<string, object?> { ["prompt"] = prompt })
        {
            Context = new Dictionary<object, object?> { [ToolSet.SessionKey] = (await fx.Store.GetSessionAsync(sessionId))! },
        };

    private static int Requests(ScriptedChatClient model)
    {
        lock (model.Requests)
            return model.Requests.Count;
    }

    private static string LastMessage(ScriptedChatClient model)
    {
        lock (model.Requests)
            return model.Requests[^1][^1].Text;
    }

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

    /// <summary>Answers a run session from one script and a user session from another, read from the system prompt.</summary>
    private sealed class ByKind(ScriptedChatClient user, ScriptedChatClient run) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Pick(messages).GetResponseAsync(messages, options, cancellationToken);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Pick(messages).GetStreamingResponseAsync(messages, options, cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }

        private ScriptedChatClient Pick(IEnumerable<ChatMessage> messages) =>
            messages.First().Text.Contains("This is a run session.") ? run : user;
    }
}