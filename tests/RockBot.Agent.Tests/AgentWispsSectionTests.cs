using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Host;
using RockBot.Messaging;
using RockBot.UserProxy;

namespace RockBot.Agent.Tests;

/// <summary>
/// The wisps introspection section (#933, stage 1): the agent's wisp run history, read from its
/// execution log, skills and schedules without an LLM.
/// </summary>
[TestClass]
public sealed class AgentWispsSectionTests
{
    // Six hours behind UTC, no daylight saving: 03:00Z is 21:00 the day before.
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("Test-6", TimeSpan.FromHours(-6), "Test-6", "Test-6");

    private static readonly DateTimeOffset Now = new(2026, 12, 8, 3, 0, 0, TimeSpan.Zero);

    private static int _ids;

    private static WispExecutionRecord Run(
        DateTimeOffset at,
        bool succeeded = true,
        int durationMs = 1000,
        string description = "fetch events",
        string definitionHash = "def-a",
        string? shapeHash = "shape-a",
        string? savedFrom = null,
        string? failedStep = null,
        string? category = null,
        string? tool = null,
        string? retryOf = null) => new()
    {
        WispId = $"wisp-{Interlocked.Increment(ref _ids)}",
        Description = description,
        DefinitionHash = definitionHash,
        ShapeHash = shapeHash,
        Succeeded = succeeded,
        StepCount = 2,
        StepsCompleted = succeeded ? 2 : 1,
        FailedStepId = succeeded ? null : failedStep ?? "fetch",
        FailureCategory = succeeded ? null : category ?? "Timeout",
        FailedToolName = succeeded ? null : tool,
        DurationMs = durationMs,
        Timestamp = at,
        SavedFrom = savedFrom,
        RetryOf = retryOf,
    };

    private static WispsIntrospection Build(
        IReadOnlyList<WispExecutionRecord> records,
        IReadOnlyList<Skill>? skills = null,
        IReadOnlyList<Schedule>? schedules = null,
        IReadOnlyDictionary<string, int>? gatedSkips = null,
        long trips = 0) =>
        AgentWispsSection.Build(records, skills ?? [], schedules ?? [], gatedSkips ?? new Dictionary<string, int>(),
            Now, Zone, trips);

    [TestMethod]
    public void AnEmptyLog_GivesZeroCounts_AndNoRates()
    {
        var wisps = Build([]);

        Assert.AreEqual(0, wisps.RunsToday);
        Assert.AreEqual(0, wisps.RunsLast30Days);
        Assert.IsNull(wisps.SuccessRate7Days);
        Assert.IsNull(wisps.MedianDurationMs);
        Assert.AreEqual(30, wisps.Days.Count, "every day of the window has a row");
        Assert.AreEqual(0, wisps.Wisps.Count);
        Assert.AreEqual(0, wisps.FailureCategories.Count);
        Assert.AreEqual("Test-6", wisps.TimeZone);
    }

    [TestMethod]
    public void Today_AndTheDays_AreCountedInTheAgentsZone()
    {
        var wisps = Build(
        [
            Run(new DateTimeOffset(2026, 12, 8, 1, 0, 0, TimeSpan.Zero)),                     // Dec 7, 19:00 local: today
            Run(new DateTimeOffset(2026, 12, 7, 5, 0, 0, TimeSpan.Zero), succeeded: false),   // Dec 6, 23:00 local
            Run(new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero)),                    // before the window
        ]);

        Assert.AreEqual(1, wisps.RunsToday);
        Assert.AreEqual(2, wisps.RunsLast7Days);
        Assert.AreEqual(2, wisps.RunsLast30Days, "a run before the window is left out");
        Assert.AreEqual("2026-12-07", wisps.Days[^1].Date, "the last row is today, in the agent's zone");
        Assert.AreEqual("2026-11-08", wisps.Days[0].Date);
        Assert.AreEqual(1, wisps.Days[^1].Runs);
        Assert.AreEqual(1, wisps.Days[^2].Runs);
        Assert.AreEqual(1, wisps.Days[^2].Failures);
        Assert.AreEqual(0.5, wisps.SuccessRate7Days!.Value, 1e-9);
        Assert.AreEqual(new DateTimeOffset(2026, 11, 8, 0, 0, 0, TimeSpan.FromHours(-6)), wisps.Since);
    }

    [TestMethod]
    public void Runs_AreGroupedBySavedWisp_ThenShape_ThenDefinition()
    {
        var at = Now.AddHours(-1);
        var wisps = Build(
        [
            Run(at, savedFrom: "calendar/today.json", shapeHash: "shape-a"),
            Run(at.AddMinutes(1), savedFrom: "calendar/today.json", shapeHash: "shape-b"),
            Run(at, description: "old wording", shapeHash: "shape-a"),
            Run(at.AddMinutes(2), description: "new wording", shapeHash: "shape-a", definitionHash: "def-b"),
            Run(at, description: "legacy", shapeHash: null, definitionHash: "def-old"),
        ]);

        Assert.AreEqual(3, wisps.Wisps.Count);
        var saved = wisps.Wisps.Single(w => w.Saved);
        Assert.AreEqual("saved:calendar/today.json", saved.Key);
        Assert.AreEqual("calendar/today.json", saved.Label);
        Assert.AreEqual(2, saved.Runs, "runs by reference share a row whatever their shape");

        var shape = wisps.Wisps.Single(w => w.Key == "shape:shape-a");
        Assert.AreEqual(2, shape.Runs);
        Assert.AreEqual("new wording", shape.Label, "the label is the latest run's description");
        Assert.IsFalse(shape.Saved);

        Assert.AreEqual("legacy", wisps.Wisps.Single(w => w.Key == "shape:def-old").Label,
            "a record with no shape hash falls back to its definition hash");
    }

    [TestMethod]
    public void AGroup_ReportsMedianAndP95_AndItsLatestFailure()
    {
        var at = Now.AddDays(-2);
        var records = Enumerable.Range(1, 20)
            .Select(i => Run(at.AddMinutes(i), durationMs: i * 100))
            .Append(Run(at.AddMinutes(30), succeeded: false, durationMs: 50, failedStep: "fetch-events", category: "Timeout"))
            .Append(Run(at.AddMinutes(31), durationMs: 100))
            .ToList();

        var w = Build(records).Wisps.Single();

        Assert.AreEqual(22, w.Runs);
        Assert.AreEqual(21, w.Succeeded);
        Assert.AreEqual(900, w.MedianDurationMs, "nearest rank: the 11th of 22 sorted durations");
        Assert.AreEqual(1900, w.P95DurationMs);
        Assert.AreEqual("fetch-events", w.LastFailedStep);
        Assert.AreEqual("Timeout", w.LastFailureCategory);
        Assert.AreEqual(at.AddMinutes(30), w.LastFailureAt);
        Assert.AreEqual(at.AddMinutes(31), w.LastRunAt);
    }

    [TestMethod]
    public void Groups_AreSortedByRuns()
    {
        var at = Now.AddHours(-1);
        var wisps = Build(
        [
            Run(at, shapeHash: "rare"),
            Run(at, shapeHash: "busy"),
            Run(at, shapeHash: "busy"),
        ]);

        CollectionAssert.AreEqual(new[] { "shape:busy", "shape:rare" }, wisps.Wisps.Select(w => w.Key).ToArray());
    }

    [TestMethod]
    public void Groups_CountTheRunsThatRecoveredOnRetry()
    {
        // #949: a run recorded as a retry of another run that succeeded is a recovery; a retry
        // that failed again is not, and a plain run never is.
        var at = Now.AddHours(-1);
        var failed = Run(at, succeeded: false);
        var wisps = Build(
        [
            failed,
            Run(at.AddMinutes(5), retryOf: failed.WispId),
            Run(at.AddMinutes(10)),
            Run(at.AddMinutes(15), succeeded: false, retryOf: failed.WispId),
        ]);

        var wisp = wisps.Wisps.Single();
        Assert.AreEqual(4, wisp.Runs);
        Assert.AreEqual(1, wisp.RecoveredOnRetry);
    }

    [TestMethod]
    public void ARisingFailureRate_IsFlagged()
    {
        var earlier = Enumerable.Range(0, 10).Select(i => Run(Now.AddDays(-20).AddMinutes(i)));
        var recent = new[]
        {
            Run(Now.AddDays(-1), succeeded: false),
            Run(Now.AddDays(-1).AddMinutes(1), succeeded: false),
            Run(Now.AddDays(-1).AddMinutes(2)),
        };

        Assert.IsTrue(Build([.. earlier, .. recent]).Wisps.Single().FailureRateRising);
    }

    [TestMethod]
    public void ASteadyFailureRate_OrTooFewRecentRuns_IsNotFlagged()
    {
        // Failed as often before as now.
        var steady = Enumerable.Range(0, 6)
            .Select(i => Run(Now.AddDays(-20).AddMinutes(i), succeeded: i % 2 == 0))
            .Concat(Enumerable.Range(0, 4).Select(i => Run(Now.AddDays(-1).AddMinutes(i), succeeded: i % 2 == 0)))
            .ToList();
        // Two recent failures, but only two recent runs.
        var few = new[] { Run(Now.AddDays(-1), succeeded: false), Run(Now.AddDays(-1), succeeded: false) };

        Assert.IsFalse(Build(steady).Wisps.Single().FailureRateRising);
        Assert.IsFalse(Build(few).Wisps.Single().FailureRateRising);
    }

    [TestMethod]
    public void AWispWithNoEarlierHistory_IsNotRising()
    {
        var recent = new[]
        {
            Run(Now.AddDays(-1), succeeded: false),
            Run(Now.AddDays(-1).AddMinutes(1), succeeded: false),
            Run(Now.AddDays(-1).AddMinutes(2)),
        };

        Assert.IsFalse(Build(recent).Wisps.Single().FailureRateRising, "nothing earlier to compare with");
    }

    [TestMethod]
    public void AGateSetInOtherCase_StillMatchesItsSavedWisp()
    {
        var skills = new[]
        {
            new Skill("mail", "Mail", "", Now.AddDays(-40), Manifest:
                [new SkillResource("unread.json", SkillResourceType.Wisp, "Unread mail")]),
        };
        var schedules = new[]
        {
            new Schedule("morning-brief", "0 7 * * *", "", Now.AddDays(-40), Gate: new ScheduleGate("Mail", "Unread.json")),
        };

        var wisps = Build(
            [Run(Now.AddHours(-2), savedFrom: "Mail/Unread.json"), Run(Now.AddHours(-1), savedFrom: "mail/unread.json")],
            skills, schedules);

        Assert.AreEqual(1, wisps.Wisps.Count, "one row for the saved wisp, whatever the case");
        var saved = wisps.Saved.Single();
        Assert.AreEqual(2, saved.RunsByReference);
        Assert.AreEqual("morning-brief", saved.Gates.Single().Schedule);
    }

    [TestMethod]
    public void StartOfDay_WhenMidnightOccursTwice_IsTheEarlierOne()
    {
        // Daylight time (UTC-3) ends at 01:00 on Oct 1, so 00:00–01:00 that day happens twice.
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            new DateTime(2000, 1, 1), new DateTime(2099, 12, 31), TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 0, 0, 0), 3, 1),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 1, 0, 0), 10, 1));
        var zone = TimeZoneInfo.CreateCustomTimeZone("Test-midnight", TimeSpan.FromHours(-4), "Test", "Test", "Test", [rule]);

        Assert.AreEqual(new DateTimeOffset(2026, 10, 1, 3, 0, 0, TimeSpan.Zero),
            AgentWispsSection.StartOfDay(new DateOnly(2026, 10, 1), zone).ToUniversalTime());
        Assert.AreEqual(new DateTimeOffset(2026, 3, 1, 4, 0, 0, TimeSpan.Zero),
            AgentWispsSection.StartOfDay(new DateOnly(2026, 3, 1), zone).ToUniversalTime(),
            "midnight doesn't exist that day: the day starts when the clocks go forward");
    }

    [TestMethod]
    public void Failures_AreCountedByCategory_AndTheMostFrequentTools()
    {
        var at = Now.AddHours(-1);
        var records = new List<WispExecutionRecord>
        {
            Run(at, succeeded: false, category: "Timeout", tool: "calendar__list_events"),
            Run(at, succeeded: false, category: "Timeout", tool: "calendar__list_events"),
            Run(at, succeeded: false, category: "ToolError", tool: "mail__search"),
            Run(at),
        };
        records.AddRange(Enumerable.Range(0, 12).Select(i => Run(at, succeeded: false, category: "External", tool: $"t{i:00}")));

        var wisps = Build(records);

        Assert.AreEqual("External", wisps.FailureCategories[0].Name);
        Assert.AreEqual(12, wisps.FailureCategories[0].Count);
        Assert.AreEqual(2, wisps.FailureCategories.Single(c => c.Name == "Timeout").Count);
        Assert.AreEqual(AgentWispsSection.MaxFailedTools, wisps.FailedTools.Count);
        Assert.AreEqual("calendar__list_events", wisps.FailedTools[0].Name);
        Assert.AreEqual(2, wisps.FailedTools[0].Count);
    }

    [TestMethod]
    public void SavedWisps_ListTheirRunsByReference_AndTheSchedulesGatedOnThem()
    {
        var skills = new[]
        {
            new Skill("calendar", "Calendar", "", Now.AddDays(-40), Manifest:
            [
                new SkillResource("today.json", SkillResourceType.Wisp, "Today's events"),
                new SkillResource("notes.md", SkillResourceType.Markdown, "Notes"),
            ]),
            new Skill("mail", "Mail", "", Now.AddDays(-40), Manifest:
            [
                new SkillResource("unread.json", SkillResourceType.Wisp, "Unread mail"),
            ]),
        };
        var schedules = new[]
        {
            new Schedule("morning-brief", "0 7 * * *", "", Now.AddDays(-40), Gate: new ScheduleGate("mail", "unread.json")),
            new Schedule("evening", "0 19 * * *", "", Now.AddDays(-40)),
        };
        var at = Now.AddHours(-3);

        var wisps = Build(
            [
                Run(at, savedFrom: "mail/unread.json"),
                Run(at.AddMinutes(5), savedFrom: "mail/unread.json", succeeded: false),
                Run(at.AddMinutes(9)),
            ],
            skills, schedules, new Dictionary<string, int> { ["morning-brief"] = 4 });

        Assert.AreEqual(2, wisps.SavedWispCount);
        CollectionAssert.AreEqual(new[] { "calendar/today.json", "mail/unread.json" }, wisps.Saved.Select(s => s.Id).ToArray());

        var calendar = wisps.Saved[0];
        Assert.AreEqual(0, calendar.RunsByReference);
        Assert.IsNull(calendar.SuccessRate);
        Assert.IsNull(calendar.LastRunAt);
        Assert.AreEqual(0, calendar.Gates.Count);

        var mail = wisps.Saved[1];
        Assert.AreEqual("Unread mail", mail.Description);
        Assert.AreEqual(2, mail.RunsByReference);
        Assert.AreEqual(0.5, mail.SuccessRate!.Value, 1e-9);
        Assert.AreEqual(at.AddMinutes(5), mail.LastRunAt);
        Assert.AreEqual("morning-brief", mail.Gates.Single().Schedule);
        Assert.AreEqual(4, mail.Gates.Single().GatedSkips);
    }

    [TestMethod]
    public void Cost_IsSummedFromTheRunsThatRecordedIt_AndUnknownWithoutAny()
    {
        // #933: runs from before the cost fields, or with no LLM step, are unknown, not free.
        var at = Now.AddHours(-1);
        var wisps = Build(
        [
            Run(at, shapeHash: "llm") with { CostUsd = 0.25 },
            Run(at, shapeHash: "llm") with { CostUsd = 0.5 },
            Run(at, shapeHash: "llm"),
            Run(at, shapeHash: "direct"),
        ]);

        Assert.AreEqual(0.75, wisps.CostUsd!.Value, 1e-9);
        Assert.AreEqual(0.75, wisps.Wisps.Single(w => w.Key == "shape:llm").CostUsd!.Value, 1e-9);
        Assert.IsNull(wisps.Wisps.Single(w => w.Key == "shape:direct").CostUsd);
        Assert.IsNull(Build([Run(at)]).CostUsd);
    }

    [TestMethod]
    public void CircuitBreakerTrips_AreReported()
    {
        Assert.AreEqual(3, Build([], trips: 3).CircuitBreakerTrips);
    }

    [TestMethod]
    [DataRow(new long[] { }, 0.5, 0L)]
    [DataRow(new long[] { 7 }, 0.95, 7L)]
    [DataRow(new long[] { 4, 1, 3, 2 }, 0.5, 2L)]
    [DataRow(new long[] { 1, 2, 3, 4, 5 }, 0.5, 3L)]
    [DataRow(new long[] { 1, 2, 3, 4, 5 }, 0.95, 5L)]
    public void Percentile_IsNearestRank(long[] values, double p, long expected) =>
        Assert.AreEqual(expected, AgentWispsSection.Percentile(values, p));

    [TestMethod]
    public async Task HandleAsync_ReportsWisps_FromTheExecutionLog()
    {
        var log = new ListWispLog([Run(DateTimeOffset.UtcNow.AddMinutes(-5), description: "check the inbox")]);

        var response = await HandleAsync(log, ["wisps"]);

        Assert.IsNotNull(response.Wisps);
        Assert.AreEqual("check the inbox", response.Wisps.Wisps.Single().Label);
        Assert.AreEqual(1, response.Wisps.RunsLast30Days);
    }

    [TestMethod]
    public async Task HandleAsync_WithoutAnExecutionLog_LeavesWispsOut()
    {
        var response = await HandleAsync(log: null, ["wisps"]);

        Assert.IsNull(response.Wisps);
    }

    [TestMethod]
    public async Task HandleAsync_WhenTheLogFails_LeavesWispsOut_AndAnswersAnyway()
    {
        var response = await HandleAsync(new ThrowingWispLog(), []);

        Assert.IsNull(response.Wisps);
        Assert.AreEqual("test-agent", response.AgentName);
    }

    private static async Task<AgentIntrospectionResponse> HandleAsync(IWispExecutionLog? log, IReadOnlyList<string> sections)
    {
        var publisher = new RecordingPublisher();
        var handler = new AgentIntrospectionRequestHandler(publisher, new AgentNameHolder(),
            NullLogger<AgentIntrospectionRequestHandler>.Instance, wispLog: log);
        var request = new AgentIntrospectionRequest { Sections = sections };

        await handler.HandleAsync(request, new MessageHandlerContext
        {
            Envelope = request.ToEnvelope<AgentIntrospectionRequest>(source: "proxy", correlationId: "c1", replyTo: "user.response.proxy"),
            Agent = new AgentIdentity("test-agent"),
            Services = new ServiceCollection().BuildServiceProvider(),
            CancellationToken = CancellationToken.None,
        });

        var envelope = publisher.Published.Single();
        var body = Encoding.UTF8.GetString(envelope.Body.Span);
        Assert.IsFalse(body.Contains("\"definitionBody\"", StringComparison.OrdinalIgnoreCase), body);
        return envelope.GetPayload<AgentIntrospectionResponse>()!;
    }

    private sealed class ListWispLog(IReadOnlyList<WispExecutionRecord> records) : IWispExecutionLog
    {
        public Task AppendAsync(WispExecutionRecord record, CancellationToken ct = default) => Task.CompletedTask;

        public Task<IReadOnlyList<WispExecutionRecord>> QueryRecentAsync(DateTimeOffset since, int maxResults, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<WispExecutionRecord>>(
                [.. records.Where(r => r.Timestamp >= since).OrderBy(r => r.Timestamp).Take(maxResults)]);

        public Task<WispExecutionRecord?> FindRecentFailureAsync(string definitionHash, string? sessionId, CancellationToken ct = default) =>
            Task.FromResult<WispExecutionRecord?>(null);
    }

    private sealed class ThrowingWispLog : IWispExecutionLog
    {
        public Task AppendAsync(WispExecutionRecord record, CancellationToken ct = default) => Task.CompletedTask;

        public Task<IReadOnlyList<WispExecutionRecord>> QueryRecentAsync(DateTimeOffset since, int maxResults, CancellationToken ct = default) =>
            throw new IOException("the log is unreadable");

        public Task<WispExecutionRecord?> FindRecentFailureAsync(string definitionHash, string? sessionId, CancellationToken ct = default) =>
            Task.FromResult<WispExecutionRecord?>(null);
    }

    private sealed class RecordingPublisher : IMessagePublisher
    {
        public List<MessageEnvelope> Published { get; } = [];

        public Task PublishAsync(string topic, MessageEnvelope envelope, CancellationToken cancellationToken = default)
        {
            Published.Add(envelope);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
