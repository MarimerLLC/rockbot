namespace MiniRockBot.Bridge;

/// <summary>The bridge's settings, bound from the <c>Bridge</c> configuration section.</summary>
public sealed class BridgeOptions
{
    /// <summary>The token the Host presents. Required.</summary>
    public string? HostToken { get; set; }

    /// <summary>Model providers by alias: the real keys, which no other container holds.</summary>
    public Dictionary<string, UpstreamModel> Models { get; set; } = new(StringComparer.OrdinalIgnoreCase);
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
