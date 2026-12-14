using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using RockBot.Host;
using RockBot.Tools;
using RockBot.Tools.Mcp;

namespace RockBot.Agent.McpBridge;

/// <summary>
/// Automatic watches (<see cref="McpBridgeServerConfig.AutoWatch"/>): after a call to one of a
/// rule's tools succeeds, the calling session watches the resource the rule names. On 2026-12-14 a
/// scheduler poll the agent had just changed reached "everyone responded" and nobody heard: the
/// model never called <c>mcp_watch_resource</c>, though the scheduler offered it.
/// </summary>
public sealed partial class McpBridgeService
{
    [GeneratedRegex(@"\{([A-Za-z0-9_]+)\}")]
    private static partial Regex AutoWatchPlaceholder();

    /// <summary>Sets the watches the operator's rules call for after a successful call. Never delays the call.</summary>
    private void AutoWatchAfterCall(InvocationState state, ToolInvokeResponse response)
    {
        var session = state.Request.SessionId;
        if (!McpTaskContext.IsBackgroundCapableSession(session))
            return;

        // A call through an aggregator counts on the configured server it reached (#856).
        var (serverName, toolName, config) = (state.Server.Name, state.Request.ToolName, state.Server.Config);
        if (RoutedCallOf(serverName, toolName, state.Arguments) is { } routed)
        {
            if (!_connections.TryGet(routed.Server, out var reached))
                return;
            (serverName, toolName, config) = (reached.Name, routed.Tool, reached.Config);
        }

        foreach (var rule in config.AutoWatch ?? [])
        {
            if (!rule.Tools.Contains(toolName, StringComparer.Ordinal)
                || FillAutoWatchUri(rule.Uri, response, state.Arguments) is not { } uri
                || FindWatch(session!, serverName, uri) is not null)
            {
                continue;
            }

            var request = new McpWatchResourceRequest
            {
                ServerName = serverName,
                Uri = uri,
                SessionId = session,
                RunOrigin = state.TaskRunOrigin,
                UserAskedFor = state.TaskUserAskedFor,
            };
            _ = Task.Run(async () =>
            {
                try
                {
                    var result = await WatchResourceAsync(request, _lifetime.Token);
                    if (result.Error is { } error)
                        _logger.LogWarning("Automatic watch on {Server} {Uri} after {Tool} not set: {Error}", serverName, uri, toolName, error);
                    else
                        _logger.LogInformation("Automatic watch {WatchId} on {Server} {Uri} after {Tool} for session {Session}",
                            result.WatchId, serverName, uri, toolName, session);
                }
                catch (Exception ex) when (!_lifetime.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Automatic watch on {Server} {Uri} after {Tool} failed", serverName, uri, toolName);
                }
            });
        }
    }

    /// <summary>The rule's URI with every placeholder filled, or null when one can't be.</summary>
    internal static string? FillAutoWatchUri(string? template, ToolInvokeResponse response, IReadOnlyDictionary<string, object?> arguments)
    {
        if (string.IsNullOrWhiteSpace(template))
            return null;

        var sources = new List<JsonElement>();
        if (response.StructuredContent is { } structured)
            sources.Add(structured);
        if (ParseJson(response.Content) is { } text)
            sources.Add(text);
        foreach (var block in response.ContentBlocks ?? [])
            if (ParseJson(block.Text) is { } blockText)
                sources.Add(blockText);
        sources.Add(JsonSerializer.SerializeToElement(arguments));

        var missing = false;
        var uri = AutoWatchPlaceholder().Replace(template, m =>
        {
            var value = sources.Select(s => FindJsonValue(s, m.Groups[1].Value)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
            missing |= value is null;
            return value is null ? "" : Uri.EscapeDataString(value.Trim());
        });
        return missing ? null : uri;
    }

    private static JsonElement? ParseJson(string? text)
    {
        var trimmed = text?.TrimStart();
        if (string.IsNullOrEmpty(trimmed) || trimmed[0] is not ('{' or '['))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The first string or number property of that name, depth first.</summary>
    private static string? FindJsonValue(JsonElement element, string name)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in element.EnumerateObject())
                    if (p.NameEquals(name) && p.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                        return p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText();
                foreach (var p in element.EnumerateObject())
                    if (FindJsonValue(p.Value, name) is { } nested)
                        return nested;
                return null;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    if (FindJsonValue(item, name) is { } inItem)
                        return inItem;
                return null;
            default:
                return null;
        }
    }
}
