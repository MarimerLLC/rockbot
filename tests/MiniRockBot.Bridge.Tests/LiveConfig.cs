using Microsoft.Extensions.Configuration;

namespace MiniRockBot.Bridge.Tests;

/// <summary>Configuration a test can change while the bridge runs, as an edited settings file would.</summary>
internal sealed class LiveConfig : ConfigurationProvider, IConfigurationSource
{
    public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

    public void RemovePrefix(string prefix)
    {
        foreach (var key in Data.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
            Data.Remove(key);
    }

    public void Reload() => OnReload();
}