namespace RockBot.UserProxy;

// The wisps section of AgentIntrospectionResponse (#933, stage 1): the agent's wisp run history,
// built from its wisp execution log, its skill store and its schedules, without an LLM call. Like
// the rest of the response it carries no step parameters, inputs or outputs: only names, counts,
// durations and failure categories.

/// <summary>Wisp run history over the last <see cref="WindowDays"/> days.</summary>
public sealed record WispsIntrospection
{
    /// <summary>The IANA or Windows id of the zone "today" and the days are counted in.</summary>
    public string TimeZone { get; init; } = "UTC";

    /// <summary>How many days of history the section covers.</summary>
    public int WindowDays { get; init; }

    /// <summary>The start of the window.</summary>
    public DateTimeOffset Since { get; init; }

    public int RunsToday { get; init; }

    public int RunsLast7Days { get; init; }

    public int RunsLast30Days { get; init; }

    /// <summary>Share of the last 7 days' runs that succeeded, 0–1. Null when there were none.</summary>
    public double? SuccessRate7Days { get; init; }

    /// <summary>Median run duration over the window. Null when there were no runs.</summary>
    public long? MedianDurationMs { get; init; }

    /// <summary>Wisps saved as skill resources.</summary>
    public int SavedWispCount { get; init; }

    /// <summary>
    /// The estimated cost of the window's wisp LLM requests (#933), from the runs that recorded it.
    /// Null when no run did (runs from before the field, or wisps with no LLM step).
    /// </summary>
    public double? CostUsd { get; init; }

    /// <summary>One row per day of the window, oldest first, including days with no runs.</summary>
    public IReadOnlyList<WispDayIntrospection> Days { get; init; } = [];

    /// <summary>
    /// Runs grouped by wisp: a saved wisp run by reference is one row; other runs are grouped by
    /// their shape. Most runs first.
    /// </summary>
    public IReadOnlyList<WispRunGroupIntrospection> Wisps { get; init; } = [];

    /// <summary>Failed runs by failure category, most first.</summary>
    public IReadOnlyList<WispCountIntrospection> FailureCategories { get; init; } = [];

    /// <summary>Failed runs by the tool the failing step called, most first; the most frequent tools only.</summary>
    public IReadOnlyList<WispCountIntrospection> FailedTools { get; init; } = [];

    /// <summary>Every wisp saved as a skill resource.</summary>
    public IReadOnlyList<SavedWispIntrospection> Saved { get; init; } = [];

    /// <summary>
    /// Wisp dispatches the circuit breaker refused since the agent started
    /// (<see cref="AgentIntrospectionResponse.StartedAt"/>). Those runs are not in the history.
    /// </summary>
    public long CircuitBreakerTrips { get; init; }
}

public sealed record WispDayIntrospection
{
    /// <summary>The day, <c>yyyy-MM-dd</c>, in <see cref="WispsIntrospection.TimeZone"/>.</summary>
    public string Date { get; init; } = "";

    public int Runs { get; init; }

    public int Failures { get; init; }
}

/// <summary>The runs of one wisp over the window.</summary>
public sealed record WispRunGroupIntrospection
{
    /// <summary>
    /// What groups the runs: <c>saved:{skill/resource}</c> for a saved wisp run by reference,
    /// otherwise <c>shape:{hash}</c>.
    /// </summary>
    public string Key { get; init; } = "";

    /// <summary>The saved wisp's <c>skill/resource</c>, or else the latest run's description.</summary>
    public string Label { get; init; } = "";

    /// <summary>The runs were of a saved wisp, run by reference.</summary>
    public bool Saved { get; init; }

    /// <summary>The saved wisp's <c>skill/resource</c>, when <see cref="Saved"/>.</summary>
    public string? SavedFrom { get; init; }

    public int Runs { get; init; }

    public int Succeeded { get; init; }

    /// <summary>
    /// Runs that succeeded as a retry of an earlier run (#949): recorded with a retry link — the
    /// caller's own <c>retry_of</c>, or one inferred from a recent failure of the same definition —
    /// and succeeded. A wisp that recovers on retry shows it here rather than as failures alone.
    /// </summary>
    public int RecoveredOnRetry { get; init; }

    public long MedianDurationMs { get; init; }

    public long P95DurationMs { get; init; }

    public DateTimeOffset LastRunAt { get; init; }

    /// <summary>
    /// The estimated cost of these runs' LLM requests (#933), summed over the runs that recorded
    /// it; null when none did.
    /// </summary>
    public double? CostUsd { get; init; }

    public DateTimeOffset? LastFailureAt { get; init; }

    /// <summary>The step the latest failed run failed at.</summary>
    public string? LastFailedStep { get; init; }

    /// <summary>The failure category of the latest failed run.</summary>
    public string? LastFailureCategory { get; init; }

    /// <summary>
    /// The last 7 days failed noticeably more often than the rest of the window (at least 3 runs and
    /// 2 failures in the last 7 days, at least 3 earlier runs, and a failure rate 20 points or more
    /// above the earlier one).
    /// </summary>
    public bool FailureRateRising { get; init; }
}

/// <summary>A name and how many failed runs it accounts for.</summary>
public sealed record WispCountIntrospection
{
    public string Name { get; init; } = "";

    public int Count { get; init; }
}

/// <summary>A wisp saved as a skill resource.</summary>
public sealed record SavedWispIntrospection
{
    /// <summary><c>skill/resource</c>: the name a wisp is run by reference with.</summary>
    public string Id { get; init; } = "";

    public string Description { get; init; } = "";

    /// <summary>Runs by reference over the window (including schedule gate runs).</summary>
    public int RunsByReference { get; init; }

    public DateTimeOffset? LastRunAt { get; init; }

    /// <summary>Share of those runs that succeeded, 0–1. Null when there were none.</summary>
    public double? SuccessRate { get; init; }

    /// <summary>The schedules that run this wisp as their gate.</summary>
    public IReadOnlyList<WispGateUseIntrospection> Gates { get; init; } = [];
}

/// <summary>A schedule gated on a saved wisp.</summary>
public sealed record WispGateUseIntrospection
{
    public string Schedule { get; init; } = "";

    /// <summary>The schedule's recent runs the gate skipped.</summary>
    public int GatedSkips { get; init; }
}
