using Microsoft.Data.Sqlite;

namespace RockBot.Kernel.Store;

/// <summary>
/// A schedule: a prompt that fires into its own session on a cron expression, or once.
/// <paramref name="NextFire"/> is null once a one-shot schedule has fired. A <paramref name="Gate"/> command may skip
/// the model; after <paramref name="MaxSkips"/> <paramref name="Skips"/> in a row (0: no limit) it fires anyway.
/// </summary>
public sealed record ScheduleInfo(
    string Id, string SessionId, string? Cron, string TimeZone, string Prompt, DateTimeOffset? NextFire, bool Enabled,
    string? Gate = null, int MaxSkips = 6, int Skips = 0);

/// <summary>Output not tied to a client's run: a background result, a schedule's reply.</summary>
public sealed record Notification(long Id, string SessionId, string RunId, string Kind, string Text, DateTimeOffset CreatedAt);

// Schedules and notifications.
public sealed partial class KernelStore
{
    /// <summary>Creates the schedule and its session (kind <c>schedule</c>) in one transaction.</summary>
    public async Task CreateScheduleAsync(ScheduleInfo schedule, string model, string? parentSessionId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = """
                INSERT INTO sessions (id, kind, parent_id, model, created_at) VALUES ($session, 'schedule', $parent, $model, $now);
                INSERT INTO schedules (id, session_id, cron, time_zone, prompt, next_fire, enabled, created_at, gate, max_skips)
                VALUES ($id, $session, $cron, $zone, $prompt, $next, 1, $now, $gate, $max);
                """;
            command.Parameters.AddWithValue("$id", schedule.Id);
            command.Parameters.AddWithValue("$session", schedule.SessionId);
            command.Parameters.AddWithValue("$parent", (object?)parentSessionId ?? DBNull.Value);
            command.Parameters.AddWithValue("$model", model);
            command.Parameters.AddWithValue("$cron", (object?)schedule.Cron ?? DBNull.Value);
            command.Parameters.AddWithValue("$zone", schedule.TimeZone);
            command.Parameters.AddWithValue("$prompt", schedule.Prompt);
            command.Parameters.AddWithValue("$next", (object?)schedule.NextFire?.ToUniversalTime().ToString("O") ?? DBNull.Value);
            command.Parameters.AddWithValue("$now", Now());
            command.Parameters.AddWithValue("$gate", (object?)schedule.Gate ?? DBNull.Value);
            command.Parameters.AddWithValue("$max", schedule.MaxSkips);
            await command.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }


    /// <summary>Fires skipped by a gate since <paramref name="since"/>.</summary>
    public async Task<long> GetSkippedFiresAsync(DateTimeOffset since, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        return Convert.ToInt64(await Scalar(connection,
            "SELECT COUNT(*) FROM schedule_skips WHERE at >= $since;", ct, null, ("$since", since.ToUniversalTime().ToString("O"))));
    }

    public async Task<IReadOnlyList<ScheduleInfo>> ListSchedulesAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {ScheduleColumns} FROM schedules ORDER BY created_at;";
        return await ReadSchedulesAsync(command, ct);
    }

    /// <summary>Disables a schedule. False when there is no enabled schedule with that id.</summary>
    public Task<bool> CancelScheduleAsync(string id, CancellationToken ct = default) => UpdateScheduleAsync(id, "enabled = 0", ct);

    /// <summary>Sets or clears (null) a schedule's gate and resets its skips. False when there is no enabled schedule with that id.</summary>
    public Task<bool> SetScheduleGateAsync(string id, string? gate, int maxSkips, CancellationToken ct = default) =>
        UpdateScheduleAsync(id, "gate = $gate, max_skips = $max, skips = 0", ct, ("$gate", (object?)gate ?? DBNull.Value), ("$max", maxSkips));

    /// <summary>Moves an enabled schedule's next fire (a <c>local</c> schedule, when the user's zone changes).</summary>
    public Task<bool> SetNextFireAsync(string id, DateTimeOffset next, CancellationToken ct = default) =>
        UpdateScheduleAsync(id, "next_fire = $next", ct, ("$next", next.ToUniversalTime().ToString("O")));

    private async Task<bool> UpdateScheduleAsync(string id, string set, CancellationToken ct, params (string, object)[] parameters)
    {
        await using var connection = await OpenAsync(ct);
        return Convert.ToInt64(await Scalar(connection, $"UPDATE schedules SET {set} WHERE id = $id AND enabled = 1; SELECT changes();",
            ct, null, [("$id", id), .. parameters])) > 0;
    }

    /// <summary>
    /// Fires every enabled schedule due at <paramref name="now"/>: queues its prompt in its session
    /// and moves its next fire time, in one transaction, so a fire is neither lost nor repeated.
    /// A schedule whose next time cannot be computed is disabled instead, so it cannot block the
    /// others. A gated schedule fires with its entry in <paramref name="gated"/> as its input; a null
    /// entry skips it (its next time moves, nothing is queued), and one with no entry stays due.
    /// Returns the sessions to wake and the schedules disabled.
    /// </summary>
    public async Task<(IReadOnlyList<string> Sessions, IReadOnlyList<(string Id, string Error)> Disabled)> FireDueSchedulesAsync(
        DateTimeOffset now, Func<ScheduleInfo, DateTimeOffset?> next, IReadOnlyDictionary<string, string?>? gated = null,
        CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        IReadOnlyList<ScheduleInfo> due;
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = $"""
                SELECT {ScheduleColumns} FROM schedules
                WHERE enabled = 1 AND next_fire IS NOT NULL AND next_fire <= $now ORDER BY next_fire;
                """;
            command.Parameters.AddWithValue("$now", now.ToUniversalTime().ToString("O"));
            due = await ReadSchedulesAsync(command, ct);
        }

        var disabled = new List<(string Id, string Error)>();
        foreach (var schedule in due)
        {
            string? input = schedule.Prompt;
            if (schedule.Gate is not null && gated?.TryGetValue(schedule.Id, out input) != true)
                continue;
            DateTimeOffset? following;
            try
            {
                following = next(schedule);
            }
            catch (Exception ex)
            {
                disabled.Add((schedule.Id, ex.Message));
                await Execute(connection, $"UPDATE schedules SET enabled = 0 WHERE id = '{schedule.Id.Replace("'", "''")}';", ct, tx);
                continue;
            }

            await using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                INSERT INTO inbox (session_id, kind, payload, created_at) SELECT $session, 'schedule', $prompt, $now WHERE $prompt IS NOT NULL;
                INSERT INTO schedule_skips (schedule_id, at) SELECT $id, $now WHERE $prompt IS NULL;
                UPDATE schedules SET next_fire = $next, enabled = $enabled, skips = IIF($prompt IS NULL, skips + 1, 0) WHERE id = $id;
                """;
            command.Parameters.AddWithValue("$session", schedule.SessionId);
            command.Parameters.AddWithValue("$prompt", (object?)input ?? DBNull.Value);
            command.Parameters.AddWithValue("$now", Now());
            command.Parameters.AddWithValue("$next", (object?)following?.ToUniversalTime().ToString("O") ?? DBNull.Value);
            command.Parameters.AddWithValue("$enabled", following is null ? 0 : 1);
            command.Parameters.AddWithValue("$id", schedule.Id);
            await command.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        var fired = due.Where(s => !disabled.Any(d => d.Id == s.Id) && (s.Gate is null || gated?.GetValueOrDefault(s.Id) is not null))
            .Select(s => s.SessionId).Distinct().ToList();
        return (fired, disabled);
    }

    public async Task<Notification> AddNotificationAsync(string sessionId, string runId, string kind, string text, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        await using var connection = await OpenAsync(ct);
        var id = Convert.ToInt64(await Scalar(connection, """
            INSERT INTO notifications (session_id, run_id, kind, text, created_at) VALUES ($session, $run, $kind, $text, $now);
            SELECT last_insert_rowid();
            """, ct, null, ("$session", sessionId), ("$run", runId), ("$kind", kind), ("$text", text), ("$now", now.ToString("O"))));
        return new Notification(id, sessionId, runId, kind, text, now);
    }

    /// <summary>Notifications after <paramref name="afterId"/>, oldest first.</summary>
    public async Task<IReadOnlyList<Notification>> GetNotificationsAfterAsync(long afterId, int limit = 500, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, session_id, run_id, kind, text, created_at FROM notifications
            WHERE id > $after ORDER BY id LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$after", afterId);
        command.Parameters.AddWithValue("$limit", limit);
        var result = new List<Notification>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(new Notification(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), DateTimeOffset.Parse(reader.GetString(5))));
        }
        return result;
    }

    /// <summary>The id of the newest notification, or 0.</summary>
    public async Task<long> GetLastNotificationIdAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        return Convert.ToInt64(await Scalar(connection, "SELECT COALESCE(MAX(id), 0) FROM notifications;", ct));
    }

    private const string ScheduleColumns = "id, session_id, cron, time_zone, prompt, next_fire, enabled, gate, max_skips, skips";


    private static async Task<IReadOnlyList<ScheduleInfo>> ReadSchedulesAsync(SqliteCommand command, CancellationToken ct)
    {
        var result = new List<ScheduleInfo>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(new ScheduleInfo(
                reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.IsDBNull(5) ? null : DateTimeOffset.Parse(reader.GetString(5)), reader.GetInt64(6) != 0,
                reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetInt32(8), reader.GetInt32(9)));
        }
        return result;
    }
}
