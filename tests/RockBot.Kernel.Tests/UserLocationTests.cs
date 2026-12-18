using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Kernel.Store;
using RockBot.Kernel.Workspace;

namespace RockBot.Kernel.Tests;

/// <summary>Following the user's location: the zone, the prompt's date line and <c>local</c> schedules (#973).</summary>
[TestClass]
public sealed class UserLocationTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 11, 16, 0, 0, TimeSpan.Zero);

    private sealed class FakeSource : ILocationSource
    {
        public Func<LocationFix?> Next { get; set; } = () => null;

        public Task<LocationFix?> GetLatestAsync(CancellationToken ct) => Task.FromResult(Next());
    }

    private static (UserLocation Location, FakeSource Source, ManualTime Time) Create()
    {
        var time = new ManualTime(Start);
        var source = new FakeSource();
        var options = new KernelOptions { HomeTimeZone = "America/Chicago", LocationMaxAgeHours = 72 };
        return (new UserLocation(options, NullLogger<UserLocation>.Instance, source, time), source, time);
    }

    [TestMethod]
    public async Task Zone_FollowsAFreshFix_AndGoesHomeWhenItIsOld()
    {
        var (location, source, time) = Create();
        Assert.AreEqual("America/Chicago", location.Zone.Id, "home before any fix");

        source.Next = () => new LocationFix("Europe/Amsterdam", "Zuiderdam", "NL", Start.AddMinutes(-3));
        await location.PollOnceAsync(CancellationToken.None);
        Assert.AreEqual("Europe/Amsterdam", location.Zone.Id);
        Assert.AreEqual("America/Chicago", location.Home.Id, "home stays as configured");
        Assert.AreEqual("Zuiderdam", location.Fix?.City);

        time.Now = Start.AddHours(73);
        Assert.AreEqual("America/Chicago", location.Zone.Id, "a fix past the max age no longer counts");
        Assert.IsNull(location.Fix);
    }

    [TestMethod]
    public async Task FailingSource_KeepsTheLastFix_UnknownZoneIsIgnored_NoSourceIsHome()
    {
        var (location, source, _) = Create();
        source.Next = () => new LocationFix("Europe/Amsterdam", "Zuiderdam", "NL", Start);
        await location.PollOnceAsync(CancellationToken.None);

        source.Next = () => throw new HttpRequestException("down");
        Assert.IsTrue(await location.PollOnceAsync(CancellationToken.None));
        Assert.AreEqual("Europe/Amsterdam", location.Zone.Id);

        source.Next = () => new LocationFix("Mars/Olympus", "Crater", null, Start);
        await location.PollOnceAsync(CancellationToken.None);
        Assert.AreEqual("Europe/Amsterdam", location.Zone.Id, "an unknown zone keeps the zone");

        source.Next = () => throw new LocationUnavailableException("none");
        Assert.IsTrue(await location.PollOnceAsync(CancellationToken.None), "keeps asking: a source may be configured later");
        Assert.AreEqual("America/Chicago", location.Zone.Id);
    }

    [TestMethod]
    public void NoSource_IsHome_AndNeverPolls()
    {
        var location = new UserLocation(new KernelOptions { HomeTimeZone = "America/Chicago" }, NullLogger<UserLocation>.Instance);
        Assert.AreEqual("America/Chicago", location.Zone.Id);
        Assert.AreEqual("America/Chicago", location.ZoneOf(UserLocation.Local).Id);
        Assert.IsFalse(location.PollOnceAsync(CancellationToken.None).Result);
    }

    [TestMethod]
    public async Task Prompt_NamesTheCityAndZone_AndStampsInTheCurrentZone()
    {
        var (location, source, _) = Create();
        var builder = new PromptBuilder(new KernelOptions { HomeTimeZone = "America/Chicago" }, location);
        var session = new SessionInfo("s1", "user", null, "test", DateTimeOffset.UnixEpoch);
        var history = new List<StoredMessage> { new(1, new ChatMessage(ChatRole.User, "hi"), false, Start) };
        var workspace = WorkspaceContext.Empty;

        var before = builder.Build(session, history, workspace, Start);
        StringAssert.Contains(before[0].Text, "in the user's home time zone (America/Chicago)");
        StringAssert.StartsWith(before[1].Text, "[2026-12-11 10:00]");

        source.Next = () => new LocationFix("Europe/Amsterdam", "Zuiderdam", "NL", Start);
        await location.PollOnceAsync(CancellationToken.None);
        var after = builder.Build(session, history, workspace, Start);
        StringAssert.Contains(after[0].Text, "where the user is, Zuiderdam, NL (Europe/Amsterdam)");
        StringAssert.Contains(after[0].Text, "Their home time zone is America/Chicago");
        StringAssert.StartsWith(after[1].Text, "[2026-12-11 17:00]");
    }

    [TestMethod]
    public async Task LocalSchedule_FiresInTheUsersZone_AndMovesWhenTheyTravel()
    {
        var (location, source, time) = Create();
        using var fx = await new KernelFixture(time: time).InitAsync();
        var scheduler = new Scheduler(fx.Store, fx.Runner, NullLogger<Scheduler>.Instance, time, fx.Sandbox, location);
        var tools = KernelTools.Create(fx.Store, fx.Models, () => fx.Runner, fx.Options, time, location).ToDictionary(t => t.Name);
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        var args = new AIFunctionArguments(new Dictionary<string, object?>
        {
            ["action"] = "create", ["cron"] = "0 8 * * *", ["prompt"] = "Morning brief.", ["time_zone"] = "LOCAL",
        })
        { Context = new Dictionary<object, object?> { [ToolSet.SessionKey] = await fx.Store.GetSessionAsync("s1") } };
        var created = (await tools["schedule"].InvokeAsync(args))?.ToString();
        StringAssert.Contains(created, "2026-12-12 08:00 (America/Chicago)");

        var schedule = (await fx.Store.ListSchedulesAsync()).Single();
        Assert.AreEqual(UserLocation.Local, schedule.TimeZone);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero), schedule.NextFire);

        await scheduler.FireDueAsync(CancellationToken.None);
        source.Next = () => new LocationFix("Europe/Amsterdam", "Zuiderdam", "NL", Start);
        await location.PollOnceAsync(CancellationToken.None);
        await scheduler.FireDueAsync(CancellationToken.None);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 12, 7, 0, 0, TimeSpan.Zero), (await fx.Store.ListSchedulesAsync()).Single().NextFire,
            "08:00 in Amsterdam");

        var list = (await tools["schedule"].InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["action"] = "list" })
        { Context = args.Context }))?.ToString();
        StringAssert.Contains(list, "in the user's local time");
        StringAssert.Contains(list, "2026-12-12 08:00 (Europe/Amsterdam)");

        time.Now = new DateTimeOffset(2026, 12, 12, 7, 0, 1, TimeSpan.Zero);
        Assert.AreEqual(1, await scheduler.FireDueAsync(CancellationToken.None));
        Assert.AreEqual(new DateTimeOffset(2026, 12, 13, 7, 0, 0, TimeSpan.Zero), (await fx.Store.ListSchedulesAsync()).Single().NextFire);
    }
}
