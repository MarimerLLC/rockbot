using RockBot.UserProxy.ChatState;

namespace RockBot.UserProxy.Blazor.Services;

/// <summary>
/// How the activity panel words and groups wisps (#933): batches, what started a wisp, how it ended,
/// and the links between a wisp and the subagent, worker or schedule behind it. Kept out of the
/// component so the rules are testable without rendering it.
/// </summary>
public static class WispActivityView
{
    /// <summary>Wisps from one <c>spawn_wisps</c> call, in the order they appear.</summary>
    /// <param name="Items">The members the tab lists; a batch of one is drawn as a plain card.</param>
    /// <param name="Tally">
    /// The whole batch as the view has seen it, including members the tab no longer lists (it keeps
    /// only the most recent finished wisps); null when unknown.
    /// </param>
    public sealed record Batch(string Key, IReadOnlyList<ActivityItem> Items, WispBatchTally? Tally = null)
    {
        public bool IsRunning => Items.Any(i => i.IsRunning);

        /// <summary>How many wisps the batch had, listed or not.</summary>
        public int Total => Math.Max(Tally?.Total ?? 0, Items.Count);

        /// <summary>"batch of 4 · 2 running · 1 failed".</summary>
        public string Header
        {
            get
            {
                var parts = new List<string> { $"batch of {Total}" };
                var running = Items.Count(i => i.IsRunning);
                var failed = Math.Max(Tally?.Failed ?? 0, Items.Count(i => i.Wisp?.Finished is { Succeeded: false }));
                if (running > 0)
                    parts.Add($"{running} running");
                if (failed > 0)
                    parts.Add($"{failed} failed");
                return string.Join(" · ", parts);
            }
        }
    }

    /// <summary>
    /// The tab's wisps grouped by batch, in the order their first member appears. Running batches
    /// (any member still running) come first, then finished ones.
    /// </summary>
    public static (IReadOnlyList<Batch> Running, IReadOnlyList<Batch> Finished) Batches(
        ActivityGroup group, IReadOnlyDictionary<string, WispBatchTally>? tallies = null)
    {
        var batches = group.Running.Concat(group.Finished)
            .GroupBy(i => i.Wisp?.BatchId ?? i.Id, StringComparer.Ordinal)
            .Select(g => new Batch(g.Key, [.. g], tallies?.GetValueOrDefault(g.Key)))
            .ToList();
        return ([.. batches.Where(b => b.IsRunning)], [.. batches.Where(b => !b.IsRunning)]);
    }

    /// <summary>What started a wisp, in words; null when the agent didn't say.</summary>
    public static string? StartedBy(WispRunView? wisp) => wisp?.StartedByKind switch
    {
        "user" => "Started by RockBot in this chat",
        "schedule" => $"Started by schedule {wisp.StartedByName}",
        "gate" => $"Gate of schedule {wisp.StartedByName}",
        "subagent" => $"Started by subagent {wisp.StartedByName}",
        "worker" => $"Started by worker {wisp.StartedByName}",
        "dream" => "Started by the dream",
        "agent" => "Started by RockBot",
        _ => null,
    };

    /// <summary>
    /// The agent name of the subagent's or worker's card a wisp links back to
    /// (<c>subagent-{id}</c>, <c>worker-{id}</c>), or null when something else started it.
    /// </summary>
    public static string? StartedByRunName(WispRunView? wisp) => wisp switch
    {
        { StartedByKind: "subagent", StartedByName: { Length: > 0 } id } => ChatReducer.SubagentAgentName(ReplySourceKind.Subagent, id),
        { StartedByKind: "worker", StartedByName: { Length: > 0 } id } => ChatReducer.SubagentAgentName(ReplySourceKind.Worker, id),
        _ => null,
    };

    /// <summary>The wisps a subagent's or worker's card lists: those it started.</summary>
    public static IReadOnlyList<ActivityItem> StartedByRun(ActivityDigest digest, string? runAgentName) =>
        runAgentName is null
            ? []
            : [.. All(digest.Wisps).Where(i => string.Equals(StartedByRunName(i.Wisp), runAgentName, StringComparison.OrdinalIgnoreCase))];

    /// <summary>
    /// Wisps that also belong on the Background tasks tab: schedule gates and the dream's, which
    /// have no card of their own there.
    /// </summary>
    public static ActivityGroup Background(ActivityDigest digest) => new(
        [.. digest.Wisps.Running.Where(IsBackground)],
        [.. digest.Wisps.Finished.Where(IsBackground)]);

    private static bool IsBackground(ActivityItem item) => item.Wisp?.StartedByKind is "gate" or "dream";

    /// <summary>The finished wisp's details beyond its status line: steps skipped, items, the failing tool.</summary>
    public static IReadOnlyList<string> FinishedDetails(WispFinished? finished)
    {
        if (finished is null)
            return [];
        var lines = new List<string>();
        if (!finished.Succeeded && finished.FailedToolName is { Length: > 0 } tool)
            lines.Add($"Failing tool: {tool}");
        if (finished.GuardSkippedSteps is { Count: > 0 } skipped)
            lines.Add($"Skipped by when: {string.Join(", ", skipped)}");
        foreach (var each in finished.ForEach ?? [])
        {
            var parts = new List<string> { $"{each.Succeeded} of {each.Total} ok" };
            if (each.Failed > 0)
                parts.Add($"{each.Failed} failed");
            if (each.Skipped > 0)
                parts.Add($"{each.Skipped} skipped");
            if (each.Filtered > 0)
                parts.Add($"{each.Filtered} filtered");
            lines.Add($"{each.StepId}: {string.Join(" · ", parts)}");
        }
        // #948: how much of the run went in asking and answering an agent's questions.
        var summary = $"{finished.StepsCompleted} of {finished.StepCount} steps · {WispRunView.Duration(finished.DurationMs)}";
        if (finished.InputRounds > 0)
            summary += $" · {finished.InputRounds} input round{(finished.InputRounds == 1 ? "" : "s")}";
        lines.Add(summary);
        return lines;
    }

    private static IEnumerable<ActivityItem> All(ActivityGroup group) => group.Running.Concat(group.Finished);
}
