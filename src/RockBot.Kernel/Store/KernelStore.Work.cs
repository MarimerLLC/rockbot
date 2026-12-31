using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;

namespace RockBot.Kernel.Store;

/// <summary>
/// What the notification feed got from other sessions than the one it is for: the newest
/// <see cref="ActivityNote.MaxItems"/>, oldest first, each with its session's title, and how many
/// older ones are left out.
/// </summary>
public sealed record FeedActivity(IReadOnlyList<(Notification Item, string? Title)> Items, long LeftOut);

/// <summary>One background run, as the listing shows it. <see cref="Status"/> is <c>running</c>,
/// <c>queued</c> or <c>finished</c>; <see cref="Task"/> is the run's first input, whole — the caller
/// clips it; <see cref="Steps"/> is its count of model calls, without the note a stop leaves in
/// its history (a run stopped before notes were marked still counts it); <see cref="Latest"/> is what its last assistant message said, or the tools it is calling.</summary>
public sealed record RunInfo(
    string Id, string? ParentId, string? ParentTitle, string Model, string Status, DateTimeOffset Created,
    DateTimeOffset LastActivity, string Task, long Steps, string? Latest);

// The inbox, open runs, usage, compaction and history mirroring.
public sealed partial class KernelStore
{
    /// <summary>Adds a pending input for a session and returns its id.</summary>
    public async Task<long> EnqueueAsync(string sessionId, string kind, string payload, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        return Convert.ToInt64(await Scalar(connection, """
            INSERT INTO inbox (session_id, kind, payload, created_at) VALUES ($session, $kind, $payload, $now);
            SELECT last_insert_rowid();
            """, ct, null, ("$session", sessionId), ("$kind", kind), ("$payload", payload), ("$now", Now())));
    }

    /// <summary>
    /// Appends every pending input of the session as a message and marks it delivered, in one
    /// transaction, and returns the inputs in order. In a user's chat, <paramref name="renderActivity"/>
    /// writes what reached the feed since they last wrote there, as a message just before theirs.
    /// </summary>
    public async Task<IReadOnlyList<InboxItem>> DeliverPendingAsync(
        string sessionId, Func<InboxItem, ChatMessage> render, Func<FeedActivity, ChatMessage>? renderActivity = null,
        CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);

        var items = new List<InboxItem>();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = """
                SELECT id, session_id, kind, payload, created_at FROM inbox
                WHERE state = 'pending' AND session_id = $session ORDER BY id;
                """;
            command.Parameters.AddWithValue("$session", sessionId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                items.Add(new InboxItem(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    DateTimeOffset.Parse(reader.GetString(4))));
            }
        }

        if (items.Count > 0)
        {
            // Stamped with the time each input arrived, not when the session got to it.
            var messages = items.Select(i => (Message: render(i), At: i.CreatedAt)).ToList();
            var first = items.FindIndex(i => i.Kind == InputKinds.User);
            if (renderActivity is not null && first >= 0 && await TakeActivityAsync(connection, tx, sessionId, ct) is { } activity)
                messages.Insert(first, (renderActivity(activity), items[first].CreatedAt));
            await AppendAsync(connection, tx, sessionId, messages.Select(m => m.Message), ct, [.. messages.Select(m => m.At)]);
            await Execute(connection, $"""
                UPDATE inbox SET state = 'delivered', delivered_at = '{Now()}'
                WHERE id IN ({string.Join(",", items.Select(i => i.Id))});
                """, ct, tx);
        }
        await tx.CommitAsync(ct);
        return items;
    }

    /// <summary>
    /// What the feed got from other sessions since this thread was last told, and moves its marker past
    /// it. Null when that is nothing, and for any session but a user's chat: a schedule, a background run
    /// or another agent's session is never led to the user's history. A thread with no marker yet looks
    /// back <see cref="ActivityNote.FirstLookBack"/>.
    /// </summary>
    private async Task<FeedActivity?> TakeActivityAsync(SqliteConnection connection, SqliteTransaction tx, string sessionId, CancellationToken ct)
    {
        if (await Scalar(connection, "SELECT kind FROM sessions WHERE id = $id;", ct, tx, ("$id", sessionId)) is not SessionKinds.User)
            return null;

        var items = new List<(Notification, string?)>();
        long total = 0;
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = """
                SELECT n.id, n.session_id, n.run_id, n.kind, n.text, n.created_at, source.title, COUNT(*) OVER ()
                FROM notifications n JOIN sessions chat ON chat.id = $id LEFT JOIN sessions source ON source.id = n.session_id
                WHERE n.session_id <> $id AND IIF(chat.notifications_seen IS NULL, n.created_at >= $since, n.id > chat.notifications_seen)
                ORDER BY n.id DESC LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$id", sessionId);
            command.Parameters.AddWithValue("$since", (_time.GetUtcNow() - ActivityNote.FirstLookBack).ToString("O"));
            command.Parameters.AddWithValue("$limit", ActivityNote.MaxItems);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                items.Insert(0, (new Notification(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader.GetString(4), DateTimeOffset.Parse(reader.GetString(5))), reader.IsDBNull(6) ? null : reader.GetString(6)));
                total = reader.GetInt64(7);
            }
        }

        await Scalar(connection, "UPDATE sessions SET notifications_seen = (SELECT COALESCE(MAX(id), 0) FROM notifications) WHERE id = $id;",
            ct, tx, ("$id", sessionId));
        return items.Count == 0 ? null : new FeedActivity(items, total - items.Count);
    }

    /// <summary>Sessions with pending inputs or a run that a restart cut short.</summary>
    public async Task<IReadOnlyList<string>> GetSessionsWithWorkAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT session_id FROM inbox WHERE state = 'pending'
            UNION SELECT id FROM sessions WHERE open_run IS NOT NULL;
            """;
        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(reader.GetString(0));
        return result;
    }

    public async Task<bool> HasPendingAsync(string sessionId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        return Convert.ToInt64(await Scalar(connection,
            "SELECT EXISTS (SELECT 1 FROM inbox WHERE state = 'pending' AND session_id = $session);",
            ct, null, ("$session", sessionId))) != 0;
    }

    /// <summary>The background runs, active ones first and then newest first: its own children when <paramref name="parentId"/>
    /// is given, otherwise every run; only the running and queued ones unless <paramref name="all"/>.
    /// Not archived. The task and the latest text come back whole; the caller clips them.</summary>
    public async Task<List<RunInfo>> ListRunsAsync(string? parentId, bool all, int limit, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        var where = new List<string> { "s.kind = 'run'", "s.archived_at IS NULL" };
        if (parentId is not null)
            where.Add("s.parent_id = $parent");
        if (!all)
            where.Add("(s.open_run IS NOT NULL OR EXISTS (SELECT 1 FROM inbox i WHERE i.session_id = s.id AND i.state = 'pending'))");
        command.CommandText = $"""
            SELECT s.id, s.parent_id, p.title, s.model,
                   CASE WHEN s.open_run IS NOT NULL THEN 'running'
                        WHEN EXISTS (SELECT 1 FROM inbox i WHERE i.session_id = s.id AND i.state = 'pending') THEN 'queued'
                        ELSE 'finished' END AS status,
                   s.created_at,
                   COALESCE((SELECT MAX(m.created_at) FROM messages m WHERE m.session_id = s.id), s.created_at),
                   (SELECT i.payload FROM inbox i WHERE i.state IN ('pending', 'delivered') AND i.session_id = s.id ORDER BY i.id LIMIT 1), -- both states, so the index serves it
                   (SELECT COUNT(*) FROM messages m WHERE m.session_id = s.id AND m.role = 'assistant')
                       - (SELECT COUNT(*) FROM inbox i WHERE i.session_id = s.id AND i.state = 'noted'), -- the stops' notes, no model call
                   (SELECT m.json FROM messages m WHERE m.session_id = s.id AND m.role = 'assistant' ORDER BY m.seq DESC LIMIT 1)
            FROM sessions s LEFT JOIN sessions p ON p.id = s.parent_id
            WHERE {string.Join(" AND ", where)}
            ORDER BY status = 'finished', s.created_at DESC LIMIT $limit;
            """;
        if (parentId is not null)
            command.Parameters.AddWithValue("$parent", parentId);
        command.Parameters.AddWithValue("$limit", limit);
        var result = new List<RunInfo>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(new RunInfo(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                DateTimeOffset.Parse(reader.GetString(5)),
                DateTimeOffset.Parse(reader.GetString(6)),
                reader.IsDBNull(7) ? "" : reader.GetString(7),
                reader.GetInt64(8),
                LatestText(reader.IsDBNull(9) ? null : reader.GetString(9))));
        }
        return result;
    }

    /// <summary>What a run's last assistant message shows as its latest: its text, or the tools it
    /// is calling when it has none. Null when there is no assistant message.</summary>
    private static string? LatestText(string? lastJson)
    {
        if (lastJson is null)
            return null;
        var message = JsonSerializer.Deserialize<ChatMessage>(lastJson, AIJsonUtilities.DefaultOptions);
        if (message is null)
            return null;
        if (!string.IsNullOrWhiteSpace(message.Text))
            return message.Text;
        var calls = message.Contents.OfType<FunctionCallContent>().Select(call => call.Name).ToList();
        return calls.Count > 0 ? $"(calling {string.Join(", ", calls)})" : null;
    }

    /// <summary>Where an event for this session goes: a background run that has finished takes no more
    /// input, so its events go to the session that started it.</summary>
    public async Task<SessionInfo> GetEventSessionAsync(SessionInfo session, CancellationToken ct = default)
    {
        while (session is { Kind: SessionKinds.Run, ParentId: { } parent, OpenRun: null } && !await HasPendingAsync(session.Id, ct)
               && await GetSessionAsync(parent, ct) is { } started)
            session = started;
        return session;
    }

    /// <summary>Stores that the run is to stop, until <see cref="ClearStopAsync"/>: a row in its inbox
    /// that is never delivered.</summary>
    public async Task AddStopAsync(string sessionId, bool byUser, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await Scalar(connection, "INSERT INTO inbox (session_id, kind, payload, state, created_at) VALUES ($session, 'stop', $by, 'stopping', $now);",
            ct, null, ("$session", sessionId), ("$by", byUser ? "user" : "session"), ("$now", Now()));
    }

    /// <summary>
    /// Notes a stopped run in its history — the assistant message a stop ends with — and remembers
    /// the note as one: a row in the run's inbox, in state <c>noted</c>, that is never delivered, as
    /// the stop's own is. <see cref="ListRunsAsync"/> then takes the notes out of the run's steps,
    /// while an assistant message the model wrote with the same words still counts as a model call.
    /// </summary>
    public async Task NoteStoppedAsync(string sessionId, string note, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await AppendAsync(connection, tx, sessionId, [new ChatMessage(ChatRole.Assistant, note)], ct);
        await Scalar(connection, """
            INSERT INTO inbox (session_id, kind, payload, state, created_at) VALUES ($session, 'stop', '', 'noted', $now);
            """, ct, tx, ("$session", sessionId), ("$now", Now()));
        await tx.CommitAsync(ct);
    }

    /// <summary>The stops that have not ended, oldest first, and whether the user made them.</summary>
    public async Task<IReadOnlyList<(string SessionId, bool ByUser)>> GetStopsAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT session_id, payload FROM inbox WHERE state = 'stopping' ORDER BY id;";
        var result = new List<(string, bool)>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add((reader.GetString(0), reader.GetString(1) == "user"));
        return result;
    }

    public async Task ClearStopAsync(string sessionId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await Scalar(connection, "DELETE FROM inbox WHERE state = 'stopping' AND session_id = $session;", ct, null, ("$session", sessionId));
    }

    /// <summary>The running and queued runs anywhere below this session: started by it, or by a run
    /// below it, a finished one included.</summary>
    public async Task<IReadOnlyList<string>> GetActiveRunsBelowAsync(string sessionId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH RECURSIVE below (id) AS (
                SELECT id FROM sessions WHERE parent_id = $id AND kind = 'run'
                UNION SELECT s.id FROM sessions s JOIN below b ON s.parent_id = b.id WHERE s.kind = 'run')
            SELECT s.id FROM below JOIN sessions s ON s.id = below.id
            WHERE s.open_run IS NOT NULL OR EXISTS (SELECT 1 FROM inbox i WHERE i.state = 'pending' AND i.session_id = s.id);
            """;
        command.Parameters.AddWithValue("$id", sessionId);
        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(reader.GetString(0));
        return result;
    }

    /// <summary>Marks a run as open (or, with null, closes it).</summary>
    public Task SetOpenRunAsync(string sessionId, string? runId, CancellationToken ct = default) =>
        UpdateSessionAsync(sessionId, "open_run", runId, ct);

    public async Task RecordUsageAsync(UsageRecord usage, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO usage (run_id, session_id, model, input_tokens, output_tokens, cached_input_tokens, cache_write_tokens, cost, at, fallback_for)
            VALUES ($run, $session, $model, $in, $out, $cached, $write, $cost, $at, $fallback);
            """;
        command.Parameters.AddWithValue("$fallback", (object?)usage.FallbackFor ?? DBNull.Value);
        command.Parameters.AddWithValue("$run", usage.RunId);
        command.Parameters.AddWithValue("$session", usage.SessionId);
        command.Parameters.AddWithValue("$model", usage.Model);
        command.Parameters.AddWithValue("$in", usage.InputTokens);
        command.Parameters.AddWithValue("$out", usage.OutputTokens);
        command.Parameters.AddWithValue("$cached", usage.CachedInputTokens);
        command.Parameters.AddWithValue("$write", usage.CacheWriteTokens);
        command.Parameters.AddWithValue("$cost", usage.Cost);
        command.Parameters.AddWithValue("$at", Now());
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Input plus output tokens used so far by a run.</summary>
    public async Task<long> GetRunTokensAsync(string runId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        return Convert.ToInt64(await Scalar(connection,
            "SELECT COALESCE(SUM(input_tokens + output_tokens), 0) FROM usage WHERE run_id = $run;", ct, null, ("$run", runId)));
    }

    /// <summary>Model calls since <paramref name="since"/>, by model (all of them when <paramref name="byModel"/> is false, under model "*").</summary>
    public async Task<IReadOnlyList<UsageTotal>> GetUsageTotalsAsync(DateTimeOffset since, bool byModel, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {(byModel ? "model" : "'*'")}, COUNT(*), COALESCE(SUM(input_tokens), 0), COALESCE(SUM(cached_input_tokens), 0),
                   COALESCE(SUM(output_tokens), 0), COALESCE(SUM(cost), 0),
                   COUNT(fallback_for), COALESCE(SUM(CASE WHEN fallback_for IS NULL THEN 0 ELSE cost END), 0)
            FROM usage WHERE at >= $since {(byModel ? "GROUP BY model ORDER BY SUM(cost) DESC, model" : "")};
            """;
        command.Parameters.AddWithValue("$since", since.ToUniversalTime().ToString("O"));
        var result = new List<UsageTotal>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(new UsageTotal(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
                reader.GetInt64(4), reader.GetDouble(5), reader.GetInt64(6), reader.GetDouble(7)));
        }
        return result;
    }

    /// <summary>The newest runs since <paramref name="since"/>, each with its calls, tokens and cost.</summary>
    public async Task<IReadOnlyList<RunUsage>> GetRunUsageAsync(
        DateTimeOffset since, int limit, string? sessionId = null, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT run_id, MIN(session_id), GROUP_CONCAT(DISTINCT model), MIN(at), MAX(at), COUNT(*),
                   SUM(input_tokens), SUM(cached_input_tokens), SUM(output_tokens), SUM(cost)
            FROM usage WHERE at >= $since {(sessionId is null ? "" : "AND session_id = $session")}
            GROUP BY run_id ORDER BY MAX(at) DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$since", since.ToUniversalTime().ToString("O"));
        command.Parameters.AddWithValue("$limit", limit);
        if (sessionId is not null)
            command.Parameters.AddWithValue("$session", sessionId);
        var result = new List<RunUsage>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(new RunUsage(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                DateTimeOffset.Parse(reader.GetString(3)), DateTimeOffset.Parse(reader.GetString(4)), reader.GetInt64(5),
                reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8), reader.GetDouble(9)));
        }
        return result;
    }

    /// <summary>Estimated spend on model calls since <paramref name="since"/>.</summary>
    public async Task<double> GetSpendSinceAsync(DateTimeOffset since, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        return Convert.ToDouble(await Scalar(connection,
            "SELECT COALESCE(SUM(cost), 0) FROM usage WHERE at >= $since;", ct, null, ("$since", since.ToUniversalTime().ToString("O"))));
    }

    /// <summary>
    /// Marks the session's messages up to <paramref name="throughSequence"/> compacted and stores
    /// the summary that replaces them, in one transaction.
    /// </summary>
    public async Task CompactAsync(string sessionId, long throughSequence, string summary, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = """
                UPDATE messages SET compacted = 1 WHERE session_id = $session AND seq <= $seq;
                UPDATE sessions SET summary = $summary WHERE id = $session;
                """;
            command.Parameters.AddWithValue("$session", sessionId);
            command.Parameters.AddWithValue("$seq", throughSequence);
            command.Parameters.AddWithValue("$summary", summary);
            await command.ExecuteNonQueryAsync(ct);
        }
        // What only the compacted messages referred to is in no prompt again.
        await PruneAttachmentsAsync(connection, tx, sessionId, ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>The highest message sequence already copied to the session's JSONL file.</summary>
    public async Task<long> GetMirroredSequenceAsync(string sessionId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        return Convert.ToInt64(await Scalar(connection,
            "SELECT COALESCE((SELECT mirrored_seq FROM sessions WHERE id = $id), 0);", ct, null, ("$id", sessionId)));
    }

    public Task SetMirroredSequenceAsync(string sessionId, long sequence, CancellationToken ct = default) =>
        UpdateSessionAsync(sessionId, "mirrored_seq", sequence, ct);

    private async Task UpdateSessionAsync(string sessionId, string column, object? value, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE sessions SET {column} = $value WHERE id = $id;";
        command.Parameters.AddWithValue("$value", value ?? DBNull.Value);
        command.Parameters.AddWithValue("$id", sessionId);
        await command.ExecuteNonQueryAsync(ct);
    }

    private string Now() => _time.GetUtcNow().ToString("O");
}
