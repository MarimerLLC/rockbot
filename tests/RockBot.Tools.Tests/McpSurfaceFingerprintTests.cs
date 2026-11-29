using RockBot.Tools.Mcp;

namespace RockBot.Tools.Tests;

/// <summary>
/// Pins what counts as a surface change (mcp-aggregator#41): descriptions and schemas both move
/// the fingerprint, key order and input order don't, and a null schema isn't <c>{}</c>.
/// </summary>
[TestClass]
public class McpSurfaceFingerprintTests
{
    private const string Schema = """{"type":"object","properties":{"to":{"type":"string"},"cc":{"type":"array"}},"required":["to"]}""";
    private const string SchemaReordered = """{ "required": ["to"], "properties": { "cc": {"type":"array"}, "to": {"type":"string"} }, "type": "object" }""";

    private static string ServerOf(params (string Name, string? Description, string? Schema)[] tools) =>
        McpSurfaceFingerprint.Server(tools, []);

    [TestMethod]
    public void DescriptionOnlyChange_MovesTheFingerprint()
    {
        Assert.AreNotEqual(
            McpSurfaceFingerprint.Tool("send_email", "Sends an email.", Schema),
            McpSurfaceFingerprint.Tool("send_email", "Sends an email as the signed-in user.", Schema));
    }

    [TestMethod]
    public void SchemaOnlyChange_MovesTheFingerprint()
    {
        Assert.AreNotEqual(
            McpSurfaceFingerprint.Tool("send_email", "d", Schema),
            McpSurfaceFingerprint.Tool("send_email", "d", Schema.Replace("\"required\":[\"to\"]", "\"required\":[\"to\",\"cc\"]")));
    }

    [TestMethod]
    public void ReorderedSchemaKeys_DoNotMoveTheFingerprint()
    {
        Assert.AreEqual(
            McpSurfaceFingerprint.Tool("send_email", "d", Schema),
            McpSurfaceFingerprint.Tool("send_email", "d", SchemaReordered));
    }

    [TestMethod]
    public void ArrayOrder_IsSignificant()
    {
        Assert.AreNotEqual(
            McpSurfaceFingerprint.Tool("t", "d", """{"enum":["a","b"]}"""),
            McpSurfaceFingerprint.Tool("t", "d", """{"enum":["b","a"]}"""));
    }

    [TestMethod]
    public void NullSchema_DiffersFromEmptyObject()
    {
        Assert.AreNotEqual(
            McpSurfaceFingerprint.Tool("t", "d", null),
            McpSurfaceFingerprint.Tool("t", "d", "{}"));
    }

    [TestMethod]
    public void ServerFingerprint_IgnoresToolOrder()
    {
        Assert.AreEqual(
            ServerOf(("a", "x", Schema), ("b", "y", null)),
            ServerOf(("b", "y", null), ("a", "x", Schema)));
    }

    [TestMethod]
    public void ServerFingerprint_MovesWhenAToolIsAdded()
    {
        Assert.AreNotEqual(
            ServerOf(("a", "x", Schema)),
            ServerOf(("a", "x", Schema), ("b", "y", null)));
    }

    [TestMethod]
    public void ServerFingerprint_CoversPromptArguments()
    {
        McpPromptDefinition Briefing(bool dateRequired) => new()
        {
            Name = "daily_briefing",
            Description = "Brief me.",
            Arguments = [new McpPromptArgument { Name = "date", Required = dateRequired }]
        };

        Assert.AreNotEqual(
            McpSurfaceFingerprint.Server([], [Briefing(true)]),
            McpSurfaceFingerprint.Server([], [Briefing(false)]));
    }

    private static McpPromptDefinition Briefing(
        string description = "Daily briefing", string dateDescription = "The day", bool dateRequired = true) => new()
    {
        Name = "daily_briefing",
        Description = description,
        Arguments =
        [
            new() { Name = "date", Description = dateDescription, Required = dateRequired },
            new() { Name = "accountId", Description = "Account" }
        ]
    };

    [TestMethod]
    public void PromptFingerprint_MovesOnADescriptionOrArgumentChange()
    {
        var baseline = McpSurfaceFingerprint.Prompt(Briefing());

        Assert.AreNotEqual(baseline, McpSurfaceFingerprint.Prompt(Briefing(description: "Morning briefing")));
        Assert.AreNotEqual(baseline, McpSurfaceFingerprint.Prompt(Briefing(dateDescription: "YYYY-MM-DD")));
        Assert.AreNotEqual(baseline, McpSurfaceFingerprint.Prompt(Briefing(dateRequired: false)));
        Assert.AreNotEqual(baseline, McpSurfaceFingerprint.Prompt(Briefing() with { Arguments = [.. Briefing().Arguments.Take(1)] }));
    }

    [TestMethod]
    public void PromptFingerprint_IsStableAcrossInstances_AndArgumentOrder()
    {
        var reordered = Briefing() with { Arguments = [.. Briefing().Arguments.AsEnumerable().Reverse()] };

        Assert.AreEqual(McpSurfaceFingerprint.Prompt(Briefing()), McpSurfaceFingerprint.Prompt(Briefing()));
        Assert.AreEqual(McpSurfaceFingerprint.Prompt(Briefing()), McpSurfaceFingerprint.Prompt(reordered));
    }

    [TestMethod]
    public void ToolsAndPrompts_AreSeparateSections()
    {
        // A tool and a prompt with identical text must not collide.
        Assert.AreNotEqual(
            McpSurfaceFingerprint.Server([("x", "d", null)], []),
            McpSurfaceFingerprint.Server([], [new McpPromptDefinition { Name = "x", Description = "d" }]));
    }

    // ── Resources (#617) ─────────────────────────────────────────────────────

    private static McpResourceDefinition Readme(
        string uri = "docs://readme", string name = "readme", string? title = "Read me",
        string? description = "The project readme", string? mimeType = "text/markdown", long? size = 1024,
        bool isTemplate = false) =>
        new()
        {
            Uri = uri, Name = name, Title = title, Description = description,
            MimeType = mimeType, Size = size, IsTemplate = isTemplate
        };

    [TestMethod]
    public void NoResources_KeepsTheFingerprintServersHadBeforeResourcesWereBridged()
    {
        // SHA-256 of "x␟d␟␞␝": the pre-#617 encoding of one tool and no prompts. A server without
        // resources must keep this, or every mcp/{server} skill goes stale on upgrade.
        const string before = "408179e4f1171fdb3cc34668b17d82c466e85002e1c8e5c11cd8d844e80efc8e";

        Assert.AreEqual(before, McpSurfaceFingerprint.Server([("x", "d", null)], []));
        Assert.AreEqual(before, McpSurfaceFingerprint.Server([("x", "d", null)], [], []));
        Assert.AreEqual(before, McpSurfaceFingerprint.Server([("x", "d", null)], [], null));
    }

    [TestMethod]
    public void Resources_MoveTheFingerprint_OnEveryField()
    {
        static string Of(McpResourceDefinition r) => McpSurfaceFingerprint.Server([("x", "d", null)], [], [r]);
        var baseline = Of(Readme());

        Assert.AreNotEqual(McpSurfaceFingerprint.Server([("x", "d", null)], []), baseline);
        Assert.AreNotEqual(baseline, Of(Readme(uri: "docs://readme2")));
        Assert.AreNotEqual(baseline, Of(Readme(name: "readme2")));
        Assert.AreNotEqual(baseline, Of(Readme(title: null)));
        Assert.AreNotEqual(baseline, Of(Readme(description: "Changed")));
        Assert.AreNotEqual(baseline, Of(Readme(mimeType: "text/plain")));
        Assert.AreNotEqual(baseline, Of(Readme(size: 2048)));
        Assert.AreNotEqual(baseline, Of(Readme(isTemplate: true)));
    }

    [TestMethod]
    public void Resources_IgnoreInputOrder()
    {
        var a = Readme();
        var b = Readme(uri: "docs://files/{name}", name: "files", size: null, isTemplate: true);

        Assert.AreEqual(
            McpSurfaceFingerprint.Server([], [], [a, b]),
            McpSurfaceFingerprint.Server([], [], [b, a]));
    }

    [TestMethod]
    public void PromptsAndResources_AreSeparateSections()
    {
        Assert.AreNotEqual(
            McpSurfaceFingerprint.Server([], [new McpPromptDefinition { Name = "readme", Description = "d" }]),
            McpSurfaceFingerprint.Server([], [], [Readme(name: "readme", description: "d")]));
    }

    // ── Output schemas (#876) ─────────────────────────────────────────────────

    private const string Output = """{"type":"object","properties":{"count":{"type":"integer"},"items":{"type":"array"}}}""";
    private const string OutputReordered = """{"properties":{"items":{"type":"array"},"count":{"type":"integer"}},"type":"object"}""";

    [TestMethod]
    public void NoOutputSchema_KeepsTheFingerprintToolsAndServersHadBefore()
    {
        // The same pre-#617 server value as above: a tool without an output schema must keep it.
        const string before = "408179e4f1171fdb3cc34668b17d82c466e85002e1c8e5c11cd8d844e80efc8e";

        Assert.AreEqual(before, McpSurfaceFingerprint.Server([("x", "d", null)], [], null, new Dictionary<string, string>()));
        Assert.AreEqual(before, McpSurfaceFingerprint.Server([("x", "d", null)], [], null, new Dictionary<string, string> { ["other"] = Output }));
        Assert.AreEqual(McpSurfaceFingerprint.Tool("t", "d", Schema), McpSurfaceFingerprint.Tool("t", "d", Schema, null));
        Assert.AreEqual(McpSurfaceFingerprint.Tool("t", "d", Schema), McpSurfaceFingerprint.Tool("t", "d", Schema, " "));
    }

    [TestMethod]
    public void OutputSchema_MovesTheFingerprint()
    {
        Assert.AreNotEqual(McpSurfaceFingerprint.Tool("t", "d", Schema), McpSurfaceFingerprint.Tool("t", "d", Schema, Output));
        Assert.AreNotEqual(
            McpSurfaceFingerprint.Tool("t", "d", Schema, Output),
            McpSurfaceFingerprint.Tool("t", "d", Schema, Output.Replace("count", "total")));
        Assert.AreNotEqual(
            McpSurfaceFingerprint.Server([("x", "d", null)], []),
            McpSurfaceFingerprint.Server([("x", "d", null)], [], null, new Dictionary<string, string> { ["x"] = Output }));
    }

    [TestMethod]
    public void OutputSchemaKeyOrder_DoesNotMoveTheFingerprint()
    {
        Assert.AreEqual(McpSurfaceFingerprint.Tool("t", "d", Schema, Output), McpSurfaceFingerprint.Tool("t", "d", Schema, OutputReordered));
        Assert.AreEqual(
            McpSurfaceFingerprint.Server([("x", "d", null)], [], null, new Dictionary<string, string> { ["x"] = Output }),
            McpSurfaceFingerprint.Server([("x", "d", null)], [], null, new Dictionary<string, string> { ["x"] = OutputReordered }));
    }

    [TestMethod]
    public void Fingerprint_IsFullLengthLowercaseHex()
    {
        var fingerprint = McpSurfaceFingerprint.Tool("t", "d", Schema);

        Assert.AreEqual(64, fingerprint.Length);
        Assert.IsTrue(fingerprint.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'), fingerprint);
    }
}

[TestClass]
public class McpServerNamesTests
{
    [TestMethod]
    [DataRow("adjutant")]
    [DataRow("onedrive-marimer")]
    [DataRow("todo_mcp")]
    [DataRow("microsoft.learn")]
    [DataRow("A1")]
    public void PlainNames_AreValid(string name) => Assert.IsNull(McpServerNames.Validate(name));

    [TestMethod]
    [DataRow("")]
    [DataRow("-leading")]
    [DataRow("_leading")]
    [DataRow("has space")]
    [DataRow("slash/name")]
    [DataRow("adjutant__mail")]
    public void OtherNames_AreRejectedWithAReason(string name) => Assert.IsNotNull(McpServerNames.Validate(name));

    [TestMethod]
    public void NamesLongerThan64_AreRejected()
    {
        Assert.IsNull(McpServerNames.Validate(new string('a', 64)));
        Assert.IsNotNull(McpServerNames.Validate(new string('a', 65)));
    }

    [TestMethod]
    public void NewId_IsTwelveHexCharactersAndUnique()
    {
        var a = McpServerNames.NewId();
        var b = McpServerNames.NewId();

        Assert.AreEqual(12, a.Length);
        Assert.IsTrue(a.All(Uri.IsHexDigit), a);
        Assert.AreNotEqual(a, b);
    }
}

[TestClass]
public class McpSchemaInvalidationTests
{
    private static McpServerSummary Summary(string? fingerprint, string? id = "abc123def456") =>
        new() { ServerName = "adjutant", Fingerprint = fingerprint, ServerId = id };

    [TestMethod]
    public void SameFingerprintAndId_IsUnchanged() =>
        Assert.IsTrue(McpServersIndexedHandler.SurfaceUnchanged(Summary("f1"), Summary("f1")));

    [TestMethod]
    public void MovedFingerprint_IsAChange() =>
        Assert.IsFalse(McpServersIndexedHandler.SurfaceUnchanged(Summary("f1"), Summary("f2")));

    [TestMethod]
    public void UnknownFingerprint_IsTreatedAsAChange()
    {
        Assert.IsFalse(McpServersIndexedHandler.SurfaceUnchanged(Summary("f1"), Summary(null)));
        Assert.IsFalse(McpServersIndexedHandler.SurfaceUnchanged(Summary(null), Summary("f1")));
    }

    [TestMethod]
    public void NewServer_IsAChange() =>
        Assert.IsFalse(McpServersIndexedHandler.SurfaceUnchanged(null, Summary("f1")));

    [TestMethod]
    public void SameNameWithADifferentId_IsAChange() =>
        Assert.IsFalse(McpServersIndexedHandler.SurfaceUnchanged(Summary("f1", "aaaaaaaaaaaa"), Summary("f1", "bbbbbbbbbbbb")));
}
