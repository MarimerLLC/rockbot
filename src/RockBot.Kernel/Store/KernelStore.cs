using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;

namespace RockBot.Kernel.Store;

/// <summary>
/// A session. <paramref name="Summary"/> stands for its compacted messages; <paramref name="OpenRun"/>
/// is set while a run is going, so a run cut short by a restart is resumed. <paramref name="Title"/>
/// is the conversation's name — null while it has none, and then its id names it.
/// <paramref name="ArchivedAt"/> is set once the conversation is removed: nothing is deleted, and
/// the session stays readable by id, but <see cref="ListSessionsAsync"/> leaves it out.
/// </summary>
public sealed record SessionInfo(
    string Id, string Kind, string? ParentId, string Model, DateTimeOffset CreatedAt, string? Summary = null, string? OpenRun = null,
    string? Title = null, DateTimeOffset? ArchivedAt = null);

public sealed record StoredMessage(long Sequence, ChatMessage Message, bool Compacted, DateTimeOffset CreatedAt);

/// <summary>One input for a session: a user message, a background result, a schedule fire.</summary>
public sealed record InboxItem(long Id, string SessionId, string Kind, string Payload, DateTimeOffset CreatedAt);

/// <summary>
/// Tokens and estimated cost of one model call. <paramref name="FallbackFor"/> is the model it stood
/// in for, when <paramref name="Model"/> answered as a fallback.
/// </summary>
public sealed record UsageRecord(
    string RunId, string SessionId, string Model, long InputTokens, long OutputTokens, long CachedInputTokens,
    long CacheWriteTokens, double Cost, string? FallbackFor = null);

/// <summary>
/// Model calls added up: by model, or for everything (<paramref name="Model"/> "*"), with how many of
/// them, and at what cost, were a fallback standing in for another model.
/// </summary>
public sealed record UsageTotal(
    string Model, long Calls, long InputTokens, long CachedInputTokens, long OutputTokens, double Cost,
    long FallbackCalls = 0, double FallbackCost = 0);

/// <summary>One run's model calls added up. <paramref name="Model"/> lists every model it used.</summary>
public sealed record RunUsage(
    string RunId, string SessionId, string Model, DateTimeOffset Started, DateTimeOffset Ended, long Calls,
    long InputTokens, long CachedInputTokens, long OutputTokens, double Cost);

/// <summary>
/// The kernel's durable state in one SQLite file. Schema changes are numbered migrations,
/// tracked with <c>PRAGMA user_version</c>.
/// </summary>
public sealed partial class KernelStore
{
    private static readonly string[] Migrations =
    [
        """
        CREATE TABLE sessions (
            id         TEXT PRIMARY KEY,
            kind       TEXT NOT NULL,
            parent_id  TEXT NULL,
            model      TEXT NOT NULL,
            created_at TEXT NOT NULL
        );
        CREATE TABLE messages (
            session_id TEXT NOT NULL REFERENCES sessions(id),
            seq        INTEGER NOT NULL,
            role       TEXT NOT NULL,
            json       TEXT NOT NULL,
            compacted  INTEGER NOT NULL DEFAULT 0,
            created_at TEXT NOT NULL,
            PRIMARY KEY (session_id, seq)
        );
        """,
        """
        ALTER TABLE sessions ADD COLUMN summary TEXT NULL;
        ALTER TABLE sessions ADD COLUMN open_run TEXT NULL;
        ALTER TABLE sessions ADD COLUMN mirrored_seq INTEGER NOT NULL DEFAULT 0;
        CREATE TABLE inbox (
            id           INTEGER PRIMARY KEY AUTOINCREMENT,
            session_id   TEXT NOT NULL REFERENCES sessions(id),
            kind         TEXT NOT NULL,
            payload      TEXT NOT NULL,
            state        TEXT NOT NULL DEFAULT 'pending',
            created_at   TEXT NOT NULL,
            delivered_at TEXT NULL
        );
        CREATE INDEX inbox_pending ON inbox (state, session_id);
        CREATE TABLE usage (
            id                  INTEGER PRIMARY KEY AUTOINCREMENT,
            run_id              TEXT NOT NULL,
            session_id          TEXT NOT NULL,
            model               TEXT NOT NULL,
            input_tokens        INTEGER NOT NULL,
            output_tokens       INTEGER NOT NULL,
            cached_input_tokens INTEGER NOT NULL,
            cache_write_tokens  INTEGER NOT NULL,
            cost                REAL NOT NULL,
            at                  TEXT NOT NULL
        );
        CREATE INDEX usage_run ON usage (run_id);
        CREATE INDEX usage_at ON usage (at);
        """,
        """
        CREATE TABLE schedules (
            id         TEXT PRIMARY KEY,
            session_id TEXT NOT NULL REFERENCES sessions(id),
            cron       TEXT NULL,
            time_zone  TEXT NOT NULL,
            prompt     TEXT NOT NULL,
            next_fire  TEXT NULL,
            enabled    INTEGER NOT NULL DEFAULT 1,
            created_at TEXT NOT NULL
        );
        CREATE INDEX schedules_due ON schedules (enabled, next_fire);
        CREATE TABLE notifications (
            id         INTEGER PRIMARY KEY AUTOINCREMENT,
            session_id TEXT NOT NULL,
            run_id     TEXT NOT NULL,
            kind       TEXT NOT NULL,
            text       TEXT NOT NULL,
            created_at TEXT NOT NULL
        );
        """,
        """
        ALTER TABLE schedules ADD COLUMN gate TEXT NULL;
        ALTER TABLE schedules ADD COLUMN max_skips INTEGER NOT NULL DEFAULT 6;
        ALTER TABLE schedules ADD COLUMN skips INTEGER NOT NULL DEFAULT 0;
        CREATE TABLE schedule_skips (schedule_id TEXT NOT NULL, at TEXT NOT NULL);
        CREATE INDEX schedule_skips_at ON schedule_skips (at);
        """,
        """
        CREATE TABLE attachments (
            id               INTEGER PRIMARY KEY AUTOINCREMENT,
            session_id       TEXT NOT NULL REFERENCES sessions(id),
            media_type       TEXT NOT NULL,
            bytes            BLOB NOT NULL,
            estimated_tokens INTEGER NOT NULL,
            created_at       TEXT NOT NULL
        );
        """,
        """
        ALTER TABLE schedules ADD COLUMN paused INTEGER NOT NULL DEFAULT 0;
        """,
        """
        ALTER TABLE usage ADD COLUMN fallback_for TEXT NULL;
        """,
        """
        ALTER TABLE sessions ADD COLUMN title TEXT NULL;
        ALTER TABLE sessions ADD COLUMN archived_at TEXT NULL;
        """,
        """
        ALTER TABLE sessions ADD COLUMN title_tries INTEGER NOT NULL DEFAULT 0;
        """,
        """
        ALTER TABLE sessions ADD COLUMN notifications_seen INTEGER NULL;
        """,
        """
        CREATE TABLE saved_responses (
            id         TEXT PRIMARY KEY,
            label      TEXT NOT NULL,
            text       TEXT NOT NULL,
            thread_id  TEXT NOT NULL,
            saved_at   TEXT NOT NULL,
            deleted_at TEXT NULL
        );
        """,
        """
        CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        """,
    ];

    private const string SessionColumns = "id, kind, parent_id, model, created_at, summary, open_run, title, archived_at";

    private readonly string _connectionString;
    private readonly TimeProvider _time;

    public KernelStore(string databasePath, TimeProvider? time = null)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = true,
        }.ToString();
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Creates the database or brings its schema up to date.</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await Execute(connection, "PRAGMA journal_mode = WAL;", ct);

        var version = Convert.ToInt32(await Scalar(connection, "PRAGMA user_version;", ct));
        for (var i = version; i < Migrations.Length; i++)
        {
            await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
            await Execute(connection, Migrations[i], ct, tx);
            await Execute(connection, $"PRAGMA user_version = {i + 1};", ct, tx);
            await tx.CommitAsync(ct);
        }
    }

    public async Task<SessionInfo?> GetSessionAsync(string id, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SessionColumns} FROM sessions WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadSession(reader) : null;
    }

    /// <summary>Sessions of the given kinds that are not archived, most recently active first — the
    /// Main conversation, if there is one, comes first whatever its last activity — with the time of
    /// their last message.</summary>
    public async Task<IReadOnlyList<(SessionInfo Session, DateTimeOffset LastActivity)>> ListSessionsAsync(
        IReadOnlyCollection<string> kinds, int limit, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        var names = kinds.Select((_, i) => $"$k{i}").ToList();
        command.CommandText = $"""
            SELECT {SessionColumns}, COALESCE((SELECT MAX(m.created_at) FROM messages m WHERE m.session_id = s.id), s.created_at) AS last
            FROM sessions s WHERE kind IN ({string.Join(", ", names)}) AND s.archived_at IS NULL
            ORDER BY COALESCE(s.kind = 'user' AND s.id = (SELECT value FROM settings WHERE key = 'main_thread'), 0) DESC,
                     last DESC
            LIMIT $limit;
            """;
        foreach (var (kind, i) in kinds.Select((k, i) => (k, i)))
            command.Parameters.AddWithValue($"$k{i}", kind);
        command.Parameters.AddWithValue("$limit", limit);
        var list = new List<(SessionInfo, DateTimeOffset)>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add((ReadSession(reader), DateTimeOffset.Parse(reader.GetString(9))));
        return list;
    }

    /// <summary>Returns the session, creating it with the given kind and model if it is new.</summary>
    public async Task<SessionInfo> GetOrCreateSessionAsync(
        string id, string kind, string model, string? parentId = null, CancellationToken ct = default)
    {
        await using (var connection = await OpenAsync(ct))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO sessions (id, kind, parent_id, model, created_at)
                VALUES ($id, $kind, $parent, $model, $created)
                ON CONFLICT(id) DO NOTHING;
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$kind", kind);
            command.Parameters.AddWithValue("$parent", (object?)parentId ?? DBNull.Value);
            command.Parameters.AddWithValue("$model", model);
            command.Parameters.AddWithValue("$created", _time.GetUtcNow().ToString("O"));
            await command.ExecuteNonQueryAsync(ct);
        }

        return (await GetSessionAsync(id, ct))!;
    }

    /// <summary>Sets the model alias a session's next runs use; false when there is no such session.</summary>
    public async Task<bool> SetSessionModelAsync(string id, string model, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE sessions SET model = $model WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$model", model);
        return await command.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>The most characters a session title may carry; the web endpoint refuses a longer
    /// one with a 400 rather than truncating it.</summary>
    public const int MaxTitleChars = 100;

    /// <summary>How often a session's inputs may ask a model for its title.</summary>
    public const int MaxTitleTries = 3;

    /// <summary>
    /// Takes one of the tries to title a session; false when it needs none (it has a title, or is
    /// archived) or has none left. There is at most one try per request the session was sent, so
    /// what else wakes it (a background result, say) doesn't ask again about the same text.
    /// </summary>
    public async Task<bool> TakeTitleTryAsync(string id, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        return Convert.ToInt64(await Scalar(connection, $"""
            UPDATE sessions SET title_tries = title_tries + 1
            WHERE id = $id AND title IS NULL AND archived_at IS NULL AND title_tries < {MaxTitleTries}
              AND title_tries < (SELECT COUNT(*) FROM inbox WHERE session_id = $id AND kind IN ('user', 'schedule'));
            SELECT changes();
            """, ct, null, ("$id", id))) > 0;
    }

    /// <summary>The first few requests a session was sent (the user's messages, a schedule's prompt), as they were written.</summary>
    public async Task<IReadOnlyList<string>> GetFirstRequestsAsync(string id, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload FROM inbox WHERE session_id = $id AND kind IN ('user', 'schedule') ORDER BY id LIMIT 5;";
        command.Parameters.AddWithValue("$id", id);
        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(reader.GetString(0));
        return result;
    }

    /// <summary>Gives a session a title it didn't have; false when it has one by now, such as one the user typed meanwhile.</summary>
    public async Task<bool> SetAutoTitleAsync(string id, string title, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        return Convert.ToInt64(await Scalar(connection,
            "UPDATE sessions SET title = $title WHERE id = $id AND title IS NULL; SELECT changes();", ct, null,
            ("$id", id), ("$title", title))) > 0;
    }

    /// <summary>Sets a session's title — trimmed, and null or whitespace clears it, so the next
    /// input may title it anew —; false when there is no such session. A title over <see cref="MaxTitleChars"/> characters is an
    /// <see cref="ArgumentException"/>: the web endpoint refuses it before it gets here.</summary>
    public async Task<bool> SetSessionTitleAsync(string id, string? title, CancellationToken ct = default)
    {
        var trimmed = title?.Trim();
        if (trimmed is { Length: > MaxTitleChars })
            throw new ArgumentException($"A title carries at most {MaxTitleChars} characters.", nameof(title));
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE sessions SET title = $title, title_tries = 0 WHERE id = $id;";
        var stored = string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
        command.Parameters.AddWithValue("$title", (object?)stored ?? DBNull.Value);
        command.Parameters.AddWithValue("$id", id);
        return await command.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>Archives a session — sets its <c>archived_at</c> to now —; false when there is no
    /// such session. Nothing is deleted: the session, its messages, usage, attachments and inbox
    /// stay, and <see cref="GetSessionAsync"/> still returns it; <see cref="ListSessionsAsync"/>
    /// leaves it out. A message arriving later does not un-archive it.</summary>
    public async Task<bool> ArchiveSessionAsync(string id, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        return Convert.ToInt64(await Scalar(connection,
            "UPDATE sessions SET archived_at = $now WHERE id = $id; SELECT changes();", ct, null,
            ("$id", id), ("$now", Now()))) > 0;
    }

    /// <summary>Appends messages to a session, in order, in one transaction.</summary>
    public async Task AppendMessagesAsync(string sessionId, IEnumerable<ChatMessage> messages, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await AppendAsync(connection, tx, sessionId, messages, ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>Appends in the caller's transaction, stamped now or with each message's own time.</summary>
    private async Task AppendAsync(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, IEnumerable<ChatMessage> messages, CancellationToken ct,
        IReadOnlyList<DateTimeOffset>? times = null)
    {
        var index = 0;
        var next = Convert.ToInt64(await Scalar(connection,
            "SELECT COALESCE(MAX(seq), 0) + 1 FROM messages WHERE session_id = $id;", ct, tx, ("$id", sessionId)));
        var now = _time.GetUtcNow().ToString("O");

        foreach (var message in messages)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                INSERT INTO messages (session_id, seq, role, json, created_at)
                VALUES ($session, $seq, $role, $json, $created);
                """;
            command.Parameters.AddWithValue("$session", sessionId);
            command.Parameters.AddWithValue("$seq", next++);
            command.Parameters.AddWithValue("$role", message.Role.Value);
            command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(message, AIJsonUtilities.DefaultOptions));
            command.Parameters.AddWithValue("$created", times is null ? now : times[index].ToString("O"));
            index++;
            await command.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>A session's messages in order; compacted ones only when asked for.</summary>
    public async Task<IReadOnlyList<StoredMessage>> GetMessagesAsync(
        string sessionId, bool includeCompacted = false, long afterSequence = 0, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT seq, json, compacted, created_at FROM messages
            WHERE session_id = $id AND seq > $after {(includeCompacted ? "" : "AND compacted = 0")}
            ORDER BY seq;
            """;
        command.Parameters.AddWithValue("$id", sessionId);
        command.Parameters.AddWithValue("$after", afterSequence);

        var result = new List<StoredMessage>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var message = JsonSerializer.Deserialize<ChatMessage>(reader.GetString(1), AIJsonUtilities.DefaultOptions)!;
            result.Add(new StoredMessage(reader.GetInt64(0), message, reader.GetInt64(2) != 0,
                DateTimeOffset.Parse(reader.GetString(3))));
        }
        return result;
    }

    /// <summary>A message the threads' history shows: the user's or the agent's, with text.</summary>
    public static bool IsInHistory(ChatMessage message) =>
        (message.Role == ChatRole.User || message.Role == ChatRole.Assistant) && !string.IsNullOrEmpty(message.Text);

    /// <summary>
    /// The newest page of <see cref="IsInHistory"/> messages of a session: the newest
    /// <paramref name="limit"/> of them, or only those with a sequence below <paramref name="before"/>
    /// when it is given. The rows are read newest first and the reading stops when the page is full,
    /// so a long thread is not loaded whole; the messages come back oldest first.
    /// </summary>
    public async Task<IReadOnlyList<StoredMessage>> GetHistoryPageAsync(
        string sessionId, int limit, long? before = null, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT seq, json, compacted, created_at FROM messages
            WHERE session_id = $id AND role IN ('user', 'assistant') {(before is null ? "" : "AND seq < $before")}
            ORDER BY seq DESC;
            """;
        command.Parameters.AddWithValue("$id", sessionId);
        if (before is not null)
            command.Parameters.AddWithValue("$before", before.Value);

        var result = new List<StoredMessage>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct) && result.Count < limit)
        {
            var message = JsonSerializer.Deserialize<ChatMessage>(reader.GetString(1), AIJsonUtilities.DefaultOptions)!;
            if (!IsInHistory(message))
                continue;
            result.Add(new StoredMessage(reader.GetInt64(0), message, reader.GetInt64(2) != 0,
                DateTimeOffset.Parse(reader.GetString(3))));
        }
        result.Reverse();
        return result;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);
        return connection;
    }

    private static SessionInfo ReadSession(SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.IsDBNull(2) ? null : reader.GetString(2),
        reader.GetString(3),
        DateTimeOffset.Parse(reader.GetString(4)),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.IsDBNull(8) ? null : DateTimeOffset.Parse(reader.GetString(8)));

    private static async Task Execute(SqliteConnection connection, string sql, CancellationToken ct, SqliteTransaction? tx = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<object?> Scalar(
        SqliteConnection connection, string sql, CancellationToken ct, SqliteTransaction? tx = null,
        params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return await command.ExecuteScalarAsync(ct);
    }
}
