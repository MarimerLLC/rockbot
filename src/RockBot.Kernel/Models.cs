using Microsoft.Extensions.AI;

namespace RockBot.Kernel;

/// <summary>What a model can be shown beside text. Text is always assumed.</summary>
[Flags]
public enum ModelInputs
{
    None = 0,
    Images = 1,
    Pdfs = 2,
}

/// <summary>
/// A configured model: an alias the user, a schedule or the model itself can name.
/// <see cref="Inputs"/> says what it can look at beyond text; a model that takes none is told so
/// rather than shown a file it cannot see. <see cref="Fallbacks"/> are the aliases tried, in order,
/// when this model fails a call; a fallback's own fallbacks are not followed.
/// </summary>
public sealed record ModelEntry(
    string Alias, IChatClient Client, int ContextWindowTokens, ModelPrice? Price = null, ModelInputs Inputs = ModelInputs.None,
    IReadOnlyList<string>? Fallbacks = null, string? ModelId = null)
{
    /// <summary>What people and models see: the provider's id for the model. The alias is only its key in the settings.</summary>
    public string Name => ModelId ?? Alias;
}

/// <summary>
/// USD per million tokens. Cache reads default to a tenth of the input price and cache writes to
/// 1.25 times it, Anthropic's rates; the result is an estimate for the spend cap, not a bill.
/// </summary>
public sealed record ModelPrice(double InputPerMillion, double OutputPerMillion, double? CachedInputPerMillion = null, double? CacheWritePerMillion = null)
{
    /// <summary>Key under which an adapter may report cache-write tokens in <see cref="UsageDetails.AdditionalCounts"/>.</summary>
    public const string CacheWriteKey = "CacheCreationInputTokens";

    /// <summary>
    /// Cost of one call. <paramref name="inputTokens"/> includes cached and cache-write tokens, as
    /// the Anthropic and OpenAI adapters report it.
    /// </summary>
    public double Cost(long inputTokens, long outputTokens, long cachedInputTokens, long cacheWriteTokens)
    {
        var uncached = Math.Max(0, inputTokens - cachedInputTokens - cacheWriteTokens);
        return (uncached * InputPerMillion
            + cachedInputTokens * (CachedInputPerMillion ?? InputPerMillion * 0.1)
            + cacheWriteTokens * (CacheWritePerMillion ?? InputPerMillion * 1.25)
            + outputTokens * OutputPerMillion) / 1_000_000;
    }
}

/// <summary>The models this kernel can use, by alias.</summary>
public interface IModelCatalog
{
    /// <summary>Returns the model with this alias or, failing that, this name; null when none is configured.</summary>
    ModelEntry? Find(string model);

    IReadOnlyCollection<string> Names { get; }

    /// <summary>The name to show for a stored alias; the alias itself when it is no longer configured.</summary>
    string NameOf(string alias) => Find(alias)?.Name ?? alias;
}

/// <summary>A fixed catalog, built once from configuration (or by tests).</summary>
public sealed class ModelCatalog(IEnumerable<ModelEntry> entries) : IModelCatalog
{
    private readonly Dictionary<string, ModelEntry> _entries =
        entries.ToDictionary(e => e.Alias, StringComparer.OrdinalIgnoreCase);

    public ModelEntry? Find(string model) =>
        _entries.GetValueOrDefault(model) ?? _entries.Values.FirstOrDefault(e => e.Name.Equals(model, StringComparison.OrdinalIgnoreCase));

    public IReadOnlyCollection<string> Names => [.. _entries.Values.Select(e => e.Name)];
}
