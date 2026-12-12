using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;

namespace MiniRockBot.Kernel.Store;

public sealed record SessionInfo(string Id, string Kind, string? ParentId, string Model, DateTimeOffset CreatedAt);

public sealed record StoredMessage(long Sequence, ChatMessage Message, bool Compacted, DateTimeOffset CreatedAt);

/// <summary>
/// The kernel's durable state in one SQLite file. Schema changes are numbered migrations,
/// tracked with <c>PRAGMA user_version</c>.
/// </summary>
public sealed class KernelStore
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
    ];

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
        command.CommandText = "SELECT id, kind, parent_id, model, created_at FROM sessions WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadSession(reader) : null;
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

    /// <summary>Appends messages to a session, in order, in one transaction.</summary>
    public async Task AppendMessagesAsync(string sessionId, IEnumerable<ChatMessage> messages, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);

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
            command.Parameters.AddWithValue("$created", now);
            await command.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    /// <summary>A session's messages in order; compacted ones only when asked for.</summary>
    public async Task<IReadOnlyList<StoredMessage>> GetMessagesAsync(
        string sessionId, bool includeCompacted = false, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT seq, json, compacted, created_at FROM messages
            WHERE session_id = $id {(includeCompacted ? "" : "AND compacted = 0")}
            ORDER BY seq;
            """;
        command.Parameters.AddWithValue("$id", sessionId);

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
        DateTimeOffset.Parse(reader.GetString(4)));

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
