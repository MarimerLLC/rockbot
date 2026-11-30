using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Host;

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

    /// <summary>
    /// The call's shape: tool, target and the names of the arguments it set, never their values
    /// (<see cref="PendingActionSummary.BuildShape"/>, #880). The dream's rule suggestions quote it
    /// as evidence.
    /// </summary>
    public string? Summary { get; init; }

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
        Summary = PendingActionSummary.BuildShape(action.EffectiveToolName, action.Target, action.ArgumentsJson),
    };
}

/// <summary>
/// Append-only JSONL audit of every pending action's life (#871): <c>{BasePath}/action-gate/audit.jsonl</c>.
/// Arguments are not written: the record says what happened and who decided, not the payload.
/// The dream's log-retention pass prunes it (<see cref="IPrunableLog"/>, #880): lines older than
/// <see cref="LogRetentionPolicy.MaxFileAge"/> go first, then the file is capped at
/// <see cref="LogRetentionPolicy.MaxLinesPerFile"/>. Pruning holds the same lock as appending, so
/// it never loses a line written while it runs.
/// </summary>
internal sealed class PendingActionAuditLog(string path, ILogger? logger = null, TimeProvider? time = null) : IPrunableLog
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ILogger _logger = logger ?? NullLogger.Instance;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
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

    /// <inheritdoc />
    public async Task<int> PruneAsync(LogRetentionPolicy policy, CancellationToken ct = default)
    {
        if (policy.MaxFileAge <= TimeSpan.Zero && policy.MaxLinesPerFile <= 0)
            return 0;

        await _lock.WaitAsync(ct);
        try
        {
            if (!File.Exists(path)) return 0;

            var removed = 0;
            if (policy.MaxFileAge > TimeSpan.Zero)
                removed += await DropOlderThanAsync(_time.GetUtcNow() - policy.MaxFileAge, ct);
            removed += await JsonlLogRetention.TrimToLastLinesAsync(path, policy.MaxLinesPerFile, _logger, ct);
            return removed;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not prune the pending-action audit {Path}", path);
            return 0;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Rewrites the file without lines dated before <paramref name="cutoff"/>. Lines that can't be dated stay.</summary>
    private async Task<int> DropOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct)
    {
        var lines = (await File.ReadAllLinesAsync(path, ct)).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        var keep = lines.Where(l => !(DateOf(l) < cutoff)).ToList();
        var removed = lines.Count - keep.Count;
        if (removed == 0) return 0;

        // Blank lines go with the rewrite but aren't counted: they were never entries.
        var temp = path + ".tmp";
        await File.WriteAllLinesAsync(temp, keep, ct);
        File.Move(temp, path, overwrite: true);
        _logger.LogInformation("Pending-action audit: dropped {Removed} line(s) older than {Cutoff:u} from {Path}", removed, cutoff, path);
        return removed;
    }

    private static DateTimeOffset? DateOf(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("at", out var at)
                   && at.TryGetDateTimeOffset(out var value)
                ? value
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
