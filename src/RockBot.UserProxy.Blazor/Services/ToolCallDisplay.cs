namespace RockBot.UserProxy.Blazor.Services;

/// <summary>
/// How an activity log's tool-call card words a batch tool's nested calls (#933). Kept out of the
/// component so the rules are testable without rendering it.
/// </summary>
public static class ToolCallDisplay
{
    /// <summary>A nested-call line the agent marked as failed: <c>tool FAILED (…)</c>.</summary>
    public static bool IsFailedLine(string line) => line.Contains(" FAILED", StringComparison.Ordinal);

    /// <summary>
    /// The nested calls' count for the card's heading: "7", "7, 6 failed", or "50+" when the agent
    /// sent only some of them. The closing "… and N more" line is not a call.
    /// </summary>
    public static string NestedSummary(IReadOnlyList<string> lines)
    {
        var calls = lines.Where(l => !l.StartsWith('…')).ToList();
        var failed = calls.Count(IsFailedLine);
        var more = lines.Count > calls.Count ? "+" : "";
        return failed > 0 ? $"{calls.Count}{more}, {failed} failed" : $"{calls.Count}{more}";
    }
}
