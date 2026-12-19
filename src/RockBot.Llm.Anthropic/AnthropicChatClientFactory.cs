// Ported from MarimerLLC/rockbot src/RockBot.Llm.Anthropic/AnthropicChatClientFactory.cs at ff6c5cc.
using Anthropic;
using Anthropic.Core;
using Anthropic.Models.Messages;
using Microsoft.Extensions.AI;

namespace RockBot.Llm.Anthropic;

/// <summary>
/// Builds an <see cref="IChatClient"/> that talks to the Claude API through the official
/// Anthropic SDK rather than its OpenAI compatibility endpoint, which cannot carry
/// <c>cache_control</c> and so never caches.
/// </summary>
public static class AnthropicChatClientFactory
{
    /// <param name="apiKey">Claude API key.</param>
    /// <param name="modelId">Claude model id, e.g. <c>claude-sonnet-5-5</c>.</param>
    /// <param name="endpoint">
    /// Optional base URL. A trailing <c>/v1</c> (the compatibility endpoint's form) is removed,
    /// since the SDK adds it.
    /// </param>
    /// <param name="reasoningEffort">
    /// Tier reasoning effort (<c>minimal</c>, <c>low</c>, <c>medium</c>, <c>high</c>,
    /// <c>xhigh</c>, <c>max</c>); null leaves the model's default. Use
    /// <see cref="TryParseEffort"/> first to report an unusable value.
    /// </param>
    /// <param name="options">Provider-wide settings.</param>
    /// <param name="sdkRetries">
    /// False inside a fallback chain, so a 429 reaches <c>FallbackChatClient</c> at once instead
    /// of being waited out by the SDK.
    /// </param>
    /// <param name="timeout">Per-HTTP-call timeout; null keeps the SDK's 10 minutes.</param>
    /// <param name="httpClient">Replaces the SDK's own HTTP client, to put a handler in front; null keeps it.</param>
    public static IChatClient Create(
        string apiKey,
        string modelId,
        string? endpoint,
        string? reasoningEffort,
        AnthropicProviderOptions options,
        bool sdkRetries = true,
        TimeSpan? timeout = null,
        HttpClient? httpClient = null) =>
        CreateCore(apiKey, modelId, endpoint, reasoningEffort, options, sdkRetries, timeout, httpClient);

    private static IChatClient CreateCore(
        string apiKey,
        string modelId,
        string? endpoint,
        string? reasoningEffort,
        AnthropicProviderOptions options,
        bool sdkRetries,
        TimeSpan? timeout,
        HttpClient? httpClient)
    {
        var baseUrl = NormaliseEndpoint(endpoint);
        var clientOptions = new ClientOptions
        {
            MaxRetries = sdkRetries ? null : 0,
            Timeout = timeout,
        };
        // The Claude API takes the key as x-api-key (ApiKey). A gateway that speaks the
        // Messages API with its own keys wants Authorization: Bearer (AuthToken) instead.
        if (UsesBearerAuth(baseUrl))
            clientOptions.AuthToken = apiKey;
        else
            clientOptions.ApiKey = apiKey;
        if (httpClient is not null)
            clientOptions.HttpClient = httpClient;
        // Only when given: an explicit BaseUrl also overrides ANTHROPIC_BASE_URL.
        if (baseUrl is not null)
            clientOptions.BaseUrl = baseUrl;
        var client = new AnthropicClient(clientOptions);

        TryParseEffort(reasoningEffort, out var effort);

        return new AnthropicRequestShapingChatClient(
            client.AsIChatClient(modelId),
            modelId,
            options.DefaultMaxOutputTokens,
            options.PromptCaching ? new CacheControlEphemeral { Ttl = ParseTtl(options.CacheTtl) } : null,
            effort);
    }

    /// <summary>
    /// Maps a tier's <c>ReasoningEffort</c> onto Claude's effort levels. <c>minimal</c> becomes
    /// <c>low</c>, Claude's lowest. Returns false for a value Claude cannot express, including
    /// <c>none</c>: current models can't turn thinking off, and lower effort is the way to cut it.
    /// </summary>
    public static bool TryParseEffort(string? value, out ApiEnum<string, Effort>? effort)
    {
        effort = value?.Trim().ToLowerInvariant() switch
        {
            null or "" => null,
            "minimal" or "low" => Effort.Low,
            "medium" => Effort.Medium,
            "high" => Effort.High,
            "xhigh" => Effort.Xhigh,
            "max" => Effort.Max,
            _ => (ApiEnum<string, Effort>?)null,
        };
        return effort is not null || string.IsNullOrWhiteSpace(value);
    }

    internal static Ttl? ParseTtl(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "1h" => Ttl.Ttl1h,
        "5m" => Ttl.Ttl5m,
        _ => null, // the API's default, 5 minutes
    };

    /// <summary>
    /// Gateways whose Anthropic-compatible Messages API authenticates with
    /// <c>Authorization: Bearer</c>. OpenRouter (<c>https://openrouter.ai/api</c>) treats an
    /// <c>x-api-key</c> header as a direct Anthropic credential, so its own key must go as a
    /// bearer token. Everything else, including no endpoint (the Claude API), keeps
    /// <c>x-api-key</c>.
    /// </summary>
    private static readonly string[] BearerAuthHosts = ["openrouter.ai"];

    internal static bool UsesBearerAuth(string? baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
        && BearerAuthHosts.Any(h =>
            uri.Host.Equals(h, StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase));

    internal static string? NormaliseEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return null;
        var trimmed = endpoint.Trim().TrimEnd('/');
        return trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? trimmed[..^3] : trimmed;
    }
}
