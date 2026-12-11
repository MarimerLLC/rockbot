using RockBot.Host;
using RockBot.UserProxy;

namespace RockBot.Agent;

/// <summary>
/// Builds the <see cref="IntrospectionSections.Wisps"/> section (#933, stage 1): the agent's wisp run
/// history from its execution log, the wisps saved in its skills, and the schedules gated on them.
/// Deterministic: it reads files the agent already keeps and calls no LLM.
/// </summary>
internal static class AgentWispsSection
{
    /// <summary>How many days of history the section covers.</summary>
    internal const int WindowDays = 30;

    /// <summary>The recent span a "rising failure rate" is judged on.</summary>
    internal const int RecentDays = 7;

    /// <summary>At most this many tools are listed under failures.</summary>
    internal const int MaxFailedTools = 10;

    /// <summary>Gathers the section's sources and builds it.</summary>
    public static async Task<WispsIntrospection> BuildAsync(
        IWispExecutionLog log,
        ISkillStore? skillStore,
        IScheduleStore? scheduleStore,
        ScheduleRunCosts? runCosts,
        TimeZoneInfo zone,
        DateTimeOffset now,
        long circuitBreakerTrips,
        CancellationToken ct = default)
    {
        // The log answers oldest first and capped, so ask for everything in the window (#791).
        var records = await log.QueryRecentAsync(now.AddDays(-(WindowDays + 1)), int.MaxValue, ct);
        IReadOnlyList<Skill> skills = skillStore is null ? [] : await skillStore.ListAsync();
        IReadOnlyList<Schedule> schedules = scheduleStore is null ? [] : await scheduleStore.ListAsync();
        var gatedSkips = runCosts is null
            ? new Dictionary<string, int>()
            : (await runCosts.GetSummariesAsync()).ToDictionary(s => s.TaskName, s => s.GatedSkips, StringComparer.Ordinal);

        return Build(records, skills, schedules, gatedSkips, now, zone, circuitBreakerTrips);
    }

    /// <summary>The section, from the given state.</summary>
    internal static WispsIntrospection Build(
        IReadOnlyList<WispExecutionRecord> records,
        IReadOnlyList<Skill> skills,
        IReadOnlyList<Schedule> schedules,
        IReadOnlyDictionary<string, int> gatedSkips,
        DateTimeOffset now,
        TimeZoneInfo zone,
        long circuitBreakerTrips)
    {
        var today = LocalDate(now, zone);
        var firstDay = today.AddDays(-(WindowDays - 1));
        var recentFrom = today.AddDays(-(RecentDays - 1));

        var runs = records
            .Select(r => (Record: r, Day: LocalDate(r.Timestamp, zone)))
            .Where(r => r.Day >= firstDay && r.Day <= today)
            .OrderBy(r => r.Record.Timestamp)
            .ToList();
        var recent = runs.Where(r => r.Day >= recentFrom).Select(r => r.Record).ToList();

        var byDay = runs.ToLookup(r => r.Day);
        var days = Enumerable.Range(0, WindowDays)
            .Select(i => firstDay.AddDays(i))
            .Select(d => new WispDayIntrospection
            {
                Date = d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                Runs = byDay[d].Count(),
                Failures = byDay[d].Count(r => !r.Record.Succeeded),
            })
            .ToList();

        var failed = runs.Select(r => r.Record).Where(r => !r.Succeeded).ToList();
        var saved = SavedWisps(skills, schedules, gatedSkips, runs.Select(r => r.Record).ToList());

        return new WispsIntrospection
        {
            TimeZone = zone.Id,
            WindowDays = WindowDays,
            Since = StartOfDay(firstDay, zone),
            RunsToday = byDay[today].Count(),
            RunsLast7Days = recent.Count,
            RunsLast30Days = runs.Count,
            SuccessRate7Days = recent.Count == 0 ? null : (double)recent.Count(r => r.Succeeded) / recent.Count,
            MedianDurationMs = runs.Count == 0 ? null : Percentile(runs.Select(r => (long)r.Record.DurationMs), 0.5),
            SavedWispCount = saved.Count,
            CostUsd = Cost(runs.Select(r => r.Record)),
            Days = days,
            Wisps = Groups(runs, recentFrom),
            FailureCategories = Counts(failed.Select(r => r.FailureCategory ?? "Unknown")),
            FailedTools = [.. Counts(failed.Where(r => !string.IsNullOrEmpty(r.FailedToolName)).Select(r => r.FailedToolName!))
                .Take(MaxFailedTools)],
            Saved = saved,
            CircuitBreakerTrips = circuitBreakerTrips,
        };
    }

    /// <summary>
    /// What a run is grouped under: the saved wisp it was run from, else its shape (or, on records
    /// from before shape hashes, its exact definition).
    /// </summary>
    internal static string GroupKey(WispExecutionRecord record) =>
        !string.IsNullOrEmpty(record.SavedFrom)
            ? $"saved:{record.SavedFrom}"
            : $"shape:{record.ShapeHash ?? record.DefinitionHash}";

    private static IReadOnlyList<WispRunGroupIntrospection> Groups(
        IReadOnlyList<(WispExecutionRecord Record, DateOnly Day)> runs, DateOnly recentFrom) =>
    [
        .. runs
            // Case-insensitive, as skill and resource names are: a gate's target is the text it was
            // set with, which can differ in case from the stored names a spawn_wisps reference logs.
            .GroupBy(r => GroupKey(r.Record), StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                // Runs are in time order, so the last is the latest.
                var all = g.Select(r => r.Record).ToList();
                var latest = all[^1];
                var lastFailure = all.LastOrDefault(r => !r.Succeeded);
                var durations = all.Select(r => (long)r.DurationMs).ToList();
                var recent = g.Where(r => r.Day >= recentFrom).Select(r => r.Record).ToList();
                var earlier = g.Where(r => r.Day < recentFrom).Select(r => r.Record).ToList();
                return new WispRunGroupIntrospection
                {
                    Key = g.Key,
                    Label = string.IsNullOrEmpty(latest.SavedFrom) ? latest.Description : latest.SavedFrom,
                    Saved = !string.IsNullOrEmpty(latest.SavedFrom),
                    SavedFrom = string.IsNullOrEmpty(latest.SavedFrom) ? null : latest.SavedFrom,
                    Runs = all.Count,
                    Succeeded = all.Count(r => r.Succeeded),
                    // #949: successful runs recorded as a retry of another run — recoveries.
                    RecoveredOnRetry = all.Count(r => r.Succeeded && !string.IsNullOrEmpty(r.RetryOf)),
                    MedianDurationMs = Percentile(durations, 0.5),
                    P95DurationMs = Percentile(durations, 0.95),
                    LastRunAt = latest.Timestamp,
                    CostUsd = Cost(all),
                    LastFailureAt = lastFailure?.Timestamp,
                    LastFailedStep = lastFailure?.FailedStepId,
                    LastFailureCategory = lastFailure?.FailureCategory,
                    FailureRateRising = FailureRateRising(recent, earlier),
                };
            })
            .OrderByDescending(g => g.Runs)
            .ThenByDescending(g => g.LastRunAt),
    ];

    /// <summary>
    /// The recent runs fail noticeably more often than the earlier ones: at least 3 recent runs with
    /// 2 failures, at least 3 earlier runs to compare with, and a failure rate 20 points or more above
    /// the earlier rate. A wisp with no earlier history isn't "rising".
    /// </summary>
    internal static bool FailureRateRising(
        IReadOnlyList<WispExecutionRecord> recent, IReadOnlyList<WispExecutionRecord> earlier)
    {
        var recentFailures = recent.Count(r => !r.Succeeded);
        if (recent.Count < 3 || recentFailures < 2 || earlier.Count < 3)
            return false;
        var recentRate = (double)recentFailures / recent.Count;
        var earlierRate = (double)earlier.Count(r => !r.Succeeded) / earlier.Count;
        return recentRate - earlierRate >= 0.2;
    }

    private static IReadOnlyList<SavedWispIntrospection> SavedWisps(
        IReadOnlyList<Skill> skills,
        IReadOnlyList<Schedule> schedules,
        IReadOnlyDictionary<string, int> gatedSkips,
        IReadOnlyList<WispExecutionRecord> runs)
    {
        var bySavedFrom = runs.Where(r => !string.IsNullOrEmpty(r.SavedFrom))
            .ToLookup(r => r.SavedFrom!, StringComparer.OrdinalIgnoreCase);
        var gates = schedules.Where(s => s.Gate is not null)
            .ToLookup(s => s.Gate!.Target, StringComparer.OrdinalIgnoreCase);

        return
        [
            .. skills
                .SelectMany(skill => (skill.Manifest ?? [])
                    .Where(r => r.Type == SkillResourceType.Wisp)
                    .Select(r => (Id: $"{skill.Name}/{r.Filename}", r.Description)))
                .OrderBy(w => w.Id, StringComparer.Ordinal)
                .Select(w =>
                {
                    var used = bySavedFrom[w.Id].ToList();
                    return new SavedWispIntrospection
                    {
                        Id = w.Id,
                        Description = w.Description,
                        RunsByReference = used.Count,
                        LastRunAt = used.Count == 0 ? null : used.Max(r => r.Timestamp),
                        SuccessRate = used.Count == 0 ? null : (double)used.Count(r => r.Succeeded) / used.Count,
                        Gates = [.. gates[w.Id].Select(s => new WispGateUseIntrospection
                        {
                            Schedule = s.Name,
                            GatedSkips = gatedSkips.GetValueOrDefault(s.Name),
                        })],
                    };
                }),
        ];
    }

    private static IReadOnlyList<WispCountIntrospection> Counts(IEnumerable<string> names) =>
    [
        .. names
            .GroupBy(n => n, StringComparer.Ordinal)
            .Select(g => new WispCountIntrospection { Name = g.Key, Count = g.Count() })
            .OrderByDescending(c => c.Count)
            .ThenBy(c => c.Name, StringComparer.Ordinal),
    ];

    /// <summary>
    /// The summed cost of the runs that recorded one (#933); null when none did, so runs from before
    /// the field read as unknown, not free.
    /// </summary>
    internal static double? Cost(IEnumerable<WispExecutionRecord> records)
    {
        double? total = null;
        foreach (var record in records)
            if (record.CostUsd is { } cost)
                total = (total ?? 0) + cost;
        return total;
    }

    /// <summary>The nearest-rank percentile <paramref name="p"/> (0–1) of <paramref name="values"/>; 0 when empty.</summary>
    internal static long Percentile(IEnumerable<long> values, double p)
    {
        var sorted = values.Order().ToList();
        if (sorted.Count == 0)
            return 0;
        var rank = (int)Math.Ceiling(p * sorted.Count);
        return sorted[Math.Clamp(rank, 1, sorted.Count) - 1];
    }

    private static DateOnly LocalDate(DateTimeOffset at, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);

    /// <summary>
    /// The first instant of <paramref name="day"/> in <paramref name="zone"/>. Where the clocks change
    /// at midnight, that midnight may not exist (the day starts at the first valid time) or may occur
    /// twice (the earlier one counts).
    /// </summary>
    internal static DateTimeOffset StartOfDay(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local))
            local = local.AddMinutes(15);
        var offset = zone.IsAmbiguousTime(local)
            ? zone.GetAmbiguousTimeOffsets(local).Max()
            : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset);
    }
}
