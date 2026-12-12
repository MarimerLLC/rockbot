using System.Security.Cryptography;
using System.Text;

namespace MiniRockBot.Bridge;

/// <summary>The bridge's settings, bound from the <c>Bridge</c> configuration section.</summary>
public sealed class BridgeOptions
{
    /// <summary>The token the Host presents. Required.</summary>
    public string? HostToken { get; set; }

    /// <summary>Model providers by alias: the real keys, which no other container holds.</summary>
    public Dictionary<string, UpstreamModel> Models { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>MCP servers by name. Edited by the user only; the model can see them but never change them.</summary>
    public Dictionary<string, McpServerSettings> Servers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How often servers that are not connected are tried again.</summary>
    public int ReconnectSweepSeconds { get; set; } = 60;

    /// <summary>How often a connected server's tool list is checked, for servers that cannot say it changed.</summary>
    public int SurfaceRefreshMinutes { get; set; } = 5;

    /// <summary>Most one connect attempt (initialize and the first tools/list) may take.</summary>
    public int ConnectTimeoutSeconds { get; set; } = 30;
}

/// <summary>Where one model alias's calls go, and with which key.</summary>
public sealed class UpstreamModel
{
    /// <summary><c>Anthropic</c> or <c>OpenAICompatible</c>.</summary>
    public string Provider { get; set; } = "Anthropic";

    /// <summary>Base URL. Default for Anthropic: <c>https://api.anthropic.com</c>. Required for <c>OpenAICompatible</c>.</summary>
    public string? Endpoint { get; set; }

    /// <summary>The provider key. Optional for a local OpenAI-compatible server.</summary>
    public string? ApiKey { get; set; }
}

/// <summary>One MCP server the bridge connects to.</summary>
public sealed class McpServerSettings
{
    /// <summary>The server's HTTP endpoint. Required.</summary>
    public string? Url { get; set; }

    /// <summary><c>auto</c> (default), <c>sse</c> or <c>streamable-http</c>.</summary>
    public string? TransportMode { get; set; }

    /// <summary>Headers sent with every request, such as an API key. Kept in user-secrets or the environment.</summary>
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>When not empty, only these tools are offered.</summary>
    public List<string> AllowedTools { get; set; } = [];

    /// <summary>Tools never offered, even when allowed.</summary>
    public List<string> DeniedTools { get; set; } = [];

    /// <summary>Seconds the bridge waits for one call.</summary>
    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// What the connection itself depends on: endpoint, transport and headers (the credentials). A
    /// connection made under another identity must not serve under this one.
    /// </summary>
    internal string Identity() => Hash(
        $"{Url}\u001f{TransportMode?.ToLowerInvariant()}\u001f" +
        string.Join('\u001e', Headers.OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase)
            .Select(h => $"{h.Key.ToLowerInvariant()}\u001f{h.Value}")));

    /// <summary>Everything in the settings; a change means the server is connected again.</summary>
    internal string Signature() => Hash(
        $"{Identity()}\u001d{string.Join('\u001e', AllowedTools.Order(StringComparer.Ordinal))}" +
        $"\u001d{string.Join('\u001e', DeniedTools.Order(StringComparer.Ordinal))}\u001d{TimeoutSeconds}");

    /// <summary>Whether the tool may be offered and called under these settings.</summary>
    internal bool Offers(string tool) =>
        (AllowedTools.Count == 0 || AllowedTools.Contains(tool, StringComparer.Ordinal))
        && !DeniedTools.Contains(tool, StringComparer.Ordinal);

    /// <summary>Why these settings cannot be used, or null.</summary>
    internal string? Problem() =>
        string.IsNullOrWhiteSpace(Url) ? "it has no Url"
        : !Uri.TryCreate(Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ? "its Url is not an http or https URL"
        : null;

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
