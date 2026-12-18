using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace RockBot.Bridge.Approvals;

/// <summary>
/// One call that waited for the user. States: <c>pending</c>, then <c>running</c> once approved,
/// then <c>done</c>; or <c>rejected</c>, <c>expired</c>, or <c>interrupted</c> (the bridge stopped
/// while it ran, so it may or may not have run). <paramref name="Delivered"/> says whether the
/// session has been told the outcome.
/// </summary>
internal sealed record Approval(
    string Id, string State, string Server, string Tool, string Effect, string ArgumentsJson,
    string? Session, string? Run, string Caller, DateTimeOffset Created, DateTimeOffset? Decided,
    string? Reason, string? ResultJson, bool Delivered, string? OriginalJson = null);

/// <summary>The user let one session call one tool without asking, until <paramref name="Expires"/>.</summary>
internal sealed record Grant(string Id, string Server, string Tool, string Session, DateTimeOffset Created, DateTimeOffset Expires);

/// <summary>A rule the bridge proposed after the user approved the same call several times.</summary>
internal sealed record RuleProposal(string Key, string Server, string Tool, string RuleJson, int Count, DateTimeOffset Created);

/// <summary>
/// The bridge's approvals and rule proposals, in <c>approvals.db</c> in its data directory. The
/// arguments are kept whole, because an approved call runs from them; views hide secret-looking ones.
/// </summary>
internal sealed class ApprovalStore
{
    private const string Columns =
        "id, state, server, tool, effect, arguments, session, run, caller, created, decided, reason, result, delivered, original";

    private static readonly string[] Migrations =
    [
        """
        CREATE TABLE approvals (
            id        TEXT PRIMARY KEY,
            state     TEXT NOT NULL,
            server    TEXT NOT NULL,
            tool      TEXT NOT NULL,
            effect    TEXT NOT NULL,
            arguments TEXT NOT NULL,
            session   TEXT NULL,
            run       TEXT NULL,
            caller    TEXT NOT NULL,
            created   TEXT NOT NULL,
            decided   TEXT NULL,
            reason    TEXT NULL,
            result    TEXT NULL,
            delivered INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX approvals_state ON approvals (state, created);
        CREATE TABLE proposals (
            key     TEXT PRIMARY KEY,
            server  TEXT NOT NULL,
            tool    TEXT NOT NULL,
            rule    TEXT NOT NULL,
            count   INTEGER NOT NULL,
            created TEXT NOT NULL
        );
        """,
        // The user decides a proposal: accepted ones become rules the gate reads; neither is proposed again.
        """
        ALTER TABLE proposals ADD COLUMN status TEXT NOT NULL DEFAULT 'open';
        CREATE TABLE rules (
            id      TEXT PRIMARY KEY,
            rule    TEXT NOT NULL,
            created TEXT NOT NULL
        );
        CREATE TABLE grants (
            id      TEXT PRIMARY KEY,
            server  TEXT NOT NULL,
            tool    TEXT NOT NULL,
            session TEXT NOT NULL,
            created TEXT NOT NULL,
            expires TEXT NOT NULL
        );
        """,
        // The agent's arguments, when the user changed them before approving (#975); arguments holds what ran.
        "ALTER TABLE approvals ADD COLUMN original TEXT NULL;",
    ];

    private readonly string _connectionString;
    private readonly SemaphoreSlim _init = new(1, 1);
    private bool _ready;

    public ApprovalStore(string databasePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        // Owner-only, like the OAuth tokens: it holds calls' arguments whole. SQLite gives its
        // journal files the database file's mode.
        if (!OperatingSystem.IsWindows())
        {
            if (!File.Exists(databasePath))
                File.Create(databasePath).Dispose();
            File.SetUnixFileMode(databasePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = true }.ToString();
    }

    /// <summary>Records a call that waits for the user; returns its id.</summary>
    public async Task<string> RequestAsync(
        string server, string tool, string effect, IReadOnlyDictionary<string, object?> arguments, string? session, string? run,
        string caller, DateTimeOffset now, CancellationToken ct)
    {
        var id = $"apr-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}";
        await AddAsync(new Approval(id, "pending", server, tool, effect, JsonSerializer.Serialize(arguments), session, run,
            caller, now, null, null, null, false), ct);
        return id;
    }

    private async Task AddAsync(Approval approval, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await ExecuteAsync(connection, $"""
            INSERT INTO approvals ({Columns})
            VALUES ($id, $state, $server, $tool, $effect, $arguments, $session, $run, $caller, $created, NULL, NULL, NULL, 0, NULL);
            """, ct,
            ("$id", approval.Id), ("$state", approval.State), ("$server", approval.Server), ("$tool", approval.Tool),
            ("$effect", approval.Effect), ("$arguments", approval.ArgumentsJson), ("$session", approval.Session),
            ("$run", approval.Run), ("$caller", approval.Caller), ("$created", approval.Created.ToString("O")));
    }

    public async Task<Approval?> GetAsync(string id, CancellationToken ct)
    {
        var found = await QueryAsync("WHERE id = $id", ct, ("$id", id));
        return found.Count == 0 ? null : found[0];
    }

    /// <summary>The newest approvals, in one state or all.</summary>
    public Task<IReadOnlyList<Approval>> ListAsync(string? state, int limit, CancellationToken ct) => state is null
        ? QueryAsync("ORDER BY created DESC LIMIT $limit", ct, ("$limit", limit))
        : QueryAsync("WHERE state = $state ORDER BY created DESC LIMIT $limit", ct, ("$state", state), ("$limit", limit));

    /// <summary>
    /// Moves a pending approval to <paramref name="to"/>, once: of two callers, only one wins.
    /// False when it was not pending.
    /// </summary>
    public async Task<bool> DecideAsync(string id, string to, string? reason, DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        return await ExecuteAsync(connection,
            "UPDATE approvals SET state = $to, decided = $now, reason = $reason WHERE id = $id AND state = 'pending';", ct,
            ("$to", to), ("$now", now.ToString("O")), ("$reason", reason), ("$id", id)) == 1;
    }

    /// <summary>The user's changed arguments for an approval they just approved; the agent's are kept as the original.</summary>
    public async Task EditAsync(string id, string argumentsJson, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await ExecuteAsync(connection,
            "UPDATE approvals SET original = arguments, arguments = $arguments WHERE id = $id AND state = 'running';", ct,
            ("$arguments", argumentsJson), ("$id", id));
    }

    /// <summary>Records how a running approval ended, to be delivered to its session.</summary>
    public async Task FinishAsync(string id, string state, string resultJson, string? note, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await ExecuteAsync(connection,
            "UPDATE approvals SET state = $state, result = $result, reason = COALESCE($note, reason) WHERE id = $id AND state = 'running';", ct,
            ("$state", state), ("$result", resultJson), ("$note", note), ("$id", id));
    }

    public async Task MarkDeliveredAsync(string id, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await ExecuteAsync(connection, "UPDATE approvals SET delivered = 1 WHERE id = $id;", ct, ("$id", id));
    }

    /// <summary>Decided approvals whose session hasn't been told yet.</summary>
    public Task<IReadOnlyList<Approval>> UndeliveredAsync(CancellationToken ct) => QueryAsync(
        "WHERE delivered = 0 AND state IN ('done', 'rejected', 'expired', 'interrupted') ORDER BY created", ct);

    /// <summary>Pending approvals created before <paramref name="cutoff"/> expire.</summary>
    public async Task<int> ExpireAsync(DateTimeOffset cutoff, DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        return await ExecuteAsync(connection,
            "UPDATE approvals SET state = 'expired', decided = $now WHERE state = 'pending' AND created < $cutoff;", ct,
            ("$now", now.ToString("O")), ("$cutoff", cutoff.ToString("O")));
    }

    /// <summary>At startup: a call that was running when the bridge stopped may or may not have run, and is never run again.</summary>
    public async Task<int> InterruptRunningAsync(DateTimeOffset startedAt, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        return await ExecuteAsync(connection,
            "UPDATE approvals SET state = 'interrupted' WHERE state = 'running' AND decided < $started;", ct,
            ("$started", startedAt.ToString("O")));
    }

    /// <summary>Approvals of this tool that ran since <paramref name="since"/>.</summary>
    public Task<IReadOnlyList<Approval>> RanAsync(string server, string tool, DateTimeOffset since, CancellationToken ct) => QueryAsync(
        "WHERE server = $server AND tool = $tool AND state = 'done' AND created >= $since ORDER BY created", ct,
        ("$server", server), ("$tool", tool), ("$since", since.ToString("O")));

    /// <summary>Adds a proposal; false when the same one was already made.</summary>
    public async Task<bool> AddProposalAsync(RuleProposal proposal, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        return await ExecuteAsync(connection, """
            INSERT INTO proposals (key, server, tool, rule, count, created) VALUES ($key, $server, $tool, $rule, $count, $created)
            ON CONFLICT(key) DO NOTHING;
            """, ct,
            ("$key", proposal.Key), ("$server", proposal.Server), ("$tool", proposal.Tool), ("$rule", proposal.RuleJson),
            ("$count", proposal.Count), ("$created", proposal.Created.ToString("O"))) == 1;
    }

    /// <summary>Proposals the user hasn't decided yet.</summary>
    public async Task<IReadOnlyList<RuleProposal>> ProposalsAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, server, tool, rule, count, created FROM proposals WHERE status = 'open' ORDER BY created DESC;";
        var result = new List<RuleProposal>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(new RuleProposal(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetInt32(4), DateTimeOffset.Parse(reader.GetString(5))));
        }
        return result;
    }

    /// <summary>
    /// Ends an open proposal: <c>accepted</c> also stores its rule, under the proposal's key, in the
    /// same transaction. False when it was not open (decided already, or no such proposal).
    /// </summary>
    public async Task<bool> DecideProposalAsync(string key, bool accept, DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var tx = connection.BeginTransaction(deferred: false);
        if (await ExecuteAsync(connection, "UPDATE proposals SET status = $status WHERE key = $key AND status = 'open';", ct, tx,
                ("$status", accept ? "accepted" : "dismissed"), ("$key", key)) != 1)
            return false;
        if (accept)
        {
            await ExecuteAsync(connection, """
                INSERT INTO rules (id, rule, created) SELECT key, rule, $now FROM proposals WHERE key = $key
                ON CONFLICT(id) DO NOTHING;
                """, ct, tx, ("$key", key), ("$now", now.ToString("O")));
        }
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>The rules the user accepted, oldest first: id, the rule as <c>Bridge:Autonomy</c> takes it, when.</summary>
    public async Task<IReadOnlyList<(string Id, string RuleJson, DateTimeOffset Created)>> RulesAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, rule, created FROM rules ORDER BY created;";
        var result = new List<(string, string, DateTimeOffset)>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add((reader.GetString(0), reader.GetString(1), DateTimeOffset.Parse(reader.GetString(2))));
        return result;
    }

    /// <summary>The accepted rules as the gate matches them; one that no longer parses is skipped.</summary>
    public async Task<IReadOnlyList<AutonomyRule>> AcceptedRulesAsync(CancellationToken ct) =>
        [.. (await RulesAsync(ct)).Select(r => Parse(r.RuleJson)).OfType<AutonomyRule>()];

    private static AutonomyRule? Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<AutonomyRule>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Removes an accepted rule or a grant; false when there was none. A removed rule is not proposed
    /// again: the approvals behind it still count, so it would come back at the very next one.
    /// </summary>
    public async Task<bool> RemoveRuleAsync(string id, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        return await ExecuteAsync(connection, "DELETE FROM rules WHERE id = $id;", ct, ("$id", id)) == 1
            || await ExecuteAsync(connection, "DELETE FROM grants WHERE id = $id;", ct, ("$id", id)) == 1;
    }

    /// <summary>Lets one session repeat one tool without asking until <paramref name="expires"/>; returns its id.</summary>
    public async Task<string> AddGrantAsync(string server, string tool, string session, DateTimeOffset now, DateTimeOffset expires, CancellationToken ct)
    {
        var id = $"grant-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}";
        await using var connection = await OpenAsync(ct);
        await ExecuteAsync(connection, """
            INSERT INTO grants (id, server, tool, session, created, expires) VALUES ($id, $server, $tool, $session, $created, $expires);
            DELETE FROM grants WHERE expires < $created;
            """, ct,
            ("$id", id), ("$server", server), ("$tool", tool), ("$session", session), ("$created", now.ToString("O")), ("$expires", expires.ToString("O")));
        return id;
    }

    /// <summary>The grants still in force at <paramref name="now"/>, oldest first.</summary>
    public async Task<IReadOnlyList<Grant>> GrantsAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        // Compared as instants, not as text: the stored offsets may differ.
        command.CommandText = "SELECT id, server, tool, session, created, expires FROM grants ORDER BY created;";
        var result = new List<Grant>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var grant = new Grant(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                DateTimeOffset.Parse(reader.GetString(4)), DateTimeOffset.Parse(reader.GetString(5)));
            if (grant.Expires > now)
                result.Add(grant);
        }
        return result;
    }

    private async Task<IReadOnlyList<Approval>> QueryAsync(string where, CancellationToken ct, params (string, object?)[] parameters)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM approvals {where};";
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var result = new List<Approval>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
            result.Add(new Approval(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetString(5), Text(6), Text(7), reader.GetString(8), DateTimeOffset.Parse(reader.GetString(9)),
                Text(10) is { } decided ? DateTimeOffset.Parse(decided) : null, Text(11), Text(12), reader.GetInt64(13) != 0, Text(14)));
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
                // IMMEDIATE: another process migrating the same file waits, then sees the new version.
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
