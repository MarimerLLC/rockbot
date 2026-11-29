using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace RockBot.Agent.ActionGate;

/// <summary>One line of the pending-action audit log (#871).</summary>
internal sealed record PendingActionAuditEntry
{
    public required DateTimeOffset At { get; init; }

    /// <summary>pending, reused, approved, executed, failed, rejected, expired, unavailable or edit-refused.</summary>
    public required string Event { get; init; }

    public required string ActionId { get; init; }
    public string? Tool { get; init; }
    public string? Target { get; init; }
    public string? Origin { get; init; }
    public string? SessionId { get; init; }
    public string? Reason { get; init; }
    public string? RuleId { get; init; }

    /// <summary>Who decided, for approved and rejected.</summary>
    public string? DecidedBy { get; init; }

    public string? Message { get; init; }

    /// <summary>Fingerprint of the arguments that run (or would have), never the arguments themselves (#879).</summary>
    public string? ArgumentsFingerprint { get; init; }

    /// <summary>Fingerprint of the arguments as queued, when the user edited them (#879).</summary>
    public string? OriginalArgumentsFingerprint { get; init; }

    /// <summary>Who edited the arguments before approving (#879).</summary>
    public string? EditedBy { get; init; }

    public static PendingActionAuditEntry From(PendingAction action, string @event, DateTimeOffset at, string? message = null) => new()
    {
        ArgumentsFingerprint = PendingActionEditing.Fingerprint(action.ArgumentsJson),
        OriginalArgumentsFingerprint = action.OriginalArgumentsJson is { } original ? PendingActionEditing.Fingerprint(original) : null,
        EditedBy = action.EditedBy,
        At = at,
        Event = @event,
        ActionId = action.Id,
        Tool = action.EffectiveToolName,
        Target = action.Target,
        Origin = action.Origin,
        SessionId = action.SessionId ?? action.RunSessionId,
        Reason = action.Reason,
        RuleId = action.RuleId,
        DecidedBy = action.DecidedBy,
        Message = message,
    };
}

/// <summary>
/// Append-only JSONL audit of every pending action's life (#871): <c>{BasePath}/action-gate/audit.jsonl</c>.
/// Arguments are not written: the record says what happened and who decided, not the payload.
/// </summary>
internal sealed class PendingActionAuditLog(string path, ILogger? logger = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ILogger _logger = logger ?? NullLogger.Instance;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public string FilePath => path;

    public async Task AppendAsync(PendingActionAuditEntry entry, CancellationToken ct = default)
    {
        try
        {
            var line = JsonSerializer.Serialize(entry, JsonOptions) + "\n";
            await _lock.WaitAsync(ct);
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                await File.AppendAllTextAsync(path, line, CancellationToken.None);
            }
            finally
            {
                _lock.Release();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An audit write failure must not stop the approval itself.
            _logger.LogWarning(ex, "Could not write pending-action audit entry {Event} for {ActionId}", entry.Event, entry.ActionId);
        }
    }
}
