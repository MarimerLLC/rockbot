namespace RockBot.UserProxy.Blazor.Services;

/// <summary>
/// How an activity log's tool-call card words a batch tool's nested calls (#933). Kept out of the
/// component so the rules are testable without rendering it.
/// </summary>
public static class ToolCallDisplay
{
    /// <summary>
    /// A nested-call line the agent marked as failed. Lines read <c>{tool} {ok|FAILED} ({where})</c>,
    /// so the outcome is the second word; text in the <c>(where)</c> part, such as a step id, doesn't count.
    /// </summary>
    public static bool IsFailedLine(string line)
    {
        var parts = line.Split(' ', 3);
        return parts.Length >= 2 && parts[1] == "FAILED";
    }

    /// <summary>
    /// The nested calls' count for the card's heading: "7", "7, 6 failed". Taken from the call's
    /// totals when the agent sent them, since the lines may cover only some of the calls; otherwise
    /// counted from the lines, where the closing "… and N more" line is not a call.
    /// </summary>
    public static string NestedSummary(ToolCallInfo call)
    {
        var lines = call.NestedCalls ?? [];
        var calls = lines.Where(l => !l.StartsWith('…')).ToList();
        var total = call.NestedCallCount ?? calls.Count;
        var failed = call.NestedFailedCount ?? calls.Count(IsFailedLine);
        var more = call.NestedCallCount is null && lines.Count > calls.Count ? "+" : "";
        return failed > 0 ? $"{total}{more}, {failed} failed" : $"{total}{more}";
    }
}
