using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Kernel.Store;

namespace RockBot.Kernel.Tests;

/// <summary>Issue 972: update, pause and resume a schedule in place — same id, same session.</summary>
[TestClass]
public sealed class ScheduleCommandTests
{
    private static readonly DateTimeOffset Morning = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero); // 06:00 in Chicago

    private static ScheduleCommands CommandsFor(KernelFixture fx) =>
        new(fx.Store, fx.Models, new UserLocation(fx.Options, NullLogger<UserLocation>.Instance, time: fx.Time), fx.Time);

    [TestMethod]
    public async Task Update_KeepsTheIdAndSession_AndChangesWhatItIsGiven()
    {
        var models = new ModelCatalog([new ModelEntry("test", new ScriptedChatClient(), 100_000), new ModelEntry("other", new ScriptedChatClient(), 100_000)]);
        using var fx = await new KernelFixture(models: models, time: new ManualTime(Morning)).InitAsync();
        var commands = CommandsFor(fx);
        await fx.Store.CreateScheduleAsync(new ScheduleInfo("schedule-a", "schedule-a", "0 8 * * *", "America/Chicago", "Morning brief.", Morning.AddHours(2), true), "test", null);

        var updated = await commands.UpdateAsync("schedule-a", "Evening brief.", "*/30 * * * *", null, "UTC", "other", null, null);

        Assert.AreEqual("Updated schedule-a; it next fires 2026-12-11 12:30 (UTC).", updated);
        var schedule = (await fx.Store.ListSchedulesAsync()).Single();
        Assert.AreEqual("schedule-a", schedule.Id);
        Assert.AreEqual("schedule-a", schedule.SessionId, "the session, and its history, stay");
        Assert.AreEqual("Evening brief.", schedule.Prompt);
        Assert.AreEqual("*/30 * * * *", schedule.Cron);
        Assert.AreEqual("UTC", schedule.TimeZone);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 11, 12, 30, 0, TimeSpan.Zero), schedule.NextFire);
        Assert.AreEqual("other", (await fx.Store.GetSessionAsync("schedule-a"))!.Model);
    }

    [TestMethod]
    public async Task Update_SwitchesBetweenCronAndAt_KeepingWhatItDoesNotGive()
    {
        using var fx = await new KernelFixture(time: new ManualTime(Morning)).InitAsync();
        var commands = CommandsFor(fx);
        await fx.Store.CreateScheduleAsync(new ScheduleInfo("schedule-a", "schedule-a", "0 8 * * *", "America/Chicago", "Brief.", Morning.AddHours(2), true), "test", null);

        await commands.UpdateAsync("schedule-a", null, null, "2026-12-24T09:00", null, null, null, null);
        var oneShot = (await fx.Store.ListSchedulesAsync()).Single();
        Assert.IsNull(oneShot.Cron, "giving at makes it one-shot");
        Assert.AreEqual("Brief.", oneShot.Prompt, "the prompt stays");
        Assert.AreEqual("America/Chicago", oneShot.TimeZone);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 24, 15, 0, 0, TimeSpan.Zero), oneShot.NextFire, "09:00 in Chicago");

        await commands.UpdateAsync("schedule-a", null, "0 9 * * *", null, null, null, null, null);
        var repeating = (await fx.Store.ListSchedulesAsync()).Single();
        Assert.AreEqual("0 9 * * *", repeating.Cron);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 11, 15, 0, 0, TimeSpan.Zero), repeating.NextFire, "09:00 in Chicago on the 11th");
    }

    [TestMethod]
    public async Task Update_WithNothingOrBothOfCronAndAt_IsAnError()
    {
        using var fx = await new KernelFixture(time: new ManualTime(Morning)).InitAsync();
        var commands = CommandsFor(fx);
        await fx.Store.CreateScheduleAsync(new ScheduleInfo("schedule-a", "schedule-a", "0 8 * * *", "UTC", "x", Morning, true), "test", null);

        var nothing = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => commands.UpdateAsync("schedule-a", null, null, null, null, null, null, null));
        Assert.AreEqual("update needs at least one of prompt, cron, at, time_zone, model, gate.", nothing.Message);
        var blank = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => commands.UpdateAsync("schedule-a", "   ", null, null, "  ", "  ", "  ", null));
        Assert.AreEqual("update needs at least one of prompt, cron, at, time_zone, model, gate.", blank.Message, "whitespace counts as omitted");
        var both = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => commands.UpdateAsync("schedule-a", "x", "0 8 * * *", "2026-12-24T09:00", null, null, null, null));
        Assert.AreEqual("update needs either cron or at, not both.", both.Message);
    }

    [TestMethod]
    public async Task Update_AOneShotWithAZoneButNoAt_IsAnError_AZoneAloneMovesARepeatingOne()
    {
        using var fx = await new KernelFixture(time: new ManualTime(Morning)).InitAsync();
        var commands = CommandsFor(fx);
        await fx.Store.CreateScheduleAsync(new ScheduleInfo("schedule-a", "schedule-a", null, "America/Chicago", "x", Morning.AddHours(21), true), "test", null);
        await fx.Store.CreateScheduleAsync(new ScheduleInfo("schedule-b", "schedule-b", "0 8 * * *", "America/Chicago", "y", Morning.AddHours(2), true), "test", null);

        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => commands.UpdateAsync("schedule-a", null, null, null, "UTC", null, null, null));
        Assert.AreEqual("Changing a one-shot schedule's time zone needs `at` too.", error.Message);

        await commands.UpdateAsync("schedule-b", null, null, null, "UTC", null, null, null);
        var moved = (await fx.Store.ListSchedulesAsync()).Single(s => s.Id == "schedule-b");
        Assert.AreEqual("UTC", moved.TimeZone);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 12, 8, 0, 0, TimeSpan.Zero), moved.NextFire, "08:00 UTC has passed on the 11th");
    }

    [TestMethod]
    public async Task Pause_StopsItFiring_ResumeRecomputesWithoutCatchingUp()
    {
        var time = new ManualTime(Morning);
        using var fx = await new KernelFixture(time: time).InitAsync();
        var commands = CommandsFor(fx);
        await fx.Store.CreateScheduleAsync(new ScheduleInfo("schedule-a", "schedule-a", "*/30 * * * *", "UTC", "Check.", Morning, true), "test", null);

        Assert.AreEqual("Paused schedule-a.", await commands.PauseAsync("schedule-a"));
        Assert.IsTrue((await fx.Store.ListSchedulesAsync()).Single().Paused);

        time.Now = Morning.AddMinutes(45); // two fires missed
        Assert.AreEqual(0, await fx.Scheduler.FireDueAsync(CancellationToken.None), "a paused schedule does not fire");
        Assert.AreEqual("Resumed schedule-a; it next fires 2026-12-11 13:00 (UTC).", await commands.ResumeAsync("schedule-a"));
        var resumed = (await fx.Store.ListSchedulesAsync()).Single();
        Assert.AreEqual(new DateTimeOffset(2026, 12, 11, 13, 0, 0, TimeSpan.Zero), resumed.NextFire, "from now, not from the missed fires");
        Assert.IsFalse(resumed.Paused);
        Assert.AreEqual(0, resumed.Skips);
    }

    [TestMethod]
    public async Task Resume_AnUnpausedSchedule_IsAnError_AndAPassedOneShotNeedsANewAt()
    {
        var time = new ManualTime(Morning);
        using var fx = await new KernelFixture(time: time).InitAsync();
        var commands = CommandsFor(fx);
        await fx.Store.CreateScheduleAsync(new ScheduleInfo("schedule-a", "schedule-a", "0 8 * * *", "UTC", "x", Morning, true), "test", null);
        await fx.Store.CreateScheduleAsync(new ScheduleInfo("schedule-b", "schedule-b", null, "UTC", "y", Morning.AddHours(1), true), "test", null);

        var notPaused = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => commands.ResumeAsync("schedule-a"));
        Assert.AreEqual("Schedule 'schedule-a' is not paused.", notPaused.Message);

        await commands.PauseAsync("schedule-b");
        time.Now = Morning.AddHours(2); // its time passed while paused
        var passed = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => commands.ResumeAsync("schedule-b"));
        Assert.AreEqual("schedule-b's time has passed; give it a new `at` with update, then resume.", passed.Message);

        Assert.AreEqual("Updated schedule-b; it is paused.", await commands.UpdateAsync("schedule-b", null, null, "2027-01-01T09:00", null, null, null, null));
        Assert.AreEqual("Resumed schedule-b; it next fires 2027-01-01 09:00 (UTC).", await commands.ResumeAsync("schedule-b"));
    }

    [TestMethod]
    public async Task UpdatePauseResumeGateAndCancel_OnACancelledSchedule_SayThereIsNoActiveSchedule()
    {
        using var fx = await new KernelFixture(time: new ManualTime(Morning)).InitAsync();
        var commands = CommandsFor(fx);
        await fx.Store.CreateScheduleAsync(new ScheduleInfo("schedule-a", "schedule-a", "0 8 * * *", "UTC", "x", Morning, true), "test", null);
        Assert.IsTrue(await fx.Store.CancelScheduleAsync("schedule-a"));

        Func<Task>[] actions =
        [
            () => commands.UpdateAsync("schedule-a", "x", null, null, null, null, null, null),
            () => commands.PauseAsync("schedule-a"),
            () => commands.ResumeAsync("schedule-a"),
            () => commands.GateAsync("schedule-a", "true", null),
            () => commands.CancelAsync("schedule-a"),
        ];
        foreach (var action in actions)
        {
            var error = await Assert.ThrowsExactlyAsync<ScheduleNotFoundException>(action);
            Assert.AreEqual("There is no active schedule 'schedule-a'.", error.Message);
        }
    }

    [TestMethod]
    public async Task TheTool_UpdatesPausesAndResumesASchedule()
    {
        var model = new ScriptedChatClient()
            .CallTool("c1", "schedule", new() { ["action"] = "update", ["id"] = "schedule-t", ["prompt"] = "Check the deploy." })
            .CallTool("c2", "schedule", new() { ["action"] = "pause", ["id"] = "schedule-t" })
            .CallTool("c3", "schedule", new() { ["action"] = "resume", ["id"] = "schedule-t" })
            .CallTool("c4", "schedule", new() { ["action"] = "list" })
            .ReplyText("Done.");
        using var fx = await new KernelFixture(model, kernelTools: true, time: new ManualTime(Morning)).InitAsync();
        await fx.Store.CreateScheduleAsync(new ScheduleInfo("schedule-t", "schedule-t", "*/30 * * * *", "UTC", "Check the build.", Morning.AddMinutes(30), true), "test", null);

        await fx.RunAsync("tweak it");

        var results = fx.Events.OfType<ToolCallFinished>().Select(e => e.Result).ToList();
        Assert.AreEqual("Updated schedule-t; it next fires 2026-12-11 12:30 (UTC).", results[0]);
        Assert.AreEqual("Paused schedule-t.", results[1]);
        Assert.AreEqual("Resumed schedule-t; it next fires 2026-12-11 12:30 (UTC).", results[2]);
        StringAssert.Contains(results[3], "- schedule-t: cron '*/30 * * * *', next 2026-12-11 12:30 (UTC), model test: Check the deploy.");
        var schedule = (await fx.Store.ListSchedulesAsync()).Single();
        Assert.AreEqual("Check the deploy.", schedule.Prompt);
        Assert.IsFalse(schedule.Paused);
    }

    private sealed class FakeSource : ILocationSource
    {
        public LocationFix? Fix { get; set; }

        public Task<LocationFix?> GetLatestAsync(CancellationToken ct) => Task.FromResult(Fix);
    }

    [TestMethod]
    public async Task TheLocalZoneRetarget_SkipsAPausedSchedule()
    {
        var time = new ManualTime(Morning);
        var source = new FakeSource();
        var location = new UserLocation(new KernelOptions { HomeTimeZone = "America/Chicago", LocationMaxAgeHours = 72 }, NullLogger<UserLocation>.Instance, source, time);
        using var fx = await new KernelFixture(time: time).InitAsync();
        var scheduler = new Scheduler(fx.Store, fx.Runner, NullLogger<Scheduler>.Instance, time, fx.Sandbox, location);
        var pausedNext = new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.Zero); // 09:00 Chicago on the 12th
        await fx.Store.CreateScheduleAsync(new ScheduleInfo("schedule-a", "schedule-a", "0 8 * * *", UserLocation.Local, "x", new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero), true), "test", null);
        await fx.Store.CreateScheduleAsync(new ScheduleInfo("schedule-b", "schedule-b", "0 9 * * *", UserLocation.Local, "y", pausedNext, true), "test", null);
        await fx.Store.PauseScheduleAsync("schedule-b");

        await scheduler.FireDueAsync(CancellationToken.None); // learns the zone is home
        source.Fix = new LocationFix("Europe/Amsterdam", "Zuiderdam", "NL", Morning);
        await location.PollOnceAsync(CancellationToken.None);
        await scheduler.FireDueAsync(CancellationToken.None);

        var schedules = (await fx.Store.ListSchedulesAsync()).ToDictionary(s => s.Id);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 12, 7, 0, 0, TimeSpan.Zero), schedules["schedule-a"].NextFire, "08:00 in Amsterdam");
        Assert.AreEqual(pausedNext, schedules["schedule-b"].NextFire, "the paused one is left alone");
    }
}
