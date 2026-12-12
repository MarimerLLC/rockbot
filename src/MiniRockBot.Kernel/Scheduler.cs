using Cronos;
using Microsoft.Extensions.Logging;
using MiniRockBot.Kernel.Store;

namespace MiniRockBot.Kernel;

/// <summary>
/// Fires due schedules: each fire queues the schedule's prompt in its session and moves its next
/// fire time in one transaction, then wakes the session. Fires missed while the host was down
/// happen once, at start, not once per missed time.
/// </summary>
public sealed class Scheduler(KernelStore store, SessionRunner runner, ILogger<Scheduler> logger, TimeProvider? time = null)
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>The first fire of <paramref name="cron"/> after <paramref name="after"/>, in its time zone.</summary>
    public static DateTimeOffset? NextFire(string cron, string timeZone, DateTimeOffset after) =>
        CronExpression.Parse(cron).GetNextOccurrence(after, TimeZoneInfo.FindSystemTimeZoneById(timeZone));

    /// <summary>Fires what is due now and returns how many sessions it woke.</summary>
    public async Task<int> FireDueAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var (sessions, disabled) = await store.FireDueSchedulesAsync(now, s => s.Cron is null ? null : NextFire(s.Cron, s.TimeZone, now), ct);
        foreach (var (id, error) in disabled)
            logger.LogError("Schedule {ScheduleId} was disabled: its next fire time could not be computed: {Error}", id, error);
        foreach (var sessionId in sessions)
            runner.Wake(sessionId);
        return sessions.Count;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await FireDueAsync(ct);
                await Task.Delay(Interval, _time, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Firing due schedules failed; trying again shortly");
                await Task.Delay(Interval, _time, ct).ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }
    }
}
