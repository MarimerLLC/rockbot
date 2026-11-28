using RockBot.Agent.McpBridge;
using RockBot.Agent.McpBridge.ArgGuards;

namespace RockBot.Agent.Tests;

[TestClass]
public class McpBridgeServerConfigTests
{
    // ── NormalizeUrl ──────────────────────────────────────────────────────────

    [TestMethod]
    public void NormalizeUrl_NullOrEmpty_ReturnsEmpty()
    {
        Assert.AreEqual(string.Empty, McpBridgeServerConfig.NormalizeUrl(null));
        Assert.AreEqual(string.Empty, McpBridgeServerConfig.NormalizeUrl(""));
        Assert.AreEqual(string.Empty, McpBridgeServerConfig.NormalizeUrl("   "));
    }

    [TestMethod]
    public void NormalizeUrl_TrailingSlash_IsStripped()
    {
        Assert.AreEqual(
            McpBridgeServerConfig.NormalizeUrl("http://mcp-todo.rockbot.svc.cluster.local"),
            McpBridgeServerConfig.NormalizeUrl("http://mcp-todo.rockbot.svc.cluster.local/"));
    }

    [TestMethod]
    public void NormalizeUrl_AuthorityCase_IsIgnored()
    {
        Assert.AreEqual(
            McpBridgeServerConfig.NormalizeUrl("http://Mcp-Todo.Rockbot.Svc.Cluster.Local/"),
            McpBridgeServerConfig.NormalizeUrl("http://mcp-todo.rockbot.svc.cluster.local/"));
    }

    [TestMethod]
    public void NormalizeUrl_PathCase_IsPreserved()
    {
        // Path is case-sensitive in HTTP; do not collapse different paths into one identity.
        Assert.AreNotEqual(
            McpBridgeServerConfig.NormalizeUrl("http://host/PathOne"),
            McpBridgeServerConfig.NormalizeUrl("http://host/pathone"));
    }

    // ── CanonicalIdentity ─────────────────────────────────────────────────────

    [TestMethod]
    public void CanonicalIdentity_DiffersOnlyByName_AreEqual()
    {
        // Two entries registered under different names but pointing at the exact
        // same server with the same config must hash to the same identity — this
        // is the whole point of dedup.
        var a = new McpBridgeServerConfig { Type = "sse", Url = "http://mcp-todo/" };
        var b = new McpBridgeServerConfig { Type = "sse", Url = "http://mcp-todo/" };

        Assert.AreEqual(a.CanonicalIdentity(), b.CanonicalIdentity());
    }

    [TestMethod]
    public void CanonicalIdentity_UrlDiffersIgnoringTrailingSlashAndCase_AreEqual()
    {
        var a = new McpBridgeServerConfig { Type = "sse", Url = "http://Mcp-Todo/" };
        var b = new McpBridgeServerConfig { Type = "sse", Url = "http://mcp-todo" };

        Assert.AreEqual(a.CanonicalIdentity(), b.CanonicalIdentity());
    }

    [TestMethod]
    public void CanonicalIdentity_DifferentUrls_AreDifferent()
    {
        var a = new McpBridgeServerConfig { Type = "sse", Url = "http://host-a/" };
        var b = new McpBridgeServerConfig { Type = "sse", Url = "http://host-b/" };

        Assert.AreNotEqual(a.CanonicalIdentity(), b.CanonicalIdentity());
    }

    [TestMethod]
    public void CanonicalIdentity_DifferentHeaders_AreDifferent()
    {
        // Same URL but different auth headers — NOT a duplicate. This is the
        // staging-vs-helm-seed scenario: auth-bearing entry must not be collapsed
        // with an unauthenticated seed.
        var a = new McpBridgeServerConfig { Type = "sse", Url = "http://host/" };
        var b = new McpBridgeServerConfig
        {
            Type = "sse",
            Url = "http://host/",
            Headers = { ["X-Api-Key"] = "secret" }
        };

        Assert.AreNotEqual(a.CanonicalIdentity(), b.CanonicalIdentity());
    }

    [TestMethod]
    public void CanonicalIdentity_SameHeadersDifferentCase_AreEqual()
    {
        var a = new McpBridgeServerConfig
        {
            Type = "sse",
            Url = "http://host/",
            Headers = { ["X-Api-Key"] = "secret" }
        };
        var b = new McpBridgeServerConfig
        {
            Type = "sse",
            Url = "http://host/",
            Headers = { ["x-api-key"] = "secret" }
        };

        Assert.AreEqual(a.CanonicalIdentity(), b.CanonicalIdentity());
    }

    [TestMethod]
    public void CanonicalIdentity_DifferentHeaderValues_AreDifferent()
    {
        // Same header name, different secret — different credentials, keep both.
        var a = new McpBridgeServerConfig
        {
            Type = "sse",
            Url = "http://host/",
            Headers = { ["X-Api-Key"] = "secret-1" }
        };
        var b = new McpBridgeServerConfig
        {
            Type = "sse",
            Url = "http://host/",
            Headers = { ["X-Api-Key"] = "secret-2" }
        };

        Assert.AreNotEqual(a.CanonicalIdentity(), b.CanonicalIdentity());
    }

    [TestMethod]
    public void CanonicalIdentity_DifferentTransportMode_AreDifferent()
    {
        var a = new McpBridgeServerConfig { Type = "sse", Url = "http://host/", TransportMode = "sse" };
        var b = new McpBridgeServerConfig { Type = "sse", Url = "http://host/", TransportMode = "streamable-http" };

        Assert.AreNotEqual(a.CanonicalIdentity(), b.CanonicalIdentity());
    }

    [TestMethod]
    public void CanonicalIdentity_DefaultTransportMode_MatchesAuto()
    {
        // "auto" is the default; an entry written without TransportMode should equal one with "auto".
        var a = new McpBridgeServerConfig { Type = "sse", Url = "http://host/" };
        var b = new McpBridgeServerConfig { Type = "sse", Url = "http://host/", TransportMode = "auto" };

        Assert.AreEqual(a.CanonicalIdentity(), b.CanonicalIdentity());
    }

    [TestMethod]
    public void CanonicalIdentity_HeaderOrder_DoesNotAffectIdentity()
    {
        var a = new McpBridgeServerConfig
        {
            Type = "sse",
            Url = "http://host/",
            Headers = { ["A"] = "1", ["B"] = "2" }
        };
        var b = new McpBridgeServerConfig
        {
            Type = "sse",
            Url = "http://host/",
            Headers = { ["B"] = "2", ["A"] = "1" }
        };

        Assert.AreEqual(a.CanonicalIdentity(), b.CanonicalIdentity());
    }

    // ── Auth profile ──────────────────────────────────────────────────────────

    [TestMethod]
    public void CanonicalIdentity_AuthProfile_DifferentiatesFromUnauthenticated()
    {
        // Same URL, but one carries an auth profile — must not be deduped against
        // the other, since they call as different identities even at the same endpoint.
        var unauth = new McpBridgeServerConfig { Type = "streamable-http", Url = "https://srv/" };
        var auth = new McpBridgeServerConfig
        {
            Type = "streamable-http",
            Url = "https://srv/",
            Auth = new McpServerAuthConfig { Profile = "workiq" }
        };

        Assert.AreNotEqual(unauth.CanonicalIdentity(), auth.CanonicalIdentity());
    }

    [TestMethod]
    public void CanonicalIdentity_DifferentAuthProfiles_AreDifferent()
    {
        // Same URL, different identities. Both registrations must be kept.
        var a = new McpBridgeServerConfig
        {
            Type = "streamable-http",
            Url = "https://srv/",
            Auth = new McpServerAuthConfig { Profile = "workiq" }
        };
        var b = new McpBridgeServerConfig
        {
            Type = "streamable-http",
            Url = "https://srv/",
            Auth = new McpServerAuthConfig { Profile = "github" }
        };

        Assert.AreNotEqual(a.CanonicalIdentity(), b.CanonicalIdentity());
    }

    [TestMethod]
    public void CanonicalIdentity_SameAuthProfile_CaseInsensitive_AreEqual()
    {
        var a = new McpBridgeServerConfig
        {
            Type = "streamable-http",
            Url = "https://srv/",
            Auth = new McpServerAuthConfig { Profile = "WorkIQ" }
        };
        var b = new McpBridgeServerConfig
        {
            Type = "streamable-http",
            Url = "https://srv/",
            Auth = new McpServerAuthConfig { Profile = "workiq" }
        };

        Assert.AreEqual(a.CanonicalIdentity(), b.CanonicalIdentity());
    }

    // ── OAuth (#738) ──────────────────────────────────────────────────────────

    private static McpBridgeServerConfig OAuthEntry(string? clientId) => new()
    {
        Type = "streamable-http",
        Url = "https://srv/",
        Auth = new McpServerAuthConfig { OAuth = new McpServerOAuthConfig { ClientId = clientId } }
    };

    [TestMethod]
    public void CanonicalIdentity_OAuth_DifferentiatesFromUnauthenticated_AndByClient()
    {
        var unauth = new McpBridgeServerConfig { Type = "streamable-http", Url = "https://srv/" };

        Assert.AreNotEqual(unauth.CanonicalIdentity(), OAuthEntry(null).CanonicalIdentity());
        Assert.AreNotEqual(OAuthEntry("a").CanonicalIdentity(), OAuthEntry("b").CanonicalIdentity());
        Assert.AreEqual(OAuthEntry("a").CanonicalIdentity(), OAuthEntry(" a ").CanonicalIdentity());
    }

    [TestMethod]
    public void CanonicalIdentity_OAuth_DistinguishesClientMetadataDocuments()
    {
        static McpBridgeServerConfig Cimd(string url) => new()
        {
            Type = "streamable-http",
            Url = "https://srv/",
            Auth = new McpServerAuthConfig { OAuth = new McpServerOAuthConfig { ClientMetadataDocumentUri = url } }
        };

        // Different clients at one server: not duplicates, so dedup must keep both.
        Assert.AreNotEqual(Cimd("https://a.example/client.json").CanonicalIdentity(),
            Cimd("https://b.example/client.json").CanonicalIdentity());
    }

    [TestMethod]
    public void EffectiveClientIdentity_IsTheClientId_ThenTheMetadataDocument()
    {
        Assert.AreEqual("abc", new McpServerOAuthConfig { ClientId = " abc ", ClientMetadataDocumentUri = "https://a/c.json" }.EffectiveClientIdentity());
        Assert.AreEqual("https://a/c.json", new McpServerOAuthConfig { ClientMetadataDocumentUri = "https://a/c.json" }.EffectiveClientIdentity());
        Assert.IsNull(new McpServerOAuthConfig().EffectiveClientIdentity());
    }

    [TestMethod]
    public void CredentialIdentity_ChangesWithHeadersAndAuth_NotWithPolicy()
    {
        McpBridgeServerConfig Entry() => new() { Type = "http", Url = "https://srv/", Headers = { ["Authorization"] = "Bearer pat" } };

        var withFilter = Entry();
        withFilter.DeniedTools = ["x"];
        Assert.AreEqual(Entry().CredentialIdentity(), withFilter.CredentialIdentity());

        var otherPat = Entry();
        otherPat.Headers["Authorization"] = "Bearer other";
        Assert.AreNotEqual(Entry().CredentialIdentity(), otherPat.CredentialIdentity());

        var oauth = Entry();
        oauth.Headers.Clear();
        oauth.Auth = new McpServerAuthConfig { OAuth = new McpServerOAuthConfig() };
        Assert.AreNotEqual(Entry().CredentialIdentity(), oauth.CredentialIdentity());
    }

    [TestMethod]
    public void CanonicalIdentity_ProfileEntry_IsUnchangedByTheOAuthSupport()
    {
        // Existing entries keep the identity (and so the persisted id hash) they had.
        var entry = new McpBridgeServerConfig
        {
            Type = "streamable-http",
            Url = "https://srv/",
            Auth = new McpServerAuthConfig { Profile = "workiq" }
        };

        StringAssert.EndsWith(entry.CanonicalIdentity(), "workiq");
    }

    [TestMethod]
    public void AuthValidate_RequiresOAuth_AndRefusesTheRemovedProfile()
    {
        Assert.IsNull(new McpServerAuthConfig { OAuth = new McpServerOAuthConfig() }.Validate());
        Assert.IsNull(new McpServerAuthConfig { Profile = " ", OAuth = new McpServerOAuthConfig() }.Validate());
        Assert.IsNotNull(new McpServerAuthConfig().Validate());
        // Profiles existed only for the removed Work IQ token provider. An entry that still sets
        // one is refused rather than connected without the auth the operator declared.
        StringAssert.Contains(new McpServerAuthConfig { Profile = "workiq" }.Validate(), "no longer supported");
        StringAssert.Contains(
            new McpServerAuthConfig { Profile = "workiq", OAuth = new McpServerOAuthConfig() }.Validate(),
            "no longer supported");
    }

    [TestMethod]
    public void AuthValidate_RejectsARelativeClientMetadataDocument()
    {
        static string? Validate(string cimd) =>
            new McpServerAuthConfig { OAuth = new McpServerOAuthConfig { ClientMetadataDocumentUri = cimd } }.Validate();

        // "/client.json" is the case that differs by platform: Linux parses it as file:///client.json.
        foreach (var bad in new[] { "/client.json", "client.json", "file:///client.json", "http://rockbot.example/client.json" })
            StringAssert.Contains(Validate(bad), "clientMetadataDocumentUri", bad);

        Assert.IsNull(Validate("https://rockbot.example/oauth/client.json"));
    }

    [TestMethod]
    public void OAuthBlock_ReadsFromMcpJson()
    {
        var json = """
            { "mcpServers": { "tasks": { "type": "http", "url": "https://srv/mcp",
              "auth": { "oauth": { "clientId": "abc", "clientSecret": "${TASKS_SECRET}", "scopes": ["tasks.read"] } } } } }
            """;

        var config = System.Text.Json.JsonSerializer.Deserialize<McpBridgeConfig>(json,
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        var oauth = config.McpServers["tasks"].Auth!.OAuth!;
        Assert.AreEqual("abc", oauth.ClientId);
        Assert.AreEqual("${TASKS_SECRET}", oauth.ClientSecret);
        CollectionAssert.AreEqual(new[] { "tasks.read" }, oauth.Scopes);
        Assert.IsNull(config.McpServers["tasks"].Auth!.Validate());
    }

    [TestMethod]
    public void CanonicalIdentity_DiffersOnlyByArgGuards_AreEqual()
    {
        // Pins the exclusion: argGuards are policy about how the server is invoked,
        // not which server it is (same rationale as Attachments). A guard-bearing
        // entry and a guard-free clone of the same server must dedup together.
        var a = new McpBridgeServerConfig { Type = "sse", Url = "https://srv/" };
        var b = new McpBridgeServerConfig
        {
            Type = "sse",
            Url = "https://srv/",
            ArgGuards =
            [
                new McpArgGuardConfig { Handler = "path-prefix", Tools = ["download_file"] }
            ]
        };

        Assert.AreEqual(a.CanonicalIdentity(), b.CanonicalIdentity());
    }

    // ── Ownership (#603) ──────────────────────────────────────────────────────

    private static McpBridgeServerConfig AgentRegistered() => WithOrigin(McpBridgeServerConfig.AgentOrigin);

    private static McpBridgeServerConfig WithOrigin(string origin) =>
        new() { Type = "http", Url = "https://srv/mcp", Origin = origin };

    [TestMethod]
    public void IsAgentOwned_OnlyForAnEntryTheAgentRegistered()
    {
        Assert.IsTrue(AgentRegistered().IsAgentOwned());
        Assert.IsTrue(WithOrigin("AGENT").IsAgentOwned(), "Origin is case-insensitive.");
        Assert.IsFalse(new McpBridgeServerConfig { Type = "http", Url = "https://srv/mcp" }.IsAgentOwned(),
            "No origin means the operator's: seeded, hand-written, or from before #603.");
        Assert.IsFalse(WithOrigin("operator").IsAgentOwned());
    }

    public static IEnumerable<object[]> OperatorPolicies() =>
    [
        ["allowedTools", (Action<McpBridgeServerConfig>)(c => c.AllowedTools = ["search"])],
        ["deniedTools", (Action<McpBridgeServerConfig>)(c => c.DeniedTools = ["delete"])],
        ["headers", (Action<McpBridgeServerConfig>)(c => c.Headers = new() { ["X-Api-Key"] = "${KEY}" })],
        ["auth", (Action<McpBridgeServerConfig>)(c => c.Auth = new McpServerAuthConfig { OAuth = new McpServerOAuthConfig() })],
        ["argGuards", (Action<McpBridgeServerConfig>)(c => c.ArgGuards = [new McpArgGuardConfig { Handler = "path-prefix" }])],
        ["elicitation", (Action<McpBridgeServerConfig>)(c => c.Elicitation = new RockBot.Tools.Mcp.Elicitation.McpElicitationConfig { Mode = "off" })],
        ["attachments", (Action<McpBridgeServerConfig>)(c => c.Attachments = new RockBot.Agent.McpBridge.Attachments.AttachmentManifest())],
        ["toolTimeoutMs", (Action<McpBridgeServerConfig>)(c => c.ToolTimeoutMs = 5_000)],
        ["transportMode", (Action<McpBridgeServerConfig>)(c => c.TransportMode = "sse")],
        ["subscriptions", (Action<McpBridgeServerConfig>)(c => c.Subscriptions = true)],
        ["structuredContent", (Action<McpBridgeServerConfig>)(c => c.StructuredContent = false)],
    ];

    [TestMethod]
    [DynamicData(nameof(OperatorPolicies))]
    public void IsAgentOwned_False_OnceTheOperatorAddsPolicy(string field, Action<McpBridgeServerConfig> addPolicy)
    {
        // The operator gave a server the agent registered some policy. The agent must not be able
        // to shed it by unregistering and registering again, so the entry is the operator's now.
        var config = AgentRegistered();
        addPolicy(config);

        Assert.IsTrue(config.HasOperatorPolicy(), field);
        Assert.IsFalse(config.IsAgentOwned(), field);
    }

    [TestMethod]
    public void CanonicalIdentity_DiffersOnlyByToolTimeout_AreEqual()
    {
        // Tool timeout is invocation policy, not server identity.
        // Different timeout budgets must not create duplicate registrations
        // for the same underlying MCP server.
        var a = new McpBridgeServerConfig
        {
            Type = "sse",
            Url = "https://srv/"
        };

        var b = new McpBridgeServerConfig
        {
            Type = "sse",
            Url = "https://srv/",
            ToolTimeoutMs = 900_000
        };

        Assert.AreEqual(
            a.CanonicalIdentity(),
            b.CanonicalIdentity());
    }
}
