// Ported from MarimerLLC/rockbot tests/RockBot.Agent.Tests/McpBridge/McpOAuthTokenStoreTests.cs at dee954a.
using Microsoft.Extensions.Logging.Abstractions;
using MiniRockBot.Bridge.Mcp;
using ModelContextProtocol.Authentication;

namespace MiniRockBot.Bridge.Tests;

/// <summary>The bridge's durable OAuth tokens (lesson 15).</summary>
[TestClass]
public sealed class McpOAuthTokenStoreTests
{
    private string _dir = null!;

    [TestInitialize]
    public void Setup() => _dir = Path.Combine(Path.GetTempPath(), "minirockbot-oauth-" + Guid.NewGuid().ToString("N"));

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* Best effort. */ }
    }

    private McpOAuthTokenStore NewStore() => new(_dir, NullLogger.Instance);

    private static McpServerSettings Server(string url = "https://srv/mcp", string? clientId = null) =>
        new() { Url = url, Auth = "oauth", OAuth = new McpOAuthSettings { ClientId = clientId } };

    private static TokenContainer Tokens(string access = "at", string refresh = "rt") => new()
    {
        TokenType = "Bearer",
        AccessToken = access,
        RefreshToken = refresh,
        ExpiresIn = 3600,
        ObtainedAt = DateTimeOffset.UtcNow,
        ClientId = "registered-client",
        AuthorizationServer = "https://as.example",
    };

    [TestMethod]
    public async Task StoredTokens_SurviveANewStore_WithTheClientRegistration()
    {
        await NewStore().CacheFor(Server(clientId: "c")).StoreTokensAsync(Tokens(), CancellationToken.None);

        var read = await NewStore().CacheFor(Server(clientId: "c")).GetTokensAsync(CancellationToken.None);

        Assert.AreEqual("at", read!.AccessToken);
        Assert.AreEqual("rt", read.RefreshToken);
        Assert.AreEqual("registered-client", read.ClientId);
        Assert.AreEqual("https://as.example", read.AuthorizationServer);

        var file = Directory.GetFiles(_dir).Single();
        StringAssert.Contains(File.ReadAllText(file), "\"version\": 1");
        if (!OperatingSystem.IsWindows())
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
    }

    [TestMethod]
    public void Key_FollowsTheServerAndClient_NotTheSpelling()
    {
        Assert.AreEqual(McpOAuthTokenStore.KeyFor(Server("https://SRV/mcp/", "c")), McpOAuthTokenStore.KeyFor(Server("https://srv/mcp", " c ")));
        Assert.AreNotEqual(McpOAuthTokenStore.KeyFor(Server(clientId: "c")), McpOAuthTokenStore.KeyFor(Server(clientId: "d")));
        Assert.AreNotEqual(McpOAuthTokenStore.KeyFor(Server(clientId: "c")), McpOAuthTokenStore.KeyFor(Server()), "a registered client is another client");
        Assert.AreNotEqual(McpOAuthTokenStore.KeyFor(Server()), McpOAuthTokenStore.KeyFor(Server("https://other/mcp")));
        Assert.DoesNotContain("srv", McpOAuthTokenStore.KeyFor(Server()), "the file name doesn't reveal the server");
    }

    [TestMethod]
    public async Task FreshCache_HidesTheOldSignIn_UntilItStoresItsOwn()
    {
        var store = NewStore();
        await store.CacheFor(Server()).StoreTokensAsync(Tokens("old"), CancellationToken.None);

        var fresh = store.FreshCacheFor(Server());
        Assert.IsNull(await fresh.GetTokensAsync(CancellationToken.None));

        await fresh.StoreTokensAsync(Tokens("new"), CancellationToken.None);
        Assert.AreEqual("new", (await fresh.GetTokensAsync(CancellationToken.None))!.AccessToken);
        Assert.AreEqual("new", (await store.CacheFor(Server()).GetTokensAsync(CancellationToken.None))!.AccessToken,
            "what a sign-in stores replaces the old tokens for every connection");
    }

    [TestMethod]
    public async Task UnreadableFile_IsSignedOut_AndKeptAside()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, McpOAuthTokenStore.KeyFor(Server()) + ".json");
        File.WriteAllText(path, "{ not json");

        var store = NewStore();
        Assert.IsNull(await store.CacheFor(Server()).GetTokensAsync(CancellationToken.None));
        Assert.IsFalse(await store.HasTokensAsync(Server()));
        Assert.IsTrue(File.Exists(path + ".corrupt"));
    }

    [TestMethod]
    public async Task Forget_DeletesTheFile_AndTheTokensInMemory()
    {
        var store = NewStore();
        await store.CacheFor(Server()).StoreTokensAsync(Tokens(), CancellationToken.None);

        await store.ForgetAsync(Server());

        Assert.IsFalse(await store.HasTokensAsync(Server()));
        Assert.IsEmpty(Directory.GetFiles(_dir));
        Assert.IsFalse(await NewStore().HasTokensAsync(Server()));
    }

    [TestMethod]
    public async Task ConcurrentReads_AllSeeTheTokens()
    {
        await NewStore().CacheFor(Server()).StoreTokensAsync(Tokens(), CancellationToken.None);
        var cache = NewStore().CacheFor(Server());

        var reads = await Task.WhenAll(Enumerable.Range(0, 32)
            .Select(_ => Task.Run(async () => await cache.GetTokensAsync(CancellationToken.None))));

        Assert.IsTrue(reads.All(t => t?.AccessToken == "at"));
    }
}
