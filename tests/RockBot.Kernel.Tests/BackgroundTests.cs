using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using RockBot.Kernel.Store;
using RockBot.Kernel.Workspace;

namespace RockBot.Kernel.Tests;

/// <summary><c>spawn</c>, schedules and the notification channel.</summary>
[TestClass]
public sealed class BackgroundTests
{
    private static readonly DateTimeOffset Morning = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero); // 06:00 in Chicago

    // A full `dotnet test` of the solution runs every test project at once; on a loaded machine one
    // spawn round trip took 16 s, so 10 s failed tests that were working, only slowly.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    [TestMethod]
    public async Task ASpawnedRun_SendsItsOutcomeToItsParent_WhoseReplyIsANotification()
    {
        var parent = new ScriptedChatClient()
            .CallTool("c1", "spawn", new() { ["prompt"] = "Work out the answer." })
            .ReplyText("Started it.")
            .ReplyText("The answer is 42.");
        var child = new ScriptedChatClient().ReplyText("42");
        using var fx = await new KernelFixture(client: new ByKind(parent, child: child), kernelTools: true).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        // Answers only once the parent's first run has ended, so its outcome starts a new parent run instead
        // of joining the first. A fixed delay lost that race when a loaded full test run slowed the parent.
        child.Before = () => RunEndedAsync(fx, "s1", parent, requests: 2);
        var notified = Listen(fx.Notifier);

        await fx.Runner.SubmitAsync("s1", "user", "find the answer", CancellationToken.None);
        var notification = await notified.WaitAsync(Patience);

        Assert.AreEqual("The answer is 42.", notification.Text);
        Assert.AreEqual("s1", notification.SessionId);
        var history = await fx.Store.GetMessagesAsync("s1");
        var resultEvent = history.Single(m => m.Message.Text.StartsWith("[Event: run-result]", StringComparison.Ordinal));
        StringAssert.Contains(resultEvent.Message.Text, "finished.\n\n42");
        Assert.AreEqual("Work out the answer.", child.Requests[0].Last().Text[19..], "the run's task is its first message");
    }

    [TestMethod]
    public async Task AFinishedRun_HandsItsOperationsToItsParent_BeforeItsOutcome()
    {
        var parent = new ScriptedChatClient()
            .CallTool("c1", "spawn", new() { ["prompt"] = "Start the research." })
            .ReplyText("Started it.")
            .ReplyText("Noted.");
        var child = new ScriptedChatClient().ReplyText("It runs as op-1.");
        var owners = new RecordingOwners();
        using var fx = await new KernelFixture(client: new ByKind(parent, child: child), kernelTools: true, operations: owners).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        child.Before = () => RunEndedAsync(fx, "s1", parent, requests: 2);
        var notified = Listen(fx.Notifier);

        await fx.Runner.SubmitAsync("s1", "user", "research it", CancellationToken.None);
        await notified.WaitAsync(Patience);

        var (from, to) = owners.HandOvers.Single();
        StringAssert.StartsWith(from, "run-");
        Assert.AreEqual("s1", to);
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

    [TestMethod]
    public async Task ARepeatingSchedule_FiresIntoItsSession_AndItsReplyIsANotification()
    {
        var time = new ManualTime(Morning);
        var user = new ScriptedChatClient()
            .CallTool("c1", "schedule", new() { ["action"] = "create", ["cron"] = "0 8 * * *", ["prompt"] = "Say good morning." })
            .ReplyText("Scheduled.");
        var scheduled = new ScriptedChatClient().ReplyText("Good morning!");
        using var fx = await new KernelFixture(client: new ByKind(user, schedule: scheduled), kernelTools: true, time: time).InitAsync();
        await fx.RunAsync("every day at 8, say good morning");

        StringAssert.Contains(fx.Events.OfType<ToolCallFinished>().Single().Result, "next fires 2026-12-11 08:00 (America/Chicago)");
        Assert.AreEqual(0, await fx.Scheduler.FireDueAsync(CancellationToken.None), "not due yet");

        var notified = Listen(fx.Notifier);
        time.Now = Morning.AddHours(2).AddSeconds(5);
        Assert.AreEqual(1, await fx.Scheduler.FireDueAsync(CancellationToken.None));
        var notification = await notified.WaitAsync(Patience);

        Assert.AreEqual("Good morning!", notification.Text);
        Assert.AreEqual("schedule", notification.Kind);
        StringAssert.Contains(scheduled.Requests[0].Last().Text, "Say good morning.");
        var schedule = (await fx.Store.ListSchedulesAsync()).Single();
        Assert.AreEqual(new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero), schedule.NextFire, "moved to the next day");
        Assert.AreEqual(0, await fx.Scheduler.FireDueAsync(CancellationToken.None), "a fire happens once");
    }

    [TestMethod]
    public async Task ANotification_CarriesTheTextWrittenBesideToolCalls_NotJustTheLastReply()
    {
        // Item 10 (local): the report came beside the run's last tool call, and the last reply
        // only said "Done."; the user, who sees the run only as its notification, missed the report.
        var time = new ManualTime(Morning);
        var user = new ScriptedChatClient()
            .CallTool("c1", "schedule", new() { ["action"] = "create", ["at"] = "2026-12-11T09:30", ["prompt"] = "Report." })
            .ReplyText("Scheduled.");
        var scheduled = new ScriptedChatClient()
            .Reply(new TextContent("Demand grew 12%."), new FunctionCallContent("c2", "schedule", new Dictionary<string, object?> { ["action"] = "list" }))
            .ReplyText("Done.");
        using var fx = await new KernelFixture(client: new ByKind(user, schedule: scheduled), kernelTools: true, time: time).InitAsync();
        await fx.RunAsync("report at 9:30");

        var notified = Listen(fx.Notifier);
        time.Now = Morning.AddHours(4);
        Assert.AreEqual(1, await fx.Scheduler.FireDueAsync(CancellationToken.None));

        Assert.AreEqual("Demand grew 12%.\n\nDone.", (await notified.WaitAsync(Patience)).Text);
    }

    [TestMethod]
    public async Task AOneShotSchedule_FiresOnce_ThenEnds()
    {
        var time = new ManualTime(Morning);
        var user = new ScriptedChatClient()
            .CallTool("c1", "schedule", new() { ["action"] = "create", ["at"] = "2026-12-11T09:30", ["prompt"] = "Remind me." })
            .ReplyText("Done.");
        var scheduled = new ScriptedChatClient().ReplyText("Reminder!");
        using var fx = await new KernelFixture(client: new ByKind(user, schedule: scheduled), kernelTools: true, time: time).InitAsync();
        await fx.RunAsync("remind me at 9:30");

        time.Now = Morning.AddHours(4);
        Assert.AreEqual(1, await fx.Scheduler.FireDueAsync(CancellationToken.None));
        time.Now = Morning.AddDays(2);
        Assert.AreEqual(0, await fx.Scheduler.FireDueAsync(CancellationToken.None));

        var schedule = (await fx.Store.ListSchedulesAsync()).Single();
        Assert.IsFalse(schedule.Enabled);
        Assert.IsNull(schedule.NextFire);
    }

    [TestMethod]
    [DataRow("""{"action":"create","prompt":"x","cron":"not cron"}""", "not a valid cron expression")]
    [DataRow("""{"action":"create","prompt":"x","at":"2020-01-01T09:00"}""", "is in the past")]
    [DataRow("""{"action":"create","prompt":"x"}""", "either cron or at")]
    [DataRow("""{"action":"create","prompt":"x","cron":"0 8 * * *","time_zone":"Mars/Olympus"}""", "Unknown time zone")]
    [DataRow("""{"action":"cancel","id":"schedule-nope"}""", "no active schedule")]
    [DataRow("""{"action":"gate","id":"schedule-nope","gate":"true"}""", "no active schedule")]
    [DataRow("""{"action":"delete"}""", "Unknown action")]
    public async Task BadScheduleArguments_AreReportedToTheModel(string json, string expected)
    {
        var arguments = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object?>>(json)!;
        var model = new ScriptedChatClient().CallTool("c1", "schedule", arguments).ReplyText("Sorry.");
        using var fx = await new KernelFixture(model, kernelTools: true, time: new ManualTime(Morning)).InitAsync();

        await fx.RunAsync("schedule it");

        StringAssert.Contains(fx.Events.OfType<ToolCallFinished>().Single().Result, expected);
    }

    [TestMethod]
    public async Task ListAndCancel_WorkOnCreatedSchedules()
    {
        var model = new ScriptedChatClient()
            .CallTool("c1", "schedule", new() { ["action"] = "create", ["cron"] = "*/30 * * * *", ["prompt"] = "Check the build." })
            .CallTool("c2", "schedule", new() { ["action"] = "list" })
            .ReplyText("Listed.");
        using var fx = await new KernelFixture(model, kernelTools: true, time: new ManualTime(Morning)).InitAsync();
        await fx.RunAsync("set it up");
        var id = (await fx.Store.ListSchedulesAsync()).Single().Id;

        StringAssert.Contains(fx.Events.OfType<ToolCallFinished>().Last().Result, $"- {id}: cron '*/30 * * * *', next 2026-12-11 06:30");
        Assert.IsTrue(await fx.Store.CancelScheduleAsync(id));
        Assert.IsFalse(await fx.Store.CancelScheduleAsync(id), "already cancelled");
    }

    [TestMethod]
    public async Task AScheduleThatCannotComputeItsNextTime_IsDisabled_AndTheOthersStillFire()
    {
        var time = new ManualTime(Morning);
        using var fx = await new KernelFixture(time: time).InitAsync();
        await fx.Store.CreateScheduleAsync(new ScheduleInfo("schedule-bad", "schedule-bad", "0 7 * * *", "Nowhere/Zone", "x", Morning, true), "test", null);
        await fx.Store.CreateScheduleAsync(new ScheduleInfo("schedule-good", "schedule-good", "0 7 * * *", "UTC", "x", Morning, true), "test", null);

        Assert.AreEqual(1, await fx.Scheduler.FireDueAsync(CancellationToken.None));

        var schedules = (await fx.Store.ListSchedulesAsync()).ToDictionary(s => s.Id);
        Assert.IsFalse(schedules["schedule-bad"].Enabled);
        Assert.IsTrue(schedules["schedule-good"].Enabled);
        // Fired: its input waits, or the woken session has already taken it.
        Assert.IsTrue(await fx.Store.HasPendingAsync("schedule-good") || (await fx.Store.GetMessagesAsync("schedule-good")).Count > 0);
    }

    [TestMethod]
    public async Task AGateThatFindsNothing_SkipsTheModel_AndOneThatPasses_GivesItItsOutput()
    {
        var time = new ManualTime(Morning);
        using var fx = await new KernelFixture(time: time).InitAsync();
        await fx.Store.CreateScheduleAsync(new ScheduleInfo("schedule-g", "schedule-g", "*/30 * * * *", "UTC", "Check mail.", Morning, true, "python3 gate.py"), "test", null);

        fx.Sandbox.OnExec = _ => Task.FromResult(new ExecResult(Scheduler.SkipExitCode, false, "", "", null, null));
        Assert.AreEqual(0, await fx.Scheduler.FireDueAsync(CancellationToken.None));
        var skipped = (await fx.Store.ListSchedulesAsync()).Single();
        Assert.AreEqual((1, Morning.AddMinutes(30)), (skipped.Skips, skipped.NextFire));
        Assert.IsFalse(await fx.Store.HasPendingAsync("schedule-g"));
        Assert.AreEqual(1, await fx.Store.GetSkippedFiresAsync(Morning.AddDays(-1)));
        Assert.AreEqual("python3 gate.py", fx.Sandbox.Commands.Single());
        Assert.AreEqual("schedule-g", fx.Sandbox.Environments.Single()!["ROCKBOT_SESSION"]);

        fx.Sandbox.OnExec = _ => Task.FromResult(new ExecResult(0, false, "2 new messages\n", "", null, null));
        time.Now = Morning.AddMinutes(30);
        Assert.AreEqual(1, await fx.Scheduler.FireDueAsync(CancellationToken.None));
        await fx.Runner.IdleAsync("schedule-g");

        Assert.AreEqual(0, (await fx.Store.ListSchedulesAsync()).Single().Skips);
        var input = (await fx.Store.GetMessagesAsync("schedule-g")).First().Message.Text;
        StringAssert.Contains(input, "Check mail.\n\n[The gate passed. Its output:\n2 new messages]");
    }

    [TestMethod]
    [DataRow(Scheduler.SkipExitCode, false, "it has skipped 1 fires in a row, the most allowed")]
    [DataRow(1, false, "The gate `gate.sh` failed (it exited 1: boom)")]
    [DataRow(null, true, "failed (it timed out after 120 s)")]
    public async Task AGateAtItsSkipLimitOrFailing_StillRunsTheModel_AndSaysWhy(int? exitCode, bool timedOut, string expected)
    {
        using var fx = await new KernelFixture(time: new ManualTime(Morning)).InitAsync();
        await fx.Store.CreateScheduleAsync(new ScheduleInfo("schedule-g", "schedule-g", "*/30 * * * *", "UTC", "x", Morning, true, "gate.sh", MaxSkips: 1, Skips: 0), "test", null);
        await fx.Store.FireDueSchedulesAsync(Morning, _ => Morning, new Dictionary<string, string?> { ["schedule-g"] = null });
        fx.Sandbox.OnExec = _ => Task.FromResult(new ExecResult(exitCode, timedOut, "", "boom\n", null, null));

        Assert.AreEqual(1, await fx.Scheduler.FireDueAsync(CancellationToken.None));
        await fx.Runner.IdleAsync("schedule-g");

        StringAssert.Contains((await fx.Store.GetMessagesAsync("schedule-g")).First().Message.Text, expected);
    }

    [TestMethod]
    public async Task AGateIsSetOnCreate_AndListed()
    {
        var model = new ScriptedChatClient()
            .CallTool("c1", "schedule", new() { ["action"] = "create", ["cron"] = "*/30 * * * *", ["prompt"] = "Check.", ["gate"] = "python3 gate.py", ["max_skips"] = 3 })
            .CallTool("c2", "schedule", new() { ["action"] = "list" })
            .ReplyText("Listed.");
        using var fx = await new KernelFixture(model, kernelTools: true, time: new ManualTime(Morning)).InitAsync();

        await fx.RunAsync("set it up");

        StringAssert.Contains(fx.Events.OfType<ToolCallFinished>().Last().Result, ", gate `python3 gate.py` (skipped 0 in a row, max 3): Check.");
    }

    [TestMethod]
    public async Task AGateCanBeSetOnAnExistingSchedule_ResettingItsSkips_AndCleared()
    {
        var model = new ScriptedChatClient()
            .CallTool("c1", "schedule", new() { ["action"] = "gate", ["id"] = "schedule-e", ["gate"] = "sh gate.sh", ["max_skips"] = 0 })
            .CallTool("c2", "schedule", new() { ["action"] = "list" })
            .CallTool("c3", "schedule", new() { ["action"] = "gate", ["id"] = "schedule-e" })
            .ReplyText("Done.");
        using var fx = await new KernelFixture(model, kernelTools: true, time: new ManualTime(Morning)).InitAsync();
        await fx.Store.CreateScheduleAsync(new ScheduleInfo("schedule-e", "schedule-e", "*/30 * * * *", "UTC", "Check.", Morning, true, "old.sh"), "test", null);
        await fx.Store.FireDueSchedulesAsync(Morning, _ => Morning.AddMinutes(30), new Dictionary<string, string?> { ["schedule-e"] = null });

        await fx.RunAsync("gate it");

        var results = fx.Events.OfType<ToolCallFinished>().Select(e => e.Result).ToList();
        StringAssert.Contains(results[0], "Set the gate of schedule-e.");
        StringAssert.Contains(results[1], ", gate `sh gate.sh` (skipped 0 in a row, max none): Check.");
        StringAssert.Contains(results[2], "Removed the gate of schedule-e.");
        Assert.IsNull((await fx.Store.ListSchedulesAsync()).Single().Gate);
    }

    [TestMethod]
    public async Task ARunResumedAfterItsFinalAnswer_HandsTheAnswerOnToItsParent()
    {
        using var fx = await new KernelFixture().InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "test", "s1");
        // What was written beside a tool call counts too, as it does for a run that wasn't cut short.
        await fx.Store.AppendMessagesAsync("run-1", [
            new ChatMessage(ChatRole.User, "task"),
            new ChatMessage(ChatRole.Assistant, [new TextContent("The answer is"), new FunctionCallContent("c1", "noop")]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "ok")]),
            new ChatMessage(ChatRole.Assistant, "42")]);
        await fx.Store.SetOpenRunAsync("run-1", "cut-short");
        await fx.Store.SetOpenRunAsync("s1", null);

        await fx.Runner.StartAsync(CancellationToken.None);
        await fx.Runner.IdleAsync("run-1");
        await fx.Runner.IdleAsync("s1");

        // The parent's own run fails (its model has no script), but the event it took is stored.
        var parent = await fx.Store.GetMessagesAsync("s1");
        StringAssert.StartsWith(parent.Single().Message.Text, "[Event: run-result]");
        StringAssert.EndsWith(parent.Single().Message.Text, "The answer is\n\n42");
    }

    /// <summary>Waits until <paramref name="model"/> has answered <paramref name="requests"/> times and the session has no open run.</summary>
    private static async Task RunEndedAsync(KernelFixture fx, string sessionId, ScriptedChatClient model, int requests)
    {
        using var timeout = new CancellationTokenSource(Patience);
        while (true)
        {
            int seen;
            lock (model.Requests)
                seen = model.Requests.Count;
            if (seen >= requests && (await fx.Store.GetSessionAsync(sessionId))?.OpenRun is null)
                return;
            await Task.Delay(20, timeout.Token);
        }
    }

    private static Task<Notification> Listen(Notifier notifier)
    {
        var received = new TaskCompletionSource<Notification>(TaskCreationOptions.RunContinuationsAsynchronously);
        notifier.Subscribe(n =>
        {
            received.TrySetResult(n);
            return ValueTask.CompletedTask;
        });
        return received.Task;
    }

    /// <summary>Answers from a different script for each session kind, read from the system prompt.</summary>
    private sealed class ByKind(ScriptedChatClient user, ScriptedChatClient? child = null, ScriptedChatClient? schedule = null) : IChatClient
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

        private ScriptedChatClient Pick(IEnumerable<ChatMessage> messages)
        {
            var system = messages.First().Text;
            return system.Contains("This is a run session.") ? child!
                : system.Contains("This is a schedule session.") ? schedule!
                : user;
        }
    }
}
