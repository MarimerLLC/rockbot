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

    /// <summary>The bridge's model calls the Host didn't make (the decision model), recorded with the bridge's token only.</summary>
    public const string RecordPath = "/internal/usage";

    /// <summary>
    /// One call the bridge made: <paramref name="Model"/> is the alias it is recorded under
    /// (<c>decide</c>), <paramref name="Cost"/> the bridge's estimate in USD.
    /// </summary>
    public sealed record BridgeUsage(string? Session, string? Run, string? Model, long InputTokens, long OutputTokens, double Cost);

    public static void MapUsage(this WebApplication app)
    {
        app.MapPost(RecordPath, async (BridgeUsage u, KernelStore store, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(u.Model) || u.InputTokens < 0 || u.OutputTokens < 0 || u.Cost < 0 || !double.IsFinite(u.Cost))
                return Results.Problem("Usage needs a model and counts and a cost that aren't negative.", statusCode: StatusCodes.Status400BadRequest);
            // No session is a call from outside one; it still counts toward the day's spend.
            var session = string.IsNullOrWhiteSpace(u.Session) ? u.Model : u.Session;
            var run = string.IsNullOrWhiteSpace(u.Run) ? $"{u.Model}-{session}" : u.Run;
            await store.RecordUsageAsync(new UsageRecord(run, session, u.Model, u.InputTokens, u.OutputTokens, 0, 0, u.Cost), ct);
            return Results.Ok();
        });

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
