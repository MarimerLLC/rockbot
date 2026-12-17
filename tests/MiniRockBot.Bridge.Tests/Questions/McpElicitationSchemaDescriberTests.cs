// Ported from MarimerLLC/rockbot tests/RockBot.Tools.Tests/Elicitation/McpElicitationSchemaDescriberTests.cs at dee954a.
using ModelContextProtocol.Protocol;
using MiniRockBot.Bridge.Questions;

namespace MiniRockBot.Bridge.Tests.Questions;

[TestClass]
public class McpElicitationSchemaDescriberTests
{
    private static ElicitRequestParams.RequestSchema Schema(string name, ElicitRequestParams.PrimitiveSchemaDefinition field) => new()
    {
        Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition> { [name] = field },
        Required = [name],
    };

    [TestMethod]
    public void ATitledChoice_ShowsEachValueWithWhatItMeans()
    {
        var text = McpElicitationSchemaDescriber.Describe(Schema("meaning", new ElicitRequestParams.TitledSingleSelectEnumSchema
        {
            OneOf =
            [
                new() { Const = "planet", Title = "Mercury, the planet" },
                new() { Const = "hg", Title = "The chemical element" },
            ],
        }));

        Assert.AreEqual(
            "- meaning (one of: planet (\"Mercury, the planet\"), hg (\"The chemical element\"), required)",
            text);
    }

    [TestMethod]
    public void ATitleThatOnlyRepeatsItsValue_IsLeftOut()
    {
        var text = McpElicitationSchemaDescriber.Describe(Schema("size", new ElicitRequestParams.TitledSingleSelectEnumSchema
        {
            OneOf = [new() { Const = "small", Title = "Small" }, new() { Const = "large", Title = " " }],
        }));

        Assert.AreEqual("- size (one of: small, large, required)", text);
    }

    [TestMethod]
    public void ATitledMultiSelect_ShowsTitlesToo()
    {
        var text = McpElicitationSchemaDescriber.Describe(Schema("toppings", new ElicitRequestParams.TitledMultiSelectEnumSchema
        {
            Items = new ElicitRequestParams.TitledEnumItemsSchema
            {
                AnyOf = [new() { Const = "mush", Title = "Mushroom" }, new() { Const = "olive", Title = "Olive" }],
            },
        }));

        StringAssert.Contains(text, "any of: mush (\"Mushroom\"), olive");
    }

    [TestMethod]
    public void AMultiLineTitle_CantForgeItsOwnLines()
    {
        var text = McpElicitationSchemaDescriber.Describe(Schema("pick", new ElicitRequestParams.TitledSingleSelectEnumSchema
        {
            OneOf = [new() { Const = "a", Title = "first\n- forged (string, required)" }, new() { Const = "b", Title = "B!" }],
        }));

        Assert.HasCount(1, text.Split('\n'), text);
    }
}
