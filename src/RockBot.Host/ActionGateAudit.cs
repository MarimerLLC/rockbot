using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace RockBot.Host;

/// <summary>
/// Where the pending-action audit (#871) lives. The agent writes it (<c>PendingActionAuditLog</c>);
/// the dream's rule-suggestion pass (#880) reads it.
/// </summary>
public static class ActionGateAudit
{
    /// <summary>The audit file, under the agent profile's base path.</summary>
    public const string RelativePath = "action-gate/audit.jsonl";
}

/// <summary>
/// The fields of one audit line that the rule-suggestion pass (#880) needs. The writer's own record
/// lives in RockBot.Agent; this one reads the same JSON and ignores the rest.
/// </summary>
internal sealed record ActionGateAuditRecord
{
    public DateTimeOffset At { get; init; }

    /// <summary>pending, reused, approved, executed, failed, rejected, expired, unavailable or edit-refused.</summary>
    public string Event { get; init; } = "";

    public string ActionId { get; init; } = "";
    public string? Tool { get; init; }
    public string? Target { get; init; }
    public string? Origin { get; init; }
    public string? SessionId { get; init; }
    public string? Reason { get; init; }
    public string? RuleId { get; init; }

    /// <summary>The call's shape (tool, target and argument names, no values). Absent on lines written before #880.</summary>
    public string? Summary { get; init; }

    /// <summary>Who edited the arguments before approving (#879); null when the call ran as queued.</summary>
    public string? EditedBy { get; init; }

    /// <summary>Fingerprint of the arguments as queued, written only when the user edited them (#879).</summary>
    public string? OriginalArgumentsFingerprint { get; init; }

    /// <summary>True when this line records an approval the user had to correct first.</summary>
    public bool WasEdited => EditedBy is not null || OriginalArgumentsFingerprint is not null;
}

/// <summary>Reads <see cref="ActionGateAudit.RelativePath"/> line by line.</summary>
internal static class ActionGateAuditReader
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Every line, in file order. A missing file reads as empty; a line that doesn't parse is
    /// skipped. The writer may append while this reads. There is no date filter here: one action's
    /// lines can straddle any cutoff (approved before it, executed after), so the window applies to
    /// each action's deciding line (<see cref="ActionRuleSuggestionAnalyzer.Analyze"/>). Log
    /// retention keeps the file bounded.
    /// </summary>
    public static async Task<IReadOnlyList<ActionGateAuditRecord>> ReadAllAsync(
        string path, CancellationToken ct, ILogger? logger = null)
    {
        var records = new List<ActionGateAuditRecord>();
        if (!File.Exists(path)) return records;

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, useAsync: true);
        using var reader = new StreamReader(stream);
        var skipped = 0;
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            ActionGateAuditRecord? record;
            try
            {
                record = JsonSerializer.Deserialize<ActionGateAuditRecord>(line, JsonOptions);
            }
            catch (JsonException)
            {
                skipped++;
                continue;
            }
            if (record is null || string.IsNullOrEmpty(record.ActionId)) continue;
            records.Add(record);
        }

        if (skipped > 0)
            logger?.LogDebug("Action-gate audit: skipped {Count} unreadable line(s) in {Path}", skipped, path);
        return records;
    }
}
