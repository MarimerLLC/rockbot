using System.Text.Json;
using System.Text.RegularExpressions;
using RockBot.Bridge.Mcp;

namespace RockBot.Bridge.Operations;

/// <summary>
/// Watches the user configured on a server (<see cref="McpAutoWatch"/>): after a call to one of a
/// rule's tools succeeds, the calling session watches the resource it names. Added on evidence: on
/// 2026-12-14 a real scheduler poll reached "everyone responded" and no agent heard, because the
/// model never set the watch (parity item 9 passed only on the test server).
/// </summary>
internal sealed partial class TaskOperations
{
    [GeneratedRegex(@"\{([A-Za-z0-9_]+)\}")]
    private static partial Regex Placeholder();

    /// <summary>Sets the server's automatic watches that a finished call calls for. Never delays or fails the call.</summary>
    public void AutoWatch(string server, string tool, IReadOnlyDictionary<string, object?> arguments, McpCallResponse response, string? session, string? run)
    {
        // A call still running in the background (Operation) ends later, and is looked at then.
        if (response.IsError || response.Operation is not null || string.IsNullOrWhiteSpace(session))
            return;
        foreach (var rule in SettingsOf(server)?.AutoWatch ?? [])
        {
            if (!rule.Tools.Contains(tool, StringComparer.Ordinal) || Fill(rule.Uri, arguments, response) is not { } uri)
                continue;
            if (_watches.Values.Any(w => w.Op.Session == session && Same(w.Op.Server, server) && w.Spec.Uri == uri))
                continue;
            _ = Task.Run(async () =>
            {
                try
                {
                    var result = await WatchAsync(new WatchRequest(session, run, "set", server, uri, rule.Purpose, rule.Instructions, "user", null,
                        rule.Condition, rule.MinConfidence, rule.MaxSkips),
                        lifetime.ApplicationStopping);
                    if (result is IStatusCodeHttpResult { StatusCode: >= 400 } failed)
                        logger.LogWarning("Automatic watch on {Server} {Uri} after {Tool} not set (HTTP {Status})", server, uri, tool, failed.StatusCode);
                    else
                        logger.LogInformation("Automatic watch on {Server} {Uri} after {Tool} for session {Session}", server, uri, tool, session);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Automatic watch on {Server} {Uri} after {Tool} failed", server, uri, tool);
                }
            });
        }
    }

    /// <summary>The rule's URI with every placeholder filled, or null when one can't be.</summary>
    internal static string? Fill(string? template, IReadOnlyDictionary<string, object?> arguments, McpCallResponse response)
    {
        if (string.IsNullOrWhiteSpace(template))
            return null;
        var missing = false;
        var uri = Placeholder().Replace(template, m =>
        {
            var name = m.Groups[1].Value;
            var value = response.Content.Where(c => c.Type == "text").Select(c => FromJson(c.Text, name)).FirstOrDefault(v => v is not null)
                ?? (arguments.TryGetValue(name, out var given) && given is not null ? Approvals.ApprovalGate.ArgumentText(given) : null);
            missing |= string.IsNullOrWhiteSpace(value);
            return missing ? "" : Uri.EscapeDataString(value!.Trim());
        });
        return missing ? null : uri;
    }

    private static string? FromJson(string? text, string name)
    {
        var trimmed = text?.TrimStart();
        if (string.IsNullOrEmpty(trimmed) || trimmed[0] is not ('{' or '['))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            return Find(doc.RootElement, name);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The first string or number property of that name, depth first.</summary>
    private static string? Find(JsonElement element, string name)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in element.EnumerateObject())
                    if (p.NameEquals(name) && p.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                        return p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText();
                foreach (var p in element.EnumerateObject())
                    if (Find(p.Value, name) is { } nested)
                        return nested;
                return null;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    if (Find(item, name) is { } inItem)
                        return inItem;
                return null;
            default:
                return null;
        }
    }
}
