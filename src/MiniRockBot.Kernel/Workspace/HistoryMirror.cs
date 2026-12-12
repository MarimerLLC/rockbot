using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using MiniRockBot.Kernel.Store;

namespace MiniRockBot.Kernel.Workspace;

/// <summary>
/// Copies every stored message to <c>sessions/&lt;id&gt;.jsonl</c> in the workspace, so the model can
/// search its full history after compaction. It catches up from the last copied sequence, so a
/// sandbox that was down misses nothing; a crash between the append and the bookkeeping can
/// repeat lines, never drop them.
/// </summary>
public sealed partial class HistoryMirror(KernelStore store, ISandbox sandbox, ILogger<HistoryMirror> logger)
{
    // Plain characters stay plain (no \u0027 for an apostrophe), so the file greps the way it reads.
    private static readonly JsonSerializerOptions LineOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string PathFor(string sessionId) => $"sessions/{UnsafeChars().Replace(sessionId, "_")}.jsonl";

    public async Task SyncAsync(string sessionId, CancellationToken ct)
    {
        try
        {
            var done = await store.GetMirroredSequenceAsync(sessionId, ct);
            var messages = await store.GetMessagesAsync(sessionId, includeCompacted: true, afterSequence: done, ct: ct);
            if (messages.Count == 0)
                return;

            var lines = new StringBuilder();
            foreach (var stored in messages)
                lines.Append(Line(stored)).Append('\n');
            await sandbox.AppendFileAsync(PathFor(sessionId), lines.ToString(), ct);
            await store.SetMirroredSequenceAsync(sessionId, messages[^1].Sequence, ct);
        }
        catch (SandboxException ex)
        {
            logger.LogWarning("The history of session {SessionId} could not be copied to the workspace: {Message}", sessionId, ex.Message);
        }
    }

    private static string Line(StoredMessage stored) => new JsonObject
    {
        ["seq"] = stored.Sequence,
        ["at"] = stored.CreatedAt.ToString("O"),
        ["role"] = stored.Message.Role.Value,
        ["text"] = stored.Message.Text,
        ["message"] = JsonSerializer.SerializeToNode(stored.Message, AIJsonUtilities.DefaultOptions),
    }.ToJsonString(LineOptions);

    [GeneratedRegex("[^A-Za-z0-9._-]")]
    private static partial Regex UnsafeChars();
}
