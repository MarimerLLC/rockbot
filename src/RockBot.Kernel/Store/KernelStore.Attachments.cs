using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace RockBot.Kernel.Store;

/// <summary>
/// One file saved for the model to look at. <see cref="Data"/> is null when only what the file costs
/// is wanted, which is all compaction needs.
/// </summary>
public sealed record StoredAttachment(long Id, string MediaType, int Size, int EstimatedTokens, byte[]? Data);

// The attachments of tool results: what a file the model looked at is made of.
public sealed partial class KernelStore
{
    /// <summary>
    /// The ids a stored message refers to, in the order the message stored them. Read from the JSON
    /// rather than by deserializing, which the compaction would pay for on every kept message.
    /// </summary>
    [GeneratedRegex("\"rockbot\\.attachments\"\\s*:\\s*\\[([^\\]]*)\\]")]
    private static partial Regex AttachmentIds();

    /// <summary>Saves an attachment for a session and returns its id.</summary>
    public async Task<long> SaveAttachmentAsync(string sessionId, ToolAttachment attachment, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        return Convert.ToInt64(await Scalar(connection, """
            INSERT INTO attachments (session_id, media_type, bytes, estimated_tokens, created_at)
            VALUES ($session, $media, $bytes, $tokens, $now);
            SELECT last_insert_rowid();
            """, ct, null,
            ("$session", sessionId), ("$media", attachment.MediaType), ("$bytes", attachment.Bytes),
            ("$tokens", attachment.EstimatedTokens), ("$now", Now())));
    }

    /// <summary>
    /// The named attachments in id order. The bytes come only when asked for: a prompt needs them,
    /// a token estimate and a compaction transcript do not.
    /// </summary>
    public async Task<IReadOnlyList<StoredAttachment>> LoadAttachmentsAsync(
        IEnumerable<long> ids, bool withData = false, CancellationToken ct = default)
    {
        var wanted = ids.Distinct().ToList();
        if (wanted.Count == 0)
            return [];

        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        var names = wanted.Select((_, i) => $"$id{i}").ToArray();
        command.CommandText = $"""
            SELECT id, media_type, LENGTH(bytes), estimated_tokens{(withData ? ", bytes" : "")}
            FROM attachments WHERE id IN ({string.Join(", ", names)});
            """;
        for (var i = 0; i < wanted.Count; i++)
            command.Parameters.AddWithValue($"$id{i}", wanted[i]);

        var result = new List<StoredAttachment>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(new StoredAttachment(
                reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3),
                withData && !reader.IsDBNull(4) ? reader.GetFieldValue<byte[]>(4) : null));
        }
        return result.OrderBy(a => wanted.IndexOf(a.Id)).ToList();
    }

    /// <summary>
    /// Deletes the attachments a compacted message referred to and no kept message does: after a
    /// compaction they are in no prompt again. An attachment no message refers to yet — one a tool
    /// step saved whose message is not stored yet — is left alone.
    /// </summary>
    private static async Task PruneAttachmentsAsync(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, CancellationToken ct)
    {
        var kept = new HashSet<long>();
        var compacted = new HashSet<long>();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = "SELECT json, compacted FROM messages WHERE session_id = $session;";
            command.Parameters.AddWithValue("$session", sessionId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var referred = reader.GetInt32(1) == 0 ? kept : compacted;
                foreach (Match match in AttachmentIds().Matches(reader.GetString(0)))
                    foreach (var id in match.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        if (long.TryParse(id, out var parsed))
                            referred.Add(parsed);
            }
        }
        compacted.ExceptWith(kept);

        var stale = new List<long>();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = "SELECT id FROM attachments WHERE session_id = $session;";
            command.Parameters.AddWithValue("$session", sessionId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetInt64(0);
                if (compacted.Contains(id))
                    stale.Add(id);
            }
        }

        if (stale.Count == 0)
            return;

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = $"DELETE FROM attachments WHERE id IN ({string.Join(", ", stale)});";
            await command.ExecuteNonQueryAsync(ct);
        }
    }
}
