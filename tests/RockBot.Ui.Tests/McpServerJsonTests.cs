using System.Text.Json.Nodes;
using RockBot.Ui.Services;

namespace RockBot.Ui.Tests;

/// <summary>
/// The conversion behind the MCP editor's JSON box (#981): the bridge's own shape passes through
/// as bridge.json writes it, a standard <c>mcpServers</c> entry — alone or inside a whole
/// document — is converted to it, and what the bridge cannot be given (a stdio server, both
/// shapes at once, a bad value) is refused with the editor's words.
/// </summary>
[TestClass]
public sealed class McpServerJsonTests
{
    [TestMethod]
    public void TheBridgesShapePassesThrough()
    {
        const string json = """
            {"Url":"https://docs.test/mcp","TransportMode":"sse","ToolEffects":{"fetch":"read-only"},"TimeoutSeconds":45}
            """;
        var result = McpServerJson.Parse(json);
        Assert.IsNull(result.Name);
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(json), result.Settings));
    }

    [TestMethod]
    public void AStandardEntryIsConverted()
    {
        var result = McpServerJson.Parse("""
            {"url":"https://docs.test/mcp","type":"http","headers":{"Authorization":"token"},"timeoutSeconds":45,"description":"docs"}
            """);
        Assert.IsNull(result.Name);
        var settings = result.Settings;
        Assert.AreEqual("https://docs.test/mcp", settings["Url"]?.GetValue<string>());
        Assert.AreEqual("streamable-http", settings["TransportMode"]?.GetValue<string>());
        Assert.AreEqual("token", settings["Headers"]?["Authorization"]?.GetValue<string>());
        // The keys the editor doesn't know go along as they are.
        Assert.AreEqual(45, settings["timeoutSeconds"]?.GetValue<int>());
        Assert.AreEqual("docs", settings["description"]?.GetValue<string>());
        Assert.IsNull(settings["url"]);
        Assert.IsNull(settings["type"]);
        Assert.IsNull(settings["headers"]);
    }

    [TestMethod]
    public void TheTransportTypesAreTheBridges()
    {
        Assert.AreEqual("sse", TransportOf("""{"url":"https://x.test","type":"sse"}"""));
        Assert.AreEqual("streamable-http", TransportOf("""{"url":"https://x.test","type":"streamable-http"}"""));
    }

    private static string? TransportOf(string json) =>
        McpServerJson.Parse(json).Settings["TransportMode"]?.GetValue<string>();

    [TestMethod]
    public void AWholeDocumentTakesTheEntryAndItsName()
    {
        var result = McpServerJson.Parse("""
            {"mcpServers":{"docs":{"url":"https://docs.test/mcp","type":"sse"}}}
            """);
        Assert.AreEqual("docs", result.Name);
        Assert.AreEqual("https://docs.test/mcp", result.Settings["Url"]?.GetValue<string>());
        Assert.AreEqual("sse", result.Settings["TransportMode"]?.GetValue<string>());
    }

    [TestMethod]
    public void AWholeDocumentWithTheBridgesShapePassesThrough()
    {
        var result = McpServerJson.Parse("""
            {"mcpServers":{"docs":{"Url":"https://docs.test/mcp","TransportMode":"sse"}}}
            """);
        Assert.AreEqual("docs", result.Name);
        Assert.AreEqual("https://docs.test/mcp", result.Settings["Url"]?.GetValue<string>());
        Assert.AreEqual("sse", result.Settings["TransportMode"]?.GetValue<string>());
    }

    [TestMethod]
    [DataRow("""{"command":"npx","args":["-y","server"]}""")]
    [DataRow("""{"url":"https://x.test","type":"STDIO"}""")]
    [DataRow("""{"mcpServers":{"local":{"command":"node","args":["server.js"]}}}""")]
    public void AStdioServerIsRefused(string json)
    {
        var ex = Assert.ThrowsExactly<McpServerJsonException>(() => McpServerJson.Parse(json));
        Assert.AreEqual(McpServerJson.StdioRefusal, ex.Message);
    }

    [TestMethod]
    public void AnUnknownTransportIsRefused()
    {
        var ex = Assert.ThrowsExactly<McpServerJsonException>(() =>
            McpServerJson.Parse("""{"url":"https://x.test","type":"grpc"}"""));
        Assert.Contains("grpc", ex.Message);
        Assert.Contains("not supported", ex.Message);
    }

    [TestMethod]
    public void BothShapesAtOnceIsRefused()
    {
        var ex = Assert.ThrowsExactly<McpServerJsonException>(() =>
            McpServerJson.Parse("""{"url":"https://x.test","Url":"https://y.test"}"""));
        Assert.Contains("url", ex.Message);
        Assert.Contains("Url", ex.Message);
    }

    [TestMethod]
    [DataRow("""{"mcpServers":[]}""", "the \"mcpServers\" value must be an object of server entries")]
    [DataRow("""{"mcpServers":{}}""", "the \"mcpServers\" document carries no server")]
    [DataRow("""{"mcpServers":{"a":{"url":"https://a.test"},"b":{"url":"https://b.test"}}}""", "the \"mcpServers\" document carries 2 servers; the editor takes one")]
    [DataRow("""{"mcpServers":{"docs":"settings"}}""", "the server 'docs' must be an object of settings")]
    public void TheDocumentProblemsAreRefused(string json, string message)
    {
        var ex = Assert.ThrowsExactly<McpServerJsonException>(() => McpServerJson.Parse(json));
        Assert.AreEqual(message, ex.Message);
    }

    [TestMethod]
    public void BrokenJsonIsRefused()
    {
        var ex = Assert.ThrowsExactly<McpServerJsonException>(() => McpServerJson.Parse("{oops"));
        Assert.AreEqual("that is not valid JSON", ex.Message);
    }

    [TestMethod]
    [DataRow("[1,2]")]
    [DataRow("\"just text\"")]
    [DataRow("42")]
    public void ARootThatIsNotAnObjectIsRefused(string json)
    {
        var ex = Assert.ThrowsExactly<McpServerJsonException>(() => McpServerJson.Parse(json));
        Assert.AreEqual("the JSON must be an object of settings", ex.Message);
    }

    [TestMethod]
    [DataRow("""{"url":42}""", "url must be a string")]
    [DataRow("""{"url":"https://x.test","headers":[]}""", "the \"headers\" value must be an object of header names to values")]
    [DataRow("""{"url":"https://x.test","headers":{"A":42}}""", "the header 'A' must be a string")]
    [DataRow("""{"url":"https://x.test","type":42}""", "type must be a string")]
    public void BadValuesAreRefused(string json, string message)
    {
        var ex = Assert.ThrowsExactly<McpServerJsonException>(() => McpServerJson.Parse(json));
        Assert.AreEqual(message, ex.Message);
    }
}
