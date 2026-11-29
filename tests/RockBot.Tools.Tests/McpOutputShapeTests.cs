using RockBot.Tools.Mcp;

namespace RockBot.Tools.Tests;

/// <summary>
/// The compact shape of a tool's <c>outputSchema</c> added to its typed description (#876):
/// names and types, nesting, how detail is dropped to fit the cap, and the cap itself.
/// </summary>
[TestClass]
public class McpOutputShapeTests
{
    // SocialAgent's get_engagement_summary, as its server lists it.
    private const string EngagementSummarySchema =
        """{"type":"object","properties":{"summary":{"type":"object","properties":{"providerId":{"type":"string"},"periodStart":{"type":"string","format":"date-time"},"periodEnd":{"type":"string","format":"date-time"},"totalPosts":{"type":"integer"},"totalLikes":{"type":"integer"},"totalReposts":{"type":"integer"},"totalReplies":{"type":"integer"},"totalMentions":{"type":"integer"},"newFollowers":{"type":"integer"},"avgLikesPerPost":{"type":"number"},"avgRepostsPerPost":{"type":"number"},"avgRepliesPerPost":{"type":"number"},"topEngagers":{"type":"array","items":{"type":"object","properties":{"handle":{"type":"string"},"interactionCount":{"type":"integer"},"mostCommonInteractionType":{"type":["string","null"]}},"required":["handle"]}}},"required":["providerId","periodStart","periodEnd"]},"notice":{"type":["string","null"],"default":null}},"required":["summary"]}""";

    private static string? Shape(string? schema, int maxChars = McpOutputShape.MaxChars) =>
        McpOutputShape.Describe(schema, maxChars);

    [TestMethod]
    public void ObjectRoot_ListsPropertiesWithTheirTypes() =>
        Assert.AreEqual(
            "Returns JSON: {count: integer, title: string, done: boolean}",
            Shape("""{"type":"object","properties":{"count":{"type":"integer"},"title":{"type":"string"},"done":{"type":"boolean"}}}"""));

    [TestMethod]
    public void ArrayOfObjects_ShowsTheItemShape() =>
        Assert.AreEqual(
            "Returns JSON: {items: [{id: string, tags: [string]}]}",
            Shape("""{"type":"object","properties":{"items":{"type":"array","items":{"type":"object","properties":{"id":{"type":"string"},"tags":{"type":"array","items":{"type":"string"}}}}}}}"""));

    [TestMethod]
    public void NullableTypes_ReadAsTheirNonNullType() =>
        Assert.AreEqual(
            "Returns JSON: {notice: string, size: integer, either: string|integer}",
            Shape("""{"type":"object","properties":{"notice":{"type":["string","null"]},"size":{"anyOf":[{"type":"integer"},{"type":"null"}]},"either":{"type":["string","integer"]}}}"""));

    [TestMethod]
    public void LocalRefs_AreFollowed() =>
        Assert.AreEqual(
            "Returns JSON: {owner: {name: string}, other: any}",
            Shape("""{"type":"object","$defs":{"person":{"type":"object","properties":{"name":{"type":"string"}}}},"properties":{"owner":{"$ref":"#/$defs/person"},"other":{"$ref":"https://example.com/x.json"}}}"""));

    [TestMethod]
    public void SelfReferencingSchema_Terminates()
    {
        var shape = Shape("""{"type":"object","properties":{"name":{"type":"string"},"children":{"type":"array","items":{"$ref":"#"}}}}""");

        Assert.IsNotNull(shape);
        StringAssert.StartsWith(shape, "Returns JSON: {name: string, children: [{name");
    }

    [TestMethod]
    public void NestingBeyondTheMaximumDepth_IsShownAsObject() =>
        Assert.AreEqual(
            "Returns JSON: {a: {b: {c: object}}}",
            Shape("""{"type":"object","properties":{"a":{"type":"object","properties":{"b":{"type":"object","properties":{"c":{"type":"object","properties":{"d":{"type":"string"}}}}}}}}}"""));

    [TestMethod]
    public void ArrayRoot_IsDescribed() =>
        Assert.AreEqual(
            "Returns JSON: [{id: string}]",
            Shape("""{"type":"array","items":{"type":"object","properties":{"id":{"type":"string"}}}}"""));

    [TestMethod]
    [DataRow(null, DisplayName = "null")]
    [DataRow("", DisplayName = "empty")]
    [DataRow("not json", DisplayName = "not JSON")]
    [DataRow("[1,2]", DisplayName = "not an object")]
    [DataRow("""{"type":"object"}""", DisplayName = "no properties")]
    [DataRow("""{"type":"object","properties":{}}""", DisplayName = "empty properties")]
    [DataRow("""{"type":"string"}""", DisplayName = "scalar root")]
    public void SchemaThatSaysNothingUseful_GivesNull(string? schema) =>
        Assert.IsNull(Shape(schema));

    [TestMethod]
    [DataRow("""{"properties":{"result":{"title":"Result","type":"string"}},"required":["result"],"title":"list_filesOutput","type":"object"}""",
        DisplayName = "OneDrive's (Python SDK) wrapped string")]
    [DataRow("""{"type":"object","properties":{"result":{"type":["integer","null"]}}}""", DisplayName = "wrapped nullable integer")]
    [DataRow("""{"type":"object","properties":{"result":{}}}""", DisplayName = "wrapped untyped value")]
    public void ScalarResultWrapper_GivesNull(string schema) =>
        Assert.IsNull(Shape(schema), "{result: string} says no more than 'returns text'.");

    [TestMethod]
    public void ResultWrapperAroundStructure_OrBesideOtherFields_IsStillDescribed()
    {
        Assert.AreEqual(
            "Returns JSON: {result: [{id: string}]}",
            Shape("""{"type":"object","properties":{"result":{"type":"array","items":{"type":"object","properties":{"id":{"type":"string"}}}}}}"""));
        Assert.AreEqual(
            "Returns JSON: {result: string, count: integer}",
            Shape("""{"type":"object","properties":{"result":{"type":"string"},"count":{"type":"integer"}}}"""));
        Assert.AreEqual(
            "Returns JSON: {count: integer}",
            Shape("""{"type":"object","properties":{"count":{"type":"integer"}}}"""),
            "Only a property named result is a wrapper.");
    }

    [TestMethod]
    public void OpenDictionary_GivesNull() =>
        // OwnTracks (Python SDK) declares this for a tool returning a dict.
        Assert.IsNull(Shape("""{"additionalProperties":true,"title":"owntracks_statusDictOutput","type":"object"}"""));

    [TestMethod]
    public void RealServerSchema_FitsWithNestedNames() =>
        Assert.AreEqual(
            "Returns JSON: {summary: {providerId, periodStart, periodEnd, totalPosts, totalLikes, totalReposts, totalReplies, " +
            "totalMentions, newFollowers, avgLikesPerPost, avgRepostsPerPost, avgRepliesPerPost, topEngagers: " +
            "[{handle, interactionCount, mostCommonInteractionType}]}, notice: string}",
            Shape(EngagementSummarySchema));

    [TestMethod]
    public void TooLong_DropsDetailBeforeCuttingNames()
    {
        // Typed leaves don't fit 120, names only don't either; one level does.
        var shape = Shape(EngagementSummarySchema, 120);

        Assert.AreEqual("Returns JSON: {summary: object, notice: string}", shape);
    }

    [TestMethod]
    public void TooManyTopLevelProperties_AreCutWithACount()
    {
        var properties = string.Join(",", Enumerable.Range(0, 200).Select(i => $"\"field{i}\":{{\"type\":\"string\"}}"));
        var shape = Shape("""{"type":"object","properties":{""" + properties + "}}");

        Assert.IsNotNull(shape);
        Assert.IsTrue(shape.Length <= McpOutputShape.MaxChars, $"{shape.Length} chars");
        StringAssert.StartsWith(shape, "Returns JSON: {field0, field1, ");
        StringAssert.Matches(shape, new System.Text.RegularExpressions.Regex(@", …\+\d+ more\}$"));
    }

    [TestMethod]
    public void Cap_IsNeverExceeded()
    {
        // Wide and deep: every degradation step, then the cut, at a range of caps.
        var leaf = string.Join(",", Enumerable.Range(0, 30).Select(i => $"\"leaf{i}\":{{\"type\":\"string\"}}"));
        var mid = string.Join(",", Enumerable.Range(0, 10).Select(i =>
            $"\"mid{i}\":" + """{"type":"object","properties":{""" + leaf + "}}"));
        var schema = """{"type":"object","properties":{"wrapper":{"type":"object","properties":{""" + mid + "}}," + leaf + "}}";

        foreach (var cap in new[] { 40, 60, 100, 200, McpOutputShape.MaxChars, 1000 })
        {
            var shape = Shape(schema, cap);
            Assert.IsTrue(shape is null || shape.Length <= cap, $"cap {cap}: {shape?.Length} chars");
        }

        Assert.IsNotNull(Shape(schema));
    }

    [TestMethod]
    public void CapTooSmallForAnything_GivesNull() =>
        Assert.IsNull(Shape(EngagementSummarySchema, McpOutputShape.Prefix.Length + 5));
}
