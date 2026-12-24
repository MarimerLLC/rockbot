using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using RockBot.Kernel;
using OpenAI;
using RockBot.Llm.Anthropic;

namespace RockBot.Host;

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

    /// <summary>
    /// Can the model be shown an image? Unset means the provider's default: yes on Anthropic, no
    /// on an OpenAI-compatible endpoint, which may be a local model that takes text only.
    /// </summary>
    public bool? Images { get; set; }

    /// <summary>Can the model be shown a PDF? Unset means the provider's default, as <see cref="Images"/> does.</summary>
    public bool? Pdfs { get; set; }

    /// <summary>
    /// Aliases to try, in order, when this model fails a call (unavailable, rate limited, out of
    /// quota, refused). Each is an alias of its own here and in the bridge; its own fallbacks are not followed.
    /// </summary>
    public List<string> Fallbacks { get; set; } = [];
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
                entries.Add(new ModelEntry(section.Key, client, settings.ContextWindowTokens, price,
                    Inputs(settings.Provider, settings), settings.Fallbacks, settings.ModelId));
            }
        }

        // A fallback that names no configured model is dropped here, not found missing at the worst moment.
        var aliases = entries.Select(e => e.Alias).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var shared = entries.GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).SelectMany(g => g).ToHashSet();
        for (var i = 0; i < entries.Count; i++)
        {
            // Two aliases on one model need telling apart.
            if (shared.Contains(entries[i]))
                entries[i] = entries[i] with { ModelId = $"{entries[i].ModelId} ({entries[i].Alias})" };
            var fallbacks = entries[i].Fallbacks ?? [];
            foreach (var unknown in fallbacks.Where(f => !aliases.Contains(f) || f.Equals(entries[i].Alias, StringComparison.OrdinalIgnoreCase)))
                logger.LogWarning("Model '{Alias}' names fallback '{Fallback}', which is not another available model; it is ignored", entries[i].Alias, unknown);
            entries[i] = entries[i] with
            {
                Fallbacks = [.. fallbacks.Where(f => aliases.Contains(f) && !f.Equals(entries[i].Alias, StringComparison.OrdinalIgnoreCase))],
            };
        }
        return new ModelCatalog(entries);
    }

    /// <summary>What the model can look at: the setting when one is given, the provider's default otherwise.</summary>
    internal static ModelInputs Inputs(string provider, ModelSettings settings)
    {
        var inputs = ModelInputs.None;
        if (settings.Images ?? provider == "Anthropic")
            inputs |= ModelInputs.Images;
        if (settings.Pdfs ?? provider == "Anthropic")
            inputs |= ModelInputs.Pdfs;
        return inputs;
    }

    /// <summary>
    /// A client for one alias; the bridge token goes where the provider key would. The SDKs don't
    /// retry: the kernel does, and moves down the chain, which an SDK waiting out a 429 would defeat.
    /// </summary>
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
                    token, settings.ModelId, endpoint, reasoningEffort: null, new AnthropicProviderOptions(),
                    sdkRetries: false, httpClient: ProviderErrorHandler.CreateClient());

            case "OpenAICompatible":
                // Its tool messages carry text only; a file for the model to look at goes beside them.
                return new ToolResultMediaChatClient(
                    new OpenAIClient(new ApiKeyCredential(token), new OpenAIClientOptions
                    {
                        Endpoint = new Uri(endpoint),
                        RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
                        Transport = new HttpClientPipelineTransport(ProviderErrorHandler.CreateClient()),
                    })
                        .GetChatClient(settings.ModelId).AsIChatClient());

            default:
                logger.LogWarning("Model '{Alias}' has an unknown provider '{Provider}'; it is not available", alias, settings.Provider);
                return null;
        }
    }
}
