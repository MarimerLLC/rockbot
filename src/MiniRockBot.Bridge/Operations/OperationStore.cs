using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace MiniRockBot.Bridge.Operations;

/// <summary>Kinds of operation.</summary>
internal static class OperationKinds
{
    /// <summary>An MCP tool call: a task, or a plain call parked while the user answers a question.</summary>
    public const string Call = "call";

    /// <summary>A question for the user: from a server (its call is the parent), or the agent's own (<c>ask_user</c>).</summary>
    public const string Question = "question";

    /// <summary>A watched resource: its changes go to the session, with the instructions it was set with.</summary>
    public const string Watch = "watch";

    /// <summary>A message to an A2A agent that runs as a task: <c>remote</c> is the agent's task id.</summary>
    public const string A2A = "a2a";
}

/// <summary>Operation states. An operation is <c>running</c> until it ends in one of the others.</summary>
internal static class OperationStatus
{
    public const string Running = "running";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
    public const string TimedOut = "timed-out";
    public const string Lost = "lost";
}

/// <summary>
/// Remote work in flight: an MCP tool call, or a question waiting for the user. Owned by a
/// session (<paramref name="Session"/>), which hears the ending as an event; <paramref name="Delivered"/>
/// says whether it has.
/// </summary>
/// <param name="Remote">The server's id for the work: a call's task id (empty for a plain call), a question's input key.</param>
/// <param name="ArgumentsJson">The arguments, with secret-looking ones hidden.</param>
/// <param name="ResultJson">The ending: the call's result, or the user's reply to the agent's own question.</param>
/// <param name="Parent">A server's question: the call that asked it.</param>
/// <param name="PausedMs">While a call waits for the user, its deadline stops: the time it had left.</param>
internal sealed record Operation(
    string Id, string Kind, string Status, string Server, string Tool, string Remote, string ArgumentsJson,
    string? Session, string? Run, string Caller, DateTimeOffset Created, DateTimeOffset Deadline, long? PollMs,
    DateTimeOffset? Ended, string? Reason, string? ResultJson, bool CancelledByOwner, bool Delivered,
    string? Parent = null, long? PausedMs = null)
{
    public bool IsRunning => Status == OperationStatus.Running;
}

/// <summary>The bridge's operations ledger, in <c>operations.db</c> in its data directory.</summary>
internal sealed class OperationStore
{
    private const string Columns =
        "id, kind, status, server, tool, remote, arguments, session, run, caller, created, deadline, poll_ms, ended, reason, result, by_owner, delivered, parent, paused_ms";

    private static readonly string[] Migrations =
    [
        """
        CREATE TABLE operations (
            id        TEXT PRIMARY KEY,
            kind      TEXT NOT NULL,
            status    TEXT NOT NULL,
            server    TEXT NOT NULL,
            tool      TEXT NOT NULL,
            remote    TEXT NOT NULL,
            arguments TEXT NOT NULL,
            session   TEXT NULL,
            run       TEXT NULL,
            caller    TEXT NOT NULL,
            created   TEXT NOT NULL,
            deadline  TEXT NOT NULL,
            poll_ms   INTEGER NULL,
            ended     TEXT NULL,
            reason    TEXT NULL,
            result    TEXT NULL,
            by_owner  INTEGER NOT NULL DEFAULT 0,
            delivered INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX operations_status ON operations (status, created);
        CREATE INDEX operations_session ON operations (session, created);
        """,
        """
        ALTER TABLE operations ADD COLUMN parent TEXT NULL;
        ALTER TABLE operations ADD COLUMN paused_ms INTEGER NULL;
        CREATE INDEX operations_parent ON operations (parent);
        """,
    ];

    private readonly string _connectionString;
    private readonly SemaphoreSlim _init = new(1, 1);
    private bool _ready;

    public OperationStore(string databasePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        // Owner-only, like approvals.db: results can hold the user's data.
        if (!OperatingSystem.IsWindows())
        {
            if (!File.Exists(databasePath))
                File.Create(databasePath).Dispose();
            File.SetUnixFileMode(databasePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = true }.ToString();
    }

    public static string NewId() => $"op-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}";

    public async Task AddAsync(Operation op, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await ExecuteAsync(connection, $"""
            INSERT INTO operations ({Columns})
            VALUES ($id, $kind, $status, $server, $tool, $remote, $arguments, $session, $run, $caller, $created, $deadline, $poll, NULL, NULL, NULL, 0, 0, $parent, $paused);
            """, ct, ("$parent", op.Parent), ("$paused", op.PausedMs),
            ("$id", op.Id), ("$kind", op.Kind), ("$status", op.Status), ("$server", op.Server), ("$tool", op.Tool),
            ("$remote", op.Remote), ("$arguments", op.ArgumentsJson), ("$session", op.Session), ("$run", op.Run),
            ("$caller", op.Caller), ("$created", op.Created.ToString("O")), ("$deadline", op.Deadline.ToString("O")), ("$poll", op.PollMs));
    }

    public async Task<Operation?> GetAsync(string id, CancellationToken ct)
    {
        var found = await QueryAsync("WHERE id = $id", ct, ("$id", id));
        return found.Count == 0 ? null : found[0];
    }

    /// <summary>The newest operations, of one session or all; only running ones unless <paramref name="all"/>.</summary>
    public Task<IReadOnlyList<Operation>> ListAsync(string? session, bool all, int limit, CancellationToken ct) =>
        QueryAsync(
            "WHERE ($session IS NULL OR session = $session) AND ($all = 1 OR status = 'running') ORDER BY created DESC LIMIT $limit", ct,
            ("$session", session), ("$all", all ? 1 : 0), ("$limit", limit));

    public Task<IReadOnlyList<Operation>> RunningAsync(CancellationToken ct) =>
        QueryAsync("WHERE status = 'running' ORDER BY created", ct);

    /// <summary>What a session hasn't been told yet: ended operations, and questions waiting for the user.</summary>
    public Task<IReadOnlyList<Operation>> UndeliveredAsync(CancellationToken ct) =>
        QueryAsync("WHERE (status <> 'running' OR kind = 'question') AND delivered = 0 ORDER BY created", ct);

    /// <summary>A call's questions, open or not.</summary>
    public Task<IReadOnlyList<Operation>> QuestionsOfAsync(string parent, CancellationToken ct) =>
        QueryAsync("WHERE parent = $parent ORDER BY created", ct, ("$parent", parent));

    /// <summary>Questions still waiting, past their deadline or all.</summary>
    public Task<IReadOnlyList<Operation>> OpenQuestionsAsync(DateTimeOffset? dueBy, CancellationToken ct) =>
        QueryAsync("WHERE kind = 'question' AND status = 'running' AND ($due IS NULL OR deadline <= $due) ORDER BY created", ct,
            ("$due", dueBy?.ToString("O")));

    /// <summary>Records a watch's last delivered content hash.</summary>
    public async Task SetRemoteAsync(string id, string remote, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await ExecuteAsync(connection, "UPDATE operations SET remote = $remote WHERE id = $id;", ct, ("$remote", remote), ("$id", id));
    }

    /// <summary>A watch set again: its new instructions and end.</summary>
    public async Task RenewAsync(string id, string argumentsJson, DateTimeOffset deadline, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await ExecuteAsync(connection, "UPDATE operations SET arguments = $arguments, deadline = $deadline WHERE id = $id AND status = 'running';", ct,
            ("$arguments", argumentsJson), ("$deadline", deadline.ToString("O")), ("$id", id));
    }

    /// <summary>Stops a call's deadline (<paramref name="pausedMs"/> left) or starts it again (null, with the new deadline).</summary>
    public async Task SetDeadlineAsync(string id, DateTimeOffset deadline, long? pausedMs, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await ExecuteAsync(connection, "UPDATE operations SET deadline = $deadline, paused_ms = $paused WHERE id = $id;", ct,
            ("$deadline", deadline.ToString("O")), ("$paused", pausedMs), ("$id", id));
    }

    /// <summary>Records how a running operation ended; false when it had ended already.</summary>
    public async Task<bool> EndAsync(string id, string status, string? reason, string? resultJson, bool byOwner, DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        return await ExecuteAsync(connection, """
            UPDATE operations SET status = $status, reason = $reason, result = $result, by_owner = $owner, ended = $now
            WHERE id = $id AND status = 'running';
            """, ct,
            ("$status", status), ("$reason", reason), ("$result", resultJson), ("$owner", byOwner ? 1 : 0),
            ("$now", now.ToString("O")), ("$id", id)) == 1;
    }

    public async Task SetPollAsync(string id, long pollMs, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await ExecuteAsync(connection, "UPDATE operations SET poll_ms = $poll WHERE id = $id;", ct, ("$poll", pollMs), ("$id", id));
    }

    public async Task MarkDeliveredAsync(string id, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await ExecuteAsync(connection, "UPDATE operations SET delivered = 1 WHERE id = $id;", ct, ("$id", id));
    }

    /// <summary>A finished background run's operations pass to the session that started it.</summary>
    public async Task<int> HandOverAsync(string from, string to, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        return await ExecuteAsync(connection, "UPDATE operations SET session = $to WHERE session = $from AND (status = 'running' OR delivered = 0);", ct,
            ("$to", to), ("$from", from));
    }

    private async Task<IReadOnlyList<Operation>> QueryAsync(string where, CancellationToken ct, params (string, object?)[] parameters)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM operations {where};";
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var result = new List<Operation>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
            result.Add(new Operation(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetString(5), reader.GetString(6), Text(7), Text(8), reader.GetString(9),
                DateTimeOffset.Parse(reader.GetString(10)), DateTimeOffset.Parse(reader.GetString(11)),
                reader.IsDBNull(12) ? null : reader.GetInt64(12), Text(13) is { } ended ? DateTimeOffset.Parse(ended) : null,
                Text(14), Text(15), reader.GetInt64(16) != 0, reader.GetInt64(17) != 0,
                Text(18), reader.IsDBNull(19) ? null : reader.GetInt64(19)));
        }
        return result;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);
        if (_ready)
            return connection;

        await _init.WaitAsync(ct);
        try
        {
            if (!_ready)
            {
                await ExecuteAsync(connection, "PRAGMA journal_mode = WAL;", ct);
                await using var tx = connection.BeginTransaction(deferred: false);
                await using var version = connection.CreateCommand();
                version.Transaction = tx;
                version.CommandText = "PRAGMA user_version;";
                for (var i = Convert.ToInt32(await version.ExecuteScalarAsync(ct)); i < Migrations.Length; i++)
                {
                    await ExecuteAsync(connection, Migrations[i], ct, tx);
                    await ExecuteAsync(connection, $"PRAGMA user_version = {i + 1};", ct, tx);
                }
                await tx.CommitAsync(ct);
                _ready = true;
            }
        }
        finally
        {
            _init.Release();
        }
        return connection;
    }

    private static Task<int> ExecuteAsync(SqliteConnection connection, string sql, CancellationToken ct, params (string, object?)[] parameters) =>
        ExecuteAsync(connection, sql, ct, null, parameters);

    private static async Task<int> ExecuteAsync(
        SqliteConnection connection, string sql, CancellationToken ct, SqliteTransaction? tx, params (string, object?)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return await command.ExecuteNonQueryAsync(ct);
    }
}
