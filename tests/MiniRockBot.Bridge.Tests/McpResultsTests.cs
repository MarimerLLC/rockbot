using System.Text;
using System.Text.Json;
using MiniRockBot.Bridge.Mcp;
using ModelContextProtocol.Protocol;

namespace MiniRockBot.Bridge.Tests;

/// <summary>Result mapping, soft errors, effects, ranking and fingerprints: the bridge's pure parts.</summary>
[TestClass]
public sealed class McpResultsTests
{
    internal static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [TestMethod]
    public void Image_IsReturnedAsItsBytes_NotDoubleEncoded()
    {
        // Audit lesson 39: Data is base64 text; the bridge must send the image's bytes, once encoded.
        var mapped = McpResults.Map(new CallToolResult { Content = [ImageContentBlock.FromBytes(Png, "image/png")] });

        var item = mapped.Content.Single();
        Assert.AreEqual("image", item.Type);
        Assert.AreEqual("image/png", item.MimeType);
        CollectionAssert.AreEqual(Png, Convert.FromBase64String(item.Data!));
    }

    [TestMethod]
    public void EmbeddedBlob_IsReturnedAsBytes_WithItsUri()
    {
        var pdf = Encoding.ASCII.GetBytes("%PDF-1.7 fake");
        var mapped = McpResults.Map(new CallToolResult
        {
            Content = [new EmbeddedResourceBlock { Resource = BlobResourceContents.FromBytes(pdf, "file:///reports/q3.pdf", "application/pdf") }],
        });

        var item = mapped.Content.Single();
        Assert.AreEqual("resource", item.Type);
        Assert.AreEqual("file:///reports/q3.pdf", item.Uri);
        CollectionAssert.AreEqual(pdf, Convert.FromBase64String(item.Data!));
    }

    [TestMethod]
    public void EmbeddedText_AndLinks_BecomeText()
    {
        var mapped = McpResults.Map(new CallToolResult
        {
            Content =
            [
                new EmbeddedResourceBlock { Resource = new TextResourceContents { Uri = "note://1", MimeType = "text/plain", Text = "hello" } },
                new ResourceLinkBlock { Uri = "file:///a.csv", Name = "a.csv", MimeType = "text/csv", Size = 2048 },
            ],
        });

        Assert.AreEqual("[resource note://1 (text/plain)]\nhello", mapped.Content[0].Text);
        Assert.AreEqual("[resource link] a.csv: file:///a.csv (text/csv, 2,048 bytes)", mapped.Content[1].Text);
        Assert.IsTrue(mapped.Content.All(c => c.Type == "text" && c.Data is null));
    }

    [TestMethod]
    public void StructuredContent_IsAdded_WhenTheTextIsOnlyASummary()
    {
        var mapped = McpResults.Map(new CallToolResult
        {
            Content = [new TextContentBlock { Text = "Found 2 events." }],
            StructuredContent = Json("""{"events":[{"title":"Standup","start":"09:00"},{"title":"Lunch","start":"12:00"}]}"""),
        });

        Assert.HasCount(2, mapped.Content);
        StringAssert.StartsWith(mapped.Content[1].Text, McpStructuredContent.Label);
        StringAssert.Contains(mapped.Content[1].Text, "Standup");
    }

    [TestMethod]
    public void StructuredContent_IsLeftOut_WhenTheTextIsTheSameJson()
    {
        const string json = """{"count":2,"names":["a","b"]}""";
        var mapped = McpResults.Map(new CallToolResult
        {
            Content = [new TextContentBlock { Text = json }],
            StructuredContent = Json(json),
        });

        Assert.HasCount(1, mapped.Content);
    }

    [TestMethod]
    public void ToolError_IsAnError()
    {
        var mapped = McpResults.Map(new CallToolResult { Content = [new TextContentBlock { Text = "no such account" }], IsError = true });

        Assert.IsTrue(mapped.IsError);
        Assert.AreEqual("tool-error", mapped.Error);
    }

    [TestMethod]
    public void SoftError_IsAnError()
    {
        var mapped = McpResults.Map(new CallToolResult { Content = [new TextContentBlock { Text = """{"error":"accountId is required"}""" }] });

        Assert.IsTrue(mapped.IsError);
        Assert.AreEqual("soft-error", mapped.Error);
        StringAssert.Contains(mapped.Content[0].Text, "accountId is required");
    }

    // Ported from MarimerLLC/rockbot tests/RockBot.Wisp.Tests (TryExtractSoftError cases) at dee954a.
    [TestMethod]
    [DataRow("""{"error":"accountId is required"}""", "accountId is required")]
    [DataRow("""{"message":"Not Found","status":"404"}""", "HTTP 404: Not Found")]
    [DataRow("""{"message":"Bad gateway","status":502}""", "HTTP 502: Bad gateway")]
    [DataRow("""{"message":"ok","status":200}""", null)]
    [DataRow("""{"message":"Shipped","status":"open"}""", null)]
    [DataRow("""{"message":"Sent."}""", null)]
    [DataRow("""{"error":{"code":1}}""", null)]
    [DataRow("""[{"error":"x"}]""", null)]
    [DataRow("plain text", null)]
    public void SoftError_RecognisesOnlyTheNarrowShapes(string content, string? expected) =>
        Assert.AreEqual(expected, McpResults.SoftError(content));

    [TestMethod]
    public void Effect_FollowsTheHints_AndTheSpecDefaults()
    {
        Tool With(ToolAnnotations? a) => new() { Name = "t", InputSchema = Json(Empty), Annotations = a };

        Assert.AreEqual("read-only", McpGateway.Effect(With(new ToolAnnotations { ReadOnlyHint = true })));
        Assert.AreEqual("writes", McpGateway.Effect(With(new ToolAnnotations { DestructiveHint = false })));
        Assert.AreEqual("destructive", McpGateway.Effect(With(new ToolAnnotations { DestructiveHint = true })));
        Assert.AreEqual("destructive", McpGateway.Effect(With(null)), "No hints: the spec says destructive.");
    }

    [TestMethod]
    public void Search_RanksANameMatchAboveADescriptionMatch()
    {
        var tools = new[]
        {
            new McpToolSearch.Searchable("mail", "read_inbox", "Read messages; can also send a reply draft.", "mail"),
            new McpToolSearch.Searchable("mail", "sendEmail", "Deliver a message.", "mail"),
            new McpToolSearch.Searchable("calendar", "list_events", "List events.", "calendar"),
        };

        var ranked = McpToolSearch.Rank("send email", tools, t => t, 10);

        Assert.AreEqual("sendEmail", ranked[0].Item.ToolName, "camelCase splits into the query's tokens");
        Assert.HasCount(2, ranked);
        Assert.IsGreaterThanOrEqualTo(McpToolSearch.ExactMatch, McpToolSearch.Rank("mail/read_inbox", tools, t => t, 1)[0].Score);
    }

    // Adapted from MarimerLLC/rockbot tests/RockBot.Tools.Tests/McpSurfaceFingerprintTests.cs at dee954a.
    private const string Empty = """{"type":"object"}""";
    private const string Schema = """{"type":"object","properties":{"to":{"type":"string"},"cc":{"type":"array"}},"required":["to"]}""";
    private const string SchemaReordered = """{ "required": ["to"], "properties": { "cc": {"type":"array"}, "to": {"type":"string"} }, "type": "object" }""";

    private static string Fingerprint(params (string Name, string? Description, string Schema, ToolAnnotations? Hints)[] tools) =>
        McpSurfaceFingerprint.Of(tools.Select(t => new Tool { Name = t.Name, Description = t.Description, InputSchema = Json(t.Schema), Annotations = t.Hints }));

    [TestMethod]
    public void Fingerprint_MovesOnDescriptionSchemaOrHints_NotOnKeyOrToolOrder()
    {
        var baseline = Fingerprint(("send_email", "Sends.", Schema, null), ("read", "Reads.", Empty, null));

        Assert.AreEqual(baseline, Fingerprint(("read", "Reads.", Empty, null), ("send_email", "Sends.", SchemaReordered, null)));
        Assert.AreNotEqual(baseline, Fingerprint(("send_email", "Sends as you.", Schema, null), ("read", "Reads.", Empty, null)));
        Assert.AreNotEqual(baseline, Fingerprint(("send_email", "Sends.", Schema.Replace("[\"to\"]", "[\"to\",\"cc\"]"), null), ("read", "Reads.", Empty, null)));
        Assert.AreNotEqual(baseline, Fingerprint(("send_email", "Sends.", Schema, null), ("read", "Reads.", Empty, new ToolAnnotations { ReadOnlyHint = true })));
        Assert.AreNotEqual(baseline, Fingerprint(("send_email", "Sends.", Schema, null)));
    }

    [TestMethod]
    public void Settings_SignatureAndIdentity()
    {
        McpServerSettings Settings(string key, params string[] denied) => new()
        {
            Url = "http://mail/mcp",
            Headers = new(StringComparer.OrdinalIgnoreCase) { ["X-Api-Key"] = key },
            DeniedTools = [.. denied],
        };

        Assert.AreEqual(Settings("a").Signature(), Settings("a").Signature());
        Assert.AreNotEqual(Settings("a").Signature(), Settings("a", "send_email").Signature());
        Assert.AreEqual(Settings("a").Identity(), Settings("a", "send_email").Identity(), "a filter is not a new identity");
        Assert.AreNotEqual(Settings("a").Identity(), Settings("b").Identity(), "a new key is");
        Assert.IsFalse(Settings("a", "send_email").Offers("send_email"));
        Assert.AreEqual("it has no Url", new McpServerSettings().Problem());
        Assert.IsNotNull(new McpServerSettings { Url = "file:///etc/passwd" }.Problem());
    }
}
