namespace RockBot.Kernel.Store;

/// <summary>A reply the user saved: a copy of its text, an optional label, and the session it came from.</summary>
public sealed record SavedResponse(string Id, string Label, string Text, string ThreadId, DateTimeOffset SavedAt);

// The user's saved responses: one list for every client.
public sealed partial class KernelStore
{
    /// <summary>The saved responses, newest first.</summary>
    public async Task<IReadOnlyList<SavedResponse>> ListSavedResponsesAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, label, text, thread_id, saved_at FROM saved_responses WHERE deleted_at IS NULL ORDER BY saved_at DESC, id;";
        var result = new List<SavedResponse>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new SavedResponse(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                DateTimeOffset.Parse(reader.GetString(4))));
        return result;
    }

    /// <summary>
    /// Saves a response under the id its client chose. An id seen before changes nothing, a deleted
    /// one included: a client that sends its copy again neither duplicates it nor brings it back.
    /// </summary>
    public async Task SaveResponseAsync(SavedResponse saved, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await Scalar(connection, """
            INSERT INTO saved_responses (id, label, text, thread_id, saved_at)
            VALUES ($id, $label, $text, $thread, $at) ON CONFLICT(id) DO NOTHING;
            """, ct, null,
            ("$id", saved.Id), ("$label", saved.Label), ("$text", saved.Text), ("$thread", saved.ThreadId),
            ("$at", saved.SavedAt.ToUniversalTime().ToString("O"))); // one offset, so the text sorts by time
    }

    /// <summary>Deletes a saved response's label and text, and remembers its id (see <see cref="SaveResponseAsync"/>).</summary>
    public async Task DeleteSavedResponseAsync(string id, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await Scalar(connection,
            "UPDATE saved_responses SET label = '', text = '', deleted_at = $now WHERE id = $id AND deleted_at IS NULL;",
            ct, null, ("$id", id), ("$now", Now()));
    }
}
