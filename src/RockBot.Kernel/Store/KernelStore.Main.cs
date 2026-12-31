namespace RockBot.Kernel.Store;

// The Main conversation: the id of the one thread the clients default to, kept in the settings table.
public sealed partial class KernelStore
{
    private const string MainKey = "main_thread";

    /// <summary>The Main conversation's id, or null: none is set, or the one set no longer exists,
    /// is not a user conversation, or is archived. Renaming the thread changes nothing — the
    /// pointer is its id, and its title is free to change.</summary>
    public async Task<string?> GetMainThreadAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        var id = await Scalar(connection, "SELECT value FROM settings WHERE key = $key;", ct, null, ("$key", MainKey)) as string;
        if (id is null)
            return null;
        return await Scalar(connection,
            "SELECT 1 FROM sessions WHERE id = $id AND kind = 'user' AND archived_at IS NULL;", ct, null, ("$id", id)) is null
            ? null
            : id;
    }

    /// <summary>Sets the Main conversation, replacing any other.</summary>
    public Task SetMainThreadAsync(string id, CancellationToken ct = default) =>
        WriteMainAsync("INSERT INTO settings (key, value) VALUES ($key, $id) ON CONFLICT(key) DO UPDATE SET value = $id;", id, ct);

    /// <summary>Removes the pointer when it is this conversation's; another's stays.</summary>
    public Task ClearMainThreadAsync(string id, CancellationToken ct = default) =>
        WriteMainAsync("DELETE FROM settings WHERE key = $key AND value = $id;", id, ct);

    private async Task WriteMainAsync(string sql, string id, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$key", MainKey);
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(ct);
    }
}
