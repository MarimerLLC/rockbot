using System.ClientModel;
using Microsoft.Extensions.AI;
using MiniRockBot.Kernel;
using OpenAI;
using RockBot.Llm.Anthropic;

namespace MiniRockBot.Host;

/// <summary>
/// One model alias in the <c>Models</c> configuration section. No endpoint and no key: every model
/// call goes through the bridge, which holds the provider keys (the agent holds none).
/// </summary>
public sealed class ModelSettings
{
    /// <summary><c>Anthropic</c> (native, with prompt caching) or <c>OpenAICompatible</c>; the bridge's alias must match.</summary>
    public string Provider { get; set; } = "Anthropic";

    public string ModelId { get; set; } = "";

    public int ContextWindowTokens { get; set; } = 200_000;

    /// <summary>USD per million input tokens, for the daily spend cap. Unset means the model is free.</summary>
    public double? InputPricePerMillion { get; set; }

    public double? OutputPricePerMillion { get; set; }

    public double? CachedInputPricePerMillion { get; set; }

    public double? CacheWritePricePerMillion { get; set; }
}

/// <summary>The bridge as the Host sees it: where it is and the token the Host presents.</summary>
public sealed class BridgeSettings
{
    public string? Url { get; set; }

    public string? Token { get; set; }
}

/// <summary>Builds the model catalog from configuration, each alias reached through the bridge.</summary>
public static class ModelConfiguration
{
    public static ModelCatalog Build(IConfiguration configuration, ILogger logger)
    {
        var bridge = configuration.GetSection("Bridge").Get<BridgeSettings>() ?? new BridgeSettings();
        if (string.IsNullOrWhiteSpace(bridge.Url) || string.IsNullOrWhiteSpace(bridge.Token))
        {
            logger.LogWarning("Bridge:Url or Bridge:Token is not set, so no model is available");
            return new ModelCatalog([]);
        }

        var entries = new List<ModelEntry>();
        foreach (var section in configuration.GetSection("Models").GetChildren())
        {
            var settings = section.Get<ModelSettings>() ?? new ModelSettings();
            var endpoint = $"{bridge.Url.TrimEnd('/')}/llm/{Uri.EscapeDataString(section.Key)}";
            var client = TryCreateClient(section.Key, settings, endpoint, bridge.Token, logger);
            if (client is not null)
            {
                var price = settings.InputPricePerMillion is { } input
                    ? new ModelPrice(input, settings.OutputPricePerMillion ?? 0, settings.CachedInputPricePerMillion, settings.CacheWritePricePerMillion)
                    : null;
                entries.Add(new ModelEntry(section.Key, client, settings.ContextWindowTokens, price));
            }
        }
        return new ModelCatalog(entries);
    }

    /// <summary>A client for one alias; the bridge token goes where the provider key would.</summary>
    private static IChatClient? TryCreateClient(string alias, ModelSettings settings, string endpoint, string token, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(settings.ModelId))
        {
            logger.LogWarning("Model '{Alias}' has no ModelId; it is not available", alias);
            return null;
        }

        switch (settings.Provider)
        {
            case "Anthropic":
                return AnthropicChatClientFactory.Create(
                    token, settings.ModelId, endpoint, reasoningEffort: null, new AnthropicProviderOptions());

            case "OpenAICompatible":
                return new OpenAIClient(new ApiKeyCredential(token), new OpenAIClientOptions { Endpoint = new Uri(endpoint) })
                    .GetChatClient(settings.ModelId).AsIChatClient();

            default:
                logger.LogWarning("Model '{Alias}' has an unknown provider '{Provider}'; it is not available", alias, settings.Provider);
                return null;
        }
    }
}
