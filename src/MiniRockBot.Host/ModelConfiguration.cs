using System.ClientModel;
using Microsoft.Extensions.AI;
using MiniRockBot.Kernel;
using OpenAI;
using RockBot.Llm.Anthropic;

namespace MiniRockBot.Host;

/// <summary>One model alias in the <c>Models</c> configuration section.</summary>
public sealed class ModelSettings
{
    /// <summary><c>Anthropic</c> (native, with prompt caching) or <c>OpenAICompatible</c>.</summary>
    public string Provider { get; set; } = "Anthropic";

    public string ModelId { get; set; } = "";

    /// <summary>Base URL. Required for <c>OpenAICompatible</c>; optional for Anthropic.</summary>
    public string? Endpoint { get; set; }

    /// <summary>From user-secrets or the environment, never from appsettings.json.</summary>
    public string? ApiKey { get; set; }

    public int ContextWindowTokens { get; set; } = 200_000;

    /// <summary>USD per million input tokens, for the daily spend cap. Unset means the model is free.</summary>
    public double? InputPricePerMillion { get; set; }

    public double? OutputPricePerMillion { get; set; }

    public double? CachedInputPricePerMillion { get; set; }

    public double? CacheWritePricePerMillion { get; set; }
}

/// <summary>Builds the model catalog from configuration.</summary>
public static class ModelConfiguration
{
    public static ModelCatalog Build(IConfiguration configuration, ILogger logger)
    {
        var entries = new List<ModelEntry>();
        foreach (var section in configuration.GetSection("Models").GetChildren())
        {
            var settings = section.Get<ModelSettings>() ?? new ModelSettings();
            var client = TryCreateClient(section.Key, settings, logger);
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

    private static IChatClient? TryCreateClient(string alias, ModelSettings settings, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(settings.ModelId))
        {
            logger.LogWarning("Model '{Alias}' has no ModelId; it is not available", alias);
            return null;
        }

        switch (settings.Provider)
        {
            case "Anthropic" when !string.IsNullOrWhiteSpace(settings.ApiKey):
                return AnthropicChatClientFactory.Create(
                    settings.ApiKey, settings.ModelId, settings.Endpoint, reasoningEffort: null, new AnthropicProviderOptions());

            case "OpenAICompatible" when !string.IsNullOrWhiteSpace(settings.Endpoint):
                var openAi = new OpenAIClient(
                    new ApiKeyCredential(string.IsNullOrWhiteSpace(settings.ApiKey) ? "none" : settings.ApiKey),
                    new OpenAIClientOptions { Endpoint = new Uri(settings.Endpoint) });
                return openAi.GetChatClient(settings.ModelId).AsIChatClient();

            default:
                logger.LogWarning(
                    "Model '{Alias}' ({Provider}) is missing its {Setting}; it is not available",
                    alias, settings.Provider, settings.Provider == "OpenAICompatible" ? "Endpoint" : "ApiKey");
                return null;
        }
    }
}
