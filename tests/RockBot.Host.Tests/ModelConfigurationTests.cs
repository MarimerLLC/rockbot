using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace RockBot.Host.Tests;

[TestClass]
public sealed class ModelConfigurationTests
{
    [TestMethod]
    public void EveryAlias_GoesThroughTheBridge()
    {
        var catalog = ModelConfiguration.Build(Configuration(new()
        {
            ["Bridge:Url"] = "http://bridge:8080",
            ["Bridge:Token"] = "host-token",
            ["Models:strong:Provider"] = "Anthropic",
            ["Models:strong:ModelId"] = "claude-test",
            ["Models:local:Provider"] = "OpenAICompatible",
            ["Models:local:ModelId"] = "local-test",
        }), NullLogger.Instance);

        Assert.IsNotNull(catalog.Find("strong"));
        Assert.IsNotNull(catalog.Find("local"));
    }

    [TestMethod]
    public void ModelsShowTheirConfiguredName_AndAreFoundByItOrTheAlias()
    {
        var catalog = ModelConfiguration.Build(Configuration(new()
        {
            ["Bridge:Url"] = "http://bridge:8080",
            ["Bridge:Token"] = "host-token",
            ["Models:first:ModelId"] = "claude-test",
            ["Models:second:ModelId"] = "same-model",
            ["Models:third:ModelId"] = "same-model",
        }), NullLogger.Instance);

        CollectionAssert.AreEquivalent(new[] { "claude-test", "same-model (second)", "same-model (third)" }, catalog.Names.ToArray());
        Assert.AreEqual("first", catalog.Find("Claude-Test")!.Alias);
        Assert.AreEqual("third", catalog.Find("same-model (third)")!.Alias);
        Assert.AreEqual("claude-test", ((RockBot.Kernel.IModelCatalog)catalog).NameOf("first"));
        Assert.AreEqual("gone", ((RockBot.Kernel.IModelCatalog)catalog).NameOf("gone"));
    }

    [TestMethod]
    public void WithoutTheBridge_NoModelIsAvailable()
    {
        var catalog = ModelConfiguration.Build(Configuration(new()
        {
            ["Models:strong:Provider"] = "Anthropic",
            ["Models:strong:ModelId"] = "claude-test",
        }), NullLogger.Instance);

        Assert.IsNull(catalog.Find("strong"));
    }

    [TestMethod]
    public void TheHostsSettings_HaveNoPlaceForAKey()
    {
        // The agent holds no credentials: model keys live only in the bridge's configuration.
        var names = typeof(ModelSettings).GetProperties().Select(p => p.Name).ToList();

        Assert.DoesNotContain("ApiKey", names);
        Assert.DoesNotContain("Endpoint", names);
    }

    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();
}
