using System.Text.Json;
using MiniRockBot.Bridge.Approvals;
using ModelContextProtocol.Protocol;

namespace MiniRockBot.Bridge.Tests;

[TestClass]
public sealed class ApprovalGateTests
{
    private static Tool With(ToolAnnotations? a, string name = "t") =>
        new() { Name = name, InputSchema = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone(), Annotations = a };

    private static Dictionary<string, object?> Args(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!.ToDictionary(p => p.Key, p => (object?)p.Value);

    [TestMethod]
    public void Effect_FollowsTheHints_AndTheSpecDefaults()
    {
        var settings = new McpServerSettings();
        Assert.AreEqual("read-only", ApprovalGate.Effect(With(new ToolAnnotations { ReadOnlyHint = true }), settings));
        Assert.AreEqual("writes", ApprovalGate.Effect(With(new ToolAnnotations { DestructiveHint = false }), settings));
        Assert.AreEqual("destructive", ApprovalGate.Effect(With(new ToolAnnotations { DestructiveHint = true }), settings));
        Assert.AreEqual("destructive", ApprovalGate.Effect(With(null), settings), "No hints: the spec says destructive.");
    }

    [TestMethod]
    public void Effect_Overrides_AndUntrustedHints()
    {
        var settings = new McpServerSettings
        {
            TrustAnnotations = false,
            ToolEffects = { ["search"] = "Read-Only", ["post"] = "writes", ["typo"] = "harmless" },
        };
        var readOnly = new ToolAnnotations { ReadOnlyHint = true };

        Assert.AreEqual("destructive", ApprovalGate.Effect(With(readOnly), settings), "untrusted hints count for nothing");
        Assert.AreEqual("read-only", ApprovalGate.Effect(With(null, "search"), settings));
        Assert.AreEqual("writes", ApprovalGate.Effect(With(readOnly, "post"), settings));
        Assert.AreEqual("destructive", ApprovalGate.Effect(With(readOnly, "typo"), settings), "an unknown value is the safest one");
    }

    [TestMethod]
    [DataRow("*@example.com", "dana@Example.com", true)]
    [DataRow("*@example.com", "dana@example.com.evil.net", false)]
    [DataRow("a?c", "abc", true)]
    [DataRow("a.c", "abc", false)]
    [DataRow("[x]", "[x]", true)]
    [DataRow("exact", "exact\nmore", false)]
    public void Glob_IsAnchored_AndOnlyStarAndQuestionMarkAreSpecial(string pattern, string text, bool matches) =>
        Assert.AreEqual(matches, ApprovalGate.Glob(pattern, text));

    [TestMethod]
    public void Match_NeedsServerToolAndEveryNamedArgument()
    {
        var rules = new List<AutonomyRule>
        {
            new() { Name = "team mail", Server = "mail", Tool = "send_email", Arguments = { ["to"] = "*@example.com" } },
            new() { Name = "labels", Server = "mail", Tool = "*", Arguments = { ["count"] = "1" } },
        };

        Assert.AreEqual("team mail", ApprovalGate.Match(rules, "Mail", "send_email", Args("""{"to":"pat@example.com","body":"x"}"""))?.Name);
        Assert.IsNull(ApprovalGate.Match(rules, "mail", "send_email", Args("""{"to":"pat@elsewhere.com"}""")));
        Assert.IsNull(ApprovalGate.Match(rules, "mail", "send_email", Args("{}")), "a named argument must be there");
        Assert.IsNull(ApprovalGate.Match(rules, "calendar", "send_email", Args("""{"to":"pat@example.com"}""")));
        Assert.AreEqual("labels", ApprovalGate.Match(rules, "mail", "label", Args("""{"count":1}"""))?.Name, "a number matches as its JSON");
        Assert.IsNull(ApprovalGate.Match(rules, "mail", "label", Args("""{"count":12}""")));

        var loose = new List<AutonomyRule> { new() { Server = "mail", Tool = "send_email", Arguments = { ["to"] = "*pat@example.com*" } } };
        Assert.IsNull(ApprovalGate.Match(loose, "mail", "send_email", Args("""{"to":["evil@x.net","pat@example.com"]}""")),
            "a list is not one value");
        var any = new List<AutonomyRule> { new() { Server = "mail", Tool = "send_email", Arguments = { ["to"] = "*" } } };
        Assert.IsNotNull(ApprovalGate.Match(any, "mail", "send_email", Args("""{"to":["a@x.net"]}""")));
    }

    [TestMethod]
    public void ProposeRule_IsThePatternTheUserKeptApproving()
    {
        var approved = new List<IReadOnlyDictionary<string, object?>>
        {
            Args("""{"to":"dana@example.com","subject":"Lunch","body":"x"}"""),
            Args("""{"to":"pat@example.com","subject":"Standup","body":"a"}"""),
            Args("""{"to":"pat@example.com","subject":"Standup","body":"b"}"""),
            Args("""{"to":"pat@example.com","subject":"Standup","body":"c"}"""),
        };

        var (rule, count) = ApprovalGate.ProposeRule("mail", "send_email", approved[^1], approved, 3)!.Value;

        Assert.AreEqual(("mail", "send_email", 3), (rule.Server, rule.Tool, count));
        CollectionAssert.AreEquivalent(new[] { "subject", "to" }, rule.Arguments.Keys.ToArray(), "the body changed every time");
        Assert.AreEqual("pat@example.com", rule.Arguments["to"]);
    }

    [TestMethod]
    public void ProposeRule_NeverProposesAnyArguments_ForATool_ThatHadThem()
    {
        var approved = new List<IReadOnlyDictionary<string, object?>>
        {
            Args("""{"to":"dana@example.com"}"""),
            Args("""{"to":"pat@example.com"}"""),
            Args("""{"to":"*"}"""),
        };
        var bare = new List<IReadOnlyDictionary<string, object?>> { Args("{}"), Args("{}"), Args("{}") };

        Assert.IsNull(ApprovalGate.ProposeRule("mail", "send_email", approved[^1], approved, 3));
        Assert.IsNull(ApprovalGate.ProposeRule("mail", "send_email", approved[0], approved, 3));
        var (rule, count) = ApprovalGate.ProposeRule("cache", "refresh", bare[0], bare, 3)!.Value;
        Assert.AreEqual((0, 3), (rule.Arguments.Count, count));
    }

    [TestMethod]
    public void Redact_HidesSecretLookingValues()
    {
        var shown = ApprovalGate.Redact(Args("""{"to":"x","password":"p","apiKey":"k","Authorization":"Bearer t","access_token":"a","max_tokens":5}"""));

        Assert.AreEqual("x", ((JsonElement)shown["to"]!).GetString());
        Assert.AreEqual("[hidden]", shown["password"]);
        Assert.AreEqual("[hidden]", shown["apiKey"]);
        Assert.AreEqual("[hidden]", shown["Authorization"]);
        Assert.AreEqual("[hidden]", shown["access_token"]);
        Assert.AreEqual(5, ((JsonElement)shown["max_tokens"]!).GetInt32(), "not a secret");
    }
}
