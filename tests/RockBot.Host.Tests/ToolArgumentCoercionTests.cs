using System.Text.Json;

namespace RockBot.Host.Tests;

/// <summary>A string sent for a typed parameter gets the schema's type before the tool binds it.</summary>
[TestClass]
public class ToolArgumentCoercionTests
{
    private static readonly JsonElement Schema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "id": { "type": "string" },
            "replace_all": { "type": "boolean" },
            "count": { "type": "integer" },
            "ratio": { "type": "number" },
            "tags": { "type": "array", "items": { "type": "string" } },
            "filter": { "type": "object" },
            "maybe": { "type": ["boolean", "null"] },
            "either": { "anyOf": [ { "type": "integer" }, { "type": "null" } ] },
            "free": { "type": ["string", "boolean"] }
          }
        }
        """).RootElement;

    private static Dictionary<string, object?> Args(params (string Key, object? Value)[] pairs) =>
        pairs.ToDictionary(p => p.Key, p => p.Value);

    [TestMethod]
    public void StringsForTypedParameters_GetTheSchemasTypes()
    {
        var args = Args(("replace_all", "false"), ("count", " 5 "), ("ratio", "0.25"),
            ("tags", """["a","b"]"""), ("filter", """{"x":1}"""), ("maybe", "TRUE"), ("either", "7"));

        var changed = ToolArgumentCoercion.Coerce(args, Schema);

        Assert.AreEqual(7, changed.Count);
        Assert.AreEqual(JsonValueKind.False, ((JsonElement)args["replace_all"]!).ValueKind);
        Assert.AreEqual(5, ((JsonElement)args["count"]!).GetInt64());
        Assert.AreEqual(0.25, ((JsonElement)args["ratio"]!).GetDouble());
        Assert.AreEqual(2, ((JsonElement)args["tags"]!).GetArrayLength());
        Assert.AreEqual(1, ((JsonElement)args["filter"]!).GetProperty("x").GetInt32());
        Assert.AreEqual(JsonValueKind.True, ((JsonElement)args["maybe"]!).ValueKind);
        Assert.AreEqual(7, ((JsonElement)args["either"]!).GetInt64());
    }

    [TestMethod]
    public void JsonElementStrings_AreCoercedToo()
    {
        // What a provider hands over: the argument as a JSON string element.
        var args = Args(("replace_all", JsonSerializer.SerializeToElement("true")));

        CollectionAssert.AreEqual(new[] { "replace_all" }, ToolArgumentCoercion.Coerce(args, Schema).ToList());
        Assert.AreEqual(JsonValueKind.True, ((JsonElement)args["replace_all"]!).ValueKind);
    }

    [TestMethod]
    public void LeavesAlone_StringParameters_TypedValues_UnparsableText_AndUnknownNames()
    {
        var args = Args(("id", "true"), ("free", "false"), ("replace_all", false), ("count", "five"),
            ("tags", "a, b"), ("unknown", "1"));

        Assert.AreEqual(0, ToolArgumentCoercion.Coerce(args, Schema).Count);
        Assert.AreEqual("true", args["id"]);
        Assert.AreEqual("false", args["free"], "a parameter that accepts strings keeps the string");
        Assert.AreEqual(false, args["replace_all"]);
        Assert.AreEqual("five", args["count"], "the tool reports a value that isn't a number");
        Assert.AreEqual("a, b", args["tags"]);
        Assert.AreEqual("1", args["unknown"]);
    }

    [TestMethod]
    public void NoSchemaProperties_ChangesNothing()
    {
        var args = Args(("replace_all", "false"));
        var empty = JsonDocument.Parse("""{"type":"object"}""").RootElement;

        Assert.AreEqual(0, ToolArgumentCoercion.Coerce(args, empty).Count);
        Assert.AreEqual(0, ToolArgumentCoercion.Coerce(null, Schema).Count);
        Assert.AreEqual("false", args["replace_all"]);
    }
}
