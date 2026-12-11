using System.Globalization;

namespace RockBot.UserProxy.ChatState;

/// <summary>
/// One wisp as the view knows it (#933): who started it and in which batch, and how it ended once
/// it has. Built from <see cref="WispStarted"/> and <see cref="WispFinished"/>.
/// </summary>
public sealed record WispRunView
{
    public required string WispId { get; init; }
    public required string BatchId { get; init; }
    public required string Description { get; init; }

    /// <summary>The saved wisp's <c>skill/resource</c>, when it was run by reference.</summary>
    public string? SavedFrom { get; init; }

    /// <summary>The id of the run this one retries (#949), when it was linked to one.</summary>
    public string? RetryOf { get; init; }

    /// <summary><c>user</c>, <c>schedule</c>, <c>gate</c>, <c>subagent</c>, <c>worker</c> or <c>agent</c>.</summary>
    public string? StartedByKind { get; init; }

    /// <summary>The schedule's name, or the subagent's or worker's run id.</summary>
    public string? StartedByName { get; init; }

    public string? ParentToolCallId { get; init; }
    public int StepCount { get; init; }
    public DateTimeOffset StartedAt { get; init; }

    /// <summary>How it ended; null while it runs.</summary>
    public WispFinished? Finished { get; init; }

    public static WispRunView From(WispStarted s) => new()
    {
        WispId = s.WispId,
        BatchId = s.BatchId,
        Description = s.Description,
        SavedFrom = s.SavedFrom,
        RetryOf = s.RetryOf,
        StartedByKind = s.StartedByKind,
        StartedByName = s.StartedByName,
        ParentToolCallId = s.ParentToolCallId,
        StepCount = s.StepCount,
        StartedAt = s.StartedAt,
    };

    public static WispRunView From(WispFinished f) => new()
    {
        WispId = f.WispId,
        BatchId = f.BatchId,
        Description = f.Description,
        SavedFrom = f.SavedFrom,
        RetryOf = f.RetryOf,
        StartedByKind = f.StartedByKind,
        StartedByName = f.StartedByName,
        ParentToolCallId = f.ParentToolCallId,
        StepCount = f.StepCount,
        StartedAt = f.StartedAt,
        Finished = f,
    };

    /// <summary>How a wisp ended, in one line: "Finished in 3.2 s", "Failed at fetch (Timeout): …".</summary>
    public static string Summary(WispFinished f) =>
        f.Succeeded
            ? $"Finished in {Duration(f.DurationMs)}"
            : $"Failed{(f.FailedStepId is { } step ? $" at {step}" : "")}{(f.FailureCategory is { } category ? $" ({category})" : "")}"
              + (string.IsNullOrWhiteSpace(f.Error) ? "" : $": {f.Error}");

    /// <summary>A run's length in words: "850 ms", "4.2 s", "2 min 5 s".</summary>
    public static string Duration(long ms) =>
        ms < 1000 ? $"{ms} ms"
        : ms < 60_000 ? (ms / 1000d).ToString("0.0", CultureInfo.InvariantCulture) + " s"
        : $"{ms / 60_000} min {ms % 60_000 / 1000} s";
}
