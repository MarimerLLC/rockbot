// Ported from MarimerLLC/rockbot tests/RockBot.Agent.Tests/McpBridge/McpOAuthEndToEndTests.cs at dee954a.
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using MiniRockBot.Bridge.Mcp;

namespace MiniRockBot.Bridge.Tests;

/// <summary>
/// MCP OAuth sign-in against a fake authorization server (audit lessons 11–16): the bridge says a
/// server needs the user, the Host starts a sign-in and relays the browser's redirect, and the
/// bridge connects, keeps and refreshes the tokens.
/// </summary>
[TestClass]
public sealed class McpOAuthTests
{
    private const string HostToken = "host-token";
    private const string RedirectUri = "http://127.0.0.1:5295/mcp-oauth/callback";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private FakeOAuthServer _auth = null!;
    private McpHarness _server = null!;
    private LiveConfig _config = null!;
    private string _data = null!;
    private WebApplicationFactory<Program>? _bridge;
    private HttpClient _http = null!;

    [TestInitialize]
    public async Task Init()
    {
        _auth = new FakeOAuthServer();
        _server = new McpHarness { Configure = _auth.Mount };
        await _server.StartAsync();
        _data = Path.Combine(Path.GetTempPath(), "minirockbot-oauth-e2e-" + Guid.NewGuid().ToString("N"));
        _config = new LiveConfig();
        _config.Set("Bridge:ReconnectSweepSeconds", "1");
        _config.Set("Bridge:DataDirectory", _data);
        _config.Set("Bridge:Servers:notes:Url", _server.Url);
        _config.Set("Bridge:Servers:notes:TimeoutSeconds", "10");
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        _bridge?.Dispose();
        await _server.DisposeAsync();
        try { Directory.Delete(_data, recursive: true); } catch { /* Best effort. */ }
    }

    private void UseOAuth(string? clientId = FakeOAuthServer.ClientId)
    {
        _config.Set("Bridge:Servers:notes:Auth", "oauth");
        if (clientId is not null)
            _config.Set("Bridge:Servers:notes:OAuth:ClientId", clientId);
    }

    private void StartBridge()
    {
        _bridge = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Bridge:HostToken", HostToken);
            b.ConfigureAppConfiguration((_, c) => c.Add(_config));
        });
        _http = _bridge.CreateClient();
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", HostToken);
    }

    private void RestartBridge()
    {
        _bridge!.Dispose();
        StartBridge();
    }

    private async Task<McpCallResponse> CallAsync(string tool = "read_notes")
    {
        using var response = await _http.PostAsJsonAsync("/mcp/call", new { server = "notes", tool, session = "s1" });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<McpCallResponse>())!;
    }

    private async Task<McpServerView> SearchViewAsync()
    {
        using var response = await _http.PostAsJsonAsync("/mcp/search", new { query = "" });
        return (await response.Content.ReadFromJsonAsync<McpSearchResponse>())!.Servers.Single();
    }

    private async Task<McpSignInServer?> ListedAsync() =>
        (await _http.GetFromJsonAsync<List<McpSignInServer>>("/mcp/signin"))!.SingleOrDefault();

    private async Task<McpSignInStart> StartSignInAsync(string server = "notes")
    {
        using var response = await _http.PostAsJsonAsync("/mcp/signin/start", new { server, redirectUri = RedirectUri });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<McpSignInStart>())!;
    }

    /// <summary>Does what the user's browser does: opens the authorization URL and returns where it was sent back to.</summary>
    private static async Task<Uri> FollowInBrowserAsync(string authorizationUrl)
    {
        using var browser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var response = await browser.GetAsync(authorizationUrl);
        Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode, await response.Content.ReadAsStringAsync());
        return response.Headers.Location!;
    }

    private static McpSignInCallback CallbackFrom(Uri redirect)
    {
        var query = HttpUtility.ParseQueryString(redirect.Query);
        return new McpSignInCallback(query["state"], query["code"], query["iss"], null, null);
    }

    private async Task<McpSignInOutcome> DeliverAsync(McpSignInCallback callback)
    {
        using var response = await _http.PostAsJsonAsync("/mcp/signin/callback", callback);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<McpSignInOutcome>())!;
    }

    private async Task SignInAsync()
    {
        var start = await StartSignInAsync();
        Assert.IsNull(start.Error, start.Error);
        var outcome = await DeliverAsync(CallbackFrom(await FollowInBrowserAsync(start.AuthorizationUrl!)));
        Assert.IsTrue(outcome.SignedIn, outcome.Message);
    }

    private async Task Until(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Timed out waiting until {what}.");
            await Task.Delay(100);
        }
    }

    private static string Text(McpCallResponse response) => string.Join("\n", response.Content.Select(c => c.Text));

    [TestMethod]
    public async Task WithoutTokens_TheServerNeedsSignIn_AndNothingIsAsked()
    {
        UseOAuth();
        StartBridge();

        await Until(async () => (await SearchViewAsync()).Error?.Contains("minirockbot signin notes") == true, "search says how to sign in");
        var response = await CallAsync();

        Assert.AreEqual("sign-in-required", response.Error);
        StringAssert.Contains(Text(response), "needs the user to sign in");
        Assert.AreEqual("sign-in-required", (await ListedAsync())!.State);
        // Lesson 12: no registration, no authorization, until the user starts a sign-in.
        Assert.IsEmpty(_auth.AuthorizeRedirects);
        Assert.AreEqual(0, _auth.CodeGrants);
    }

    [TestMethod]
    public async Task SignIn_ConnectsTheServer_AndItsToolsWork()
    {
        UseOAuth();
        StartBridge();

        var start = await StartSignInAsync();
        Assert.IsNull(start.Error, start.Error);
        StringAssert.StartsWith(start.AuthorizationUrl, $"http://127.0.0.1:{_server.Port}/authorize");
        var redirect = await FollowInBrowserAsync(start.AuthorizationUrl!);
        Assert.AreEqual(RedirectUri, redirect.GetLeftPart(UriPartial.Path), "the browser comes back to the Host");

        var outcome = await DeliverAsync(CallbackFrom(redirect));
        Assert.IsTrue(outcome.SignedIn, outcome.Message);
        Assert.AreEqual(1, _auth.CodeGrants);

        var response = await CallAsync();
        Assert.IsFalse(response.IsError, Text(response));
        Assert.AreEqual("note one", Text(response));
        var listed = (await ListedAsync())!;
        Assert.AreEqual("signed-in", listed.State);
        Assert.IsTrue(listed.Connected);

        // The tokens are on disk, owner-only, and the file name doesn't name the server.
        var files = Directory.GetFiles(Path.Combine(_data, "oauth"), "*.json");
        Assert.HasCount(1, files);
        Assert.DoesNotContain("127.0.0.1", Path.GetFileName(files[0]));
        if (!OperatingSystem.IsWindows())
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(files[0]));
    }

    [TestMethod]
    public async Task SlowUser_StillSignsIn_WithOneAuthorization()
    {
        // Lesson 11: nothing in the sign-in may time out or retry while a person is at the sign-in
        // page; the SDK's 5-second server/discover probe once fell back to initialize mid-wait.
        UseOAuth();
        StartBridge();
        var start = await StartSignInAsync();

        await Task.Delay(TimeSpan.FromSeconds(7));
        Assert.AreEqual("pending", (await ListedAsync())!.State);

        var outcome = await DeliverAsync(CallbackFrom(await FollowInBrowserAsync(start.AuthorizationUrl!)));
        Assert.IsTrue(outcome.SignedIn, outcome.Message);
        Assert.HasCount(1, _auth.AuthorizeRedirects, "one authorization, not one per retry");
        Assert.IsFalse((await CallAsync()).IsError);
    }

    [TestMethod]
    public async Task SignedIn_SurvivesARestart_WithoutAskingAgain()
    {
        UseOAuth();
        StartBridge();
        await SignInAsync();

        RestartBridge();

        await Until(async () => (await SearchViewAsync()).Connected, "the server is connected again");
        var response = await CallAsync();
        Assert.IsFalse(response.IsError, Text(response));
        Assert.AreEqual(1, _auth.CodeGrants, "no second sign-in");
    }

    [TestMethod]
    public async Task ExpiredAccessToken_IsRefreshed_Transparently()
    {
        UseOAuth();
        StartBridge();
        await SignInAsync();

        _auth.ExpireAccessTokens();

        var response = await CallAsync();
        Assert.IsFalse(response.IsError, Text(response));
        Assert.IsGreaterThanOrEqualTo(1, _auth.RefreshGrants, "the refresh token was used");
    }

    [TestMethod]
    public async Task RevokedGrant_NeedsSignIn_WithoutRetryingTheRefresh_AndASignInRecovers()
    {
        UseOAuth();
        StartBridge();
        await SignInAsync();

        _auth.RevokeAll();
        var response = await CallAsync();
        Assert.AreEqual("sign-in-required", response.Error, Text(response));

        // The signed-out connection is dropped, and neither calls nor the sweep retry the refused refresh token.
        var refreshes = _auth.RefreshGrants;
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.AreEqual("sign-in-required", (await CallAsync()).Error);
        var listed = (await ListedAsync())!;
        Assert.IsFalse(listed.Connected);
        Assert.AreEqual("sign-in-required", listed.State);
        Assert.AreEqual(refreshes, _auth.RefreshGrants);

        await SignInAsync();
        Assert.IsFalse((await CallAsync()).IsError);
    }

    [TestMethod]
    public async Task RefreshThatFailedWhileTheAuthorizationServerWasDown_IsTriedAgainLater()
    {
        UseOAuth();
        _config.Set("Bridge:SignedOutRetryMinutes", "0.05");
        StartBridge();
        await SignInAsync();

        _auth.ExpireAccessTokens();
        _auth.TokenEndpointDown = true;
        Assert.AreEqual("sign-in-required", (await CallAsync()).Error);

        _auth.TokenEndpointDown = false;
        await Until(async () => (await ListedAsync())!.Connected, "the slow retry reconnects with the stored refresh token");
        Assert.IsFalse((await CallAsync()).IsError);
        Assert.AreEqual(1, _auth.CodeGrants, "no new sign-in");
    }

    [TestMethod]
    public async Task DynamicRegistration_HappensOnlyForTheSignIn_AndIsKeptWithTheTokens()
    {
        UseOAuth(clientId: null);
        StartBridge();
        // Until the first connect attempt, the server is only "unavailable".
        await Until(async () => (await SearchViewAsync()).Error?.Contains("minirockbot signin notes") == true, "search says how to sign in");
        Assert.AreEqual("sign-in-required", (await CallAsync()).Error);
        RestartBridge();
        await Until(async () => (await SearchViewAsync()).Error?.Contains("minirockbot signin notes") == true, "search says how to sign in");
        Assert.AreEqual("sign-in-required", (await CallAsync()).Error);
        Assert.AreEqual(0, _auth.Registrations);

        await SignInAsync();
        Assert.AreEqual(1, _auth.Registrations);
        Assert.IsFalse((await CallAsync()).IsError);

        // A restart refreshes with the registered client, without registering again. Expired
        // first: otherwise the new bridge can connect with the stored access token, and never refresh.
        _auth.ExpireAccessTokens();
        RestartBridge();
        await Until(async () => (await SearchViewAsync()).Connected, "the server is connected again");
        var response = await CallAsync();
        Assert.IsFalse(response.IsError, Text(response));
        Assert.AreEqual(1, _auth.Registrations);
        Assert.IsGreaterThanOrEqualTo(1, _auth.RefreshGrants);
    }

    [TestMethod]
    public async Task SwitchingFromAStaticTokenToOAuth_StopsUsingTheToken()
    {
        // Lesson 13: a connection never outlives the credentials it was made with.
        _auth.AcceptStaticToken("pat-1");
        _config.Set("Bridge:Servers:notes:Headers:Authorization", "Bearer pat-1");
        StartBridge();
        await Until(async () => (await SearchViewAsync()).Connected, "connected with the static token");
        Assert.IsFalse((await CallAsync()).IsError);

        _config.RemovePrefix("Bridge:Servers:notes:Headers");
        UseOAuth();
        _config.Reload();

        await Until(async () => !(await SearchViewAsync()).Connected, "the token's connection is retired");
        Assert.AreEqual("sign-in-required", (await CallAsync()).Error);
        await SignInAsync();
        Assert.IsFalse((await CallAsync()).IsError);
    }

    [TestMethod]
    public async Task SignInWhoseConnectFails_SaysSo_AndTheSweepConnectsLater()
    {
        UseOAuth();
        StartBridge();
        _auth.Unavailable = true;

        var start = await StartSignInAsync();
        var outcome = await DeliverAsync(CallbackFrom(await FollowInBrowserAsync(start.AuthorizationUrl!)));

        Assert.IsFalse(outcome.SignedIn);
        StringAssert.Contains(outcome.Message, "keeps retrying");
        Assert.AreEqual("signed-in", (await ListedAsync())!.State, "the tokens are good");

        _auth.Unavailable = false;
        await Until(async () => (await ListedAsync())!.Connected, "the sweep connects it");
        Assert.IsFalse((await CallAsync()).IsError);
    }

    [TestMethod]
    public async Task SignIn_TheUserNeverFinishes_Expires()
    {
        // Found live: the SDK hands the callback its own token, so the sign-in's timeout must end the wait itself.
        UseOAuth();
        _config.Set("Bridge:SignInMinutes", "0.05");
        StartBridge();
        var start = await StartSignInAsync();

        await Until(async () => (await ListedAsync())!.State != "pending", "the sign-in ends");

        var listed = (await ListedAsync())!;
        Assert.AreEqual("sign-in-required", listed.State);
        StringAssert.Contains(listed.Message, "wasn't finished within");
        var late = await DeliverAsync(CallbackFrom(await FollowInBrowserAsync(start.AuthorizationUrl!)));
        Assert.IsFalse(late.SignedIn);
        StringAssert.Contains(late.Message, "matches no sign-in");
    }

    [TestMethod]
    public async Task RemovingTheServer_CancelsItsSignIn()
    {
        UseOAuth();
        StartBridge();
        var start = await StartSignInAsync();

        _config.RemovePrefix("Bridge:Servers:notes");
        _config.Reload();

        await Until(async () => (await ListedAsync()) is null, "the server is gone");
        var late = await DeliverAsync(CallbackFrom(await FollowInBrowserAsync(start.AuthorizationUrl!)));
        Assert.IsFalse(late.SignedIn);
        Assert.AreEqual(0, _auth.CodeGrants, "the code was never exchanged");
    }

    [TestMethod]
    public async Task RefusedConsent_FailsTheSignIn_WithTheReason()
    {
        UseOAuth();
        StartBridge();
        var start = await StartSignInAsync();
        var state = HttpUtility.ParseQueryString(new Uri(start.AuthorizationUrl!).Query)["state"];

        var outcome = await DeliverAsync(new McpSignInCallback(state, null, null, "access_denied", "The user said no"));

        Assert.IsFalse(outcome.SignedIn);
        StringAssert.Contains(outcome.Message, "access_denied");
        StringAssert.Contains(outcome.Message, "The user said no");
        Assert.AreEqual("sign-in-required", (await ListedAsync())!.State);
    }

    [TestMethod]
    public async Task CallbackForNoSignIn_IsIgnored()
    {
        UseOAuth();
        StartBridge();
        var start = await StartSignInAsync();

        var outcome = await DeliverAsync(new McpSignInCallback("forged", "abc", null, null, null));

        Assert.IsFalse(outcome.SignedIn);
        StringAssert.Contains(outcome.Message, "matches no sign-in");
        Assert.AreEqual("pending", (await ListedAsync())!.State, "the real sign-in goes on");
        Assert.IsTrue((await DeliverAsync(CallbackFrom(await FollowInBrowserAsync(start.AuthorizationUrl!)))).SignedIn);
    }

    [TestMethod]
    public async Task NewSignIn_ReplacesTheOneUnderWay()
    {
        UseOAuth();
        StartBridge();

        var first = await StartSignInAsync();
        var second = await StartSignInAsync();

        // The first tab's redirect now goes nowhere; the second's completes.
        var stale = await DeliverAsync(CallbackFrom(await FollowInBrowserAsync(first.AuthorizationUrl!)));
        Assert.IsFalse(stale.SignedIn);
        var outcome = await DeliverAsync(CallbackFrom(await FollowInBrowserAsync(second.AuthorizationUrl!)));
        Assert.IsTrue(outcome.SignedIn, outcome.Message);
        Assert.AreEqual(1, _auth.CodeGrants);
    }

    [TestMethod]
    public async Task SignIn_ToAnUnknownOrPlainServer_IsRefused()
    {
        StartBridge();

        StringAssert.Contains((await StartSignInAsync("nope")).Error, "no MCP server 'nope'");
        StringAssert.Contains((await StartSignInAsync()).Error, "doesn't use OAuth");
        Assert.IsEmpty(await _http.GetFromJsonAsync<List<McpSignInServer>>("/mcp/signin") ?? []);
    }

    [TestMethod]
    public async Task SignOut_DeletesTheTokens_AndDisconnects()
    {
        UseOAuth();
        StartBridge();
        await SignInAsync();

        using var response = await _http.PostAsJsonAsync("/mcp/signout", new { server = "notes" });
        response.EnsureSuccessStatusCode();

        Assert.IsEmpty(Directory.GetFiles(Path.Combine(_data, "oauth"), "*.json"));
        Assert.AreEqual("sign-in-required", (await CallAsync()).Error);
        var listed = (await ListedAsync())!;
        Assert.AreEqual("sign-in-required", listed.State);
        Assert.IsFalse(listed.Connected);
        RestartBridge();
        Assert.AreEqual("sign-in-required", (await CallAsync()).Error, "still signed out after a restart");
    }

    [TestMethod]
    public async Task SignInEndpoints_NeedTheHostToken()
    {
        UseOAuth();
        StartBridge();
        using var anonymous = _bridge!.CreateClient();

        using var start = await anonymous.PostAsJsonAsync("/mcp/signin/start", new { server = "notes", redirectUri = RedirectUri });
        using var list = await anonymous.GetAsync("/mcp/signin");
        using var signOut = await anonymous.PostAsJsonAsync("/mcp/signout", new { server = "notes" });

        Assert.AreEqual(HttpStatusCode.Unauthorized, start.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, list.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, signOut.StatusCode);
    }

    [TestMethod]
    [DataRow("sometimes", null, null, "the only value is \"oauth\"")]
    [DataRow("oauth", "Bearer x", null, "an Authorization header")]
    [DataRow("oauth", null, "http://client.example/meta.json", "not an https URL")]
    public void UnusableOAuthSettings_SayWhy(string auth, string? header, string? metadataUrl, string expected)
    {
        var settings = new McpServerSettings { Url = "https://srv/mcp", Auth = auth, OAuth = new McpOAuthSettings { ClientMetadataUrl = metadataUrl } };
        if (header is not null)
            settings.Headers["Authorization"] = header;

        StringAssert.Contains(settings.Problem(), expected);
    }

    [TestMethod]
    public void Identity_ChangesWithTheOAuthClient()
    {
        McpServerSettings With(string? auth, string? clientId) =>
            new() { Url = "https://srv/mcp", Auth = auth, OAuth = new McpOAuthSettings { ClientId = clientId } };

        Assert.AreNotEqual(With(null, null).Identity(), With("oauth", null).Identity());
        Assert.AreNotEqual(With("oauth", "a").Identity(), With("oauth", "b").Identity());
        Assert.AreEqual(With(null, "a").Identity(), With(null, "b").Identity(), "OAuth details don't count when OAuth is off");
    }
}
