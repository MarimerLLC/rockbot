using Microsoft.Extensions.AI;

namespace MiniRockBot.Kernel;

/// <summary>A configured model: an alias the user, a schedule or the model itself can name.</summary>
public sealed record ModelEntry(string Alias, IChatClient Client, int ContextWindowTokens);

/// <summary>The models this kernel can use, by alias.</summary>
public interface IModelCatalog
{
    /// <summary>Returns the model for <paramref name="alias"/>, or null when none is configured.</summary>
    ModelEntry? Find(string alias);

    IReadOnlyCollection<string> Aliases { get; }
}

/// <summary>A fixed catalog, built once from configuration (or by tests).</summary>
public sealed class ModelCatalog(IEnumerable<ModelEntry> entries) : IModelCatalog
{
    private readonly Dictionary<string, ModelEntry> _entries =
        entries.ToDictionary(e => e.Alias, StringComparer.OrdinalIgnoreCase);

    public ModelEntry? Find(string alias) => _entries.GetValueOrDefault(alias);

    public IReadOnlyCollection<string> Aliases => _entries.Keys;
}
