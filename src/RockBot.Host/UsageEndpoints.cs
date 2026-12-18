using RockBot.Kernel.Store;

namespace RockBot.Host;

/// <summary>
/// <c>GET /usage</c>: tokens and estimated cost from the kernel's own usage table, recorded at
/// each model call; nothing here asks the model.
/// </summary>
public static class UsageEndpoints
{
    /// <summary><paramref name="SkippedFires"/>: schedule fires a gate skipped, so no model call (#971).</summary>
    public sealed record Period(string Name, UsageTotal Total, long SkippedFires);

    public sealed record UsageReport(DateTimeOffset Since, IReadOnlyList<Period> Periods, IReadOnlyList<UsageTotal> Models, IReadOnlyList<RunUsage> Runs);

    public static void MapUsage(this WebApplication app)
    {
        app.MapGet("/usage", async (int? days, int? runs, string? session, KernelStore store, CancellationToken ct) =>
        {
            var now = DateTimeOffset.UtcNow;
            var since = now - TimeSpan.FromDays(Math.Clamp(days ?? 7, 1, 366));
            var periods = new List<Period>();
            foreach (var (name, span) in new[] { ("24h", TimeSpan.FromDays(1)), ("7d", TimeSpan.FromDays(7)), ("30d", TimeSpan.FromDays(30)) })
                periods.Add(new Period(name, (await store.GetUsageTotalsAsync(now - span, byModel: false, ct))[0], await store.GetSkippedFiresAsync(now - span, ct)));
            return Results.Ok(new UsageReport(
                since,
                periods,
                await store.GetUsageTotalsAsync(since, byModel: true, ct),
                await store.GetRunUsageAsync(since, Math.Clamp(runs ?? 20, 1, 500), string.IsNullOrWhiteSpace(session) ? null : session, ct)));
        });
    }
}
