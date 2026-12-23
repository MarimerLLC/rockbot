using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using RockBot.Kernel;
using RockBot.Kernel.Tests;
using RockBot.Kernel.Workspace;

namespace RockBot.Host.Tests;

/// <summary>The Host passes sign-ins on to the bridge, and takes the browser's redirect without a token.</summary>
[TestClass]
public sealed class SignInEndpointTests
{
    private const string Token = "test-token";
    private const string BridgeToken = "bridge-token";

    private string _dataDirectory = null!;
    private FakeBridge _bridge = null!;
    private WebApplicationFactory<Program> _factory = null!;

    [TestInitialize]
    public void Init()
    {
        _dataDirectory = Path.Combine(Path.GetTempPath(), "rockbot-host-tests", Guid.NewGuid().ToString("N"));
        _bridge = new FakeBridge();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Host:AccessToken", Token);
            b.UseSetting("Kernel:DataDirectory", _dataDirectory);
            b.UseSetting("Kernel:DefaultModel", "test");
            b.UseSetting("Kernel:AutoTitles", "false"); // its calls would take the scripted steps
            b.UseSetting("Sandbox:Url", "http://127.0.0.1:9/");
            b.UseSetting("Sandbox:Token", "unused");
            b.UseSetting("Bridge:Url", "http://bridge.test:8080");
            b.UseSetting("Bridge:Token", BridgeToken);
            b.ConfigureServices(s =>
            {
                s.AddSingleton<IModelCatalog>(new ModelCatalog([new ModelEntry("test", new ScriptedChatClient(), 100_000)]));
                s.AddSingleton<ISandbox>(new InMemorySandbox());
                s.AddHttpClient(SignInEndpoints.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _bridge);
            });
        });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _factory.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dataDirectory, recursive: true); } catch (IOException) { }
    }

    private HttpClient AuthorizedClient()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return client;
    }

    [TestMethod]
    public async Task TheCallback_NeedsNoToken_AndRelaysTheRedirectToTheBridge()
    {
        _bridge.Reply = """{"server":"notes","signedIn":true,"message":"Signed in to <notes>."}""";
        using var browser = _factory.CreateClient();

        using var response = await browser.GetAsync("/mcp-oauth/callback?code=c1&state=s1&iss=https%3A%2F%2Fas.example");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync();
        StringAssert.Contains(page, "Signed in to &lt;notes&gt;.", "the message is escaped");
        var sent = _bridge.Requests.Single();
        Assert.AreEqual("http://bridge.test:8080/mcp/signin/callback", sent.Uri);
        Assert.AreEqual($"Bearer {BridgeToken}", sent.Authorization);
        var body = JsonNode.Parse(sent.Body)!;
        Assert.AreEqual("s1", (string?)body["state"]);
        Assert.AreEqual("c1", (string?)body["code"]);
        Assert.AreEqual("https://as.example", (string?)body["iss"]);
    }

    [TestMethod]
    public async Task TheCallback_LeavesAbsentParametersOut()
    {
        // An authorization server that sends no iss: an empty one would fail the issuer check.
        _bridge.Reply = """{"server":"notes","signedIn":true,"message":"ok"}""";
        using var browser = _factory.CreateClient();

        using var response = await browser.GetAsync("/mcp-oauth/callback?code=c1&state=s1");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = JsonNode.Parse(_bridge.Requests.Single().Body)!;
        Assert.IsNull(body["iss"]);
        Assert.IsNull(body["error"]);
        Assert.AreEqual("c1", (string?)body["code"]);
    }

    [TestMethod]
    public async Task Start_AsksTheBridge_ToSendTheBrowserBackToThisHost()
    {
        _bridge.Reply = """{"server":"notes","signInId":"i","authorizationUrl":"https://as.example/authorize?state=s"}""";
        using var client = AuthorizedClient();

        using var response = await client.PostAsync("/mcp/signin/notes", null);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "https://as.example/authorize?state=s");
        var body = JsonNode.Parse(_bridge.Requests.Single().Body)!;
        Assert.AreEqual("notes", (string?)body["server"]);
        Assert.AreEqual("http://localhost/mcp-oauth/callback", (string?)body["redirectUri"]);
    }

    [TestMethod]
    public async Task EverythingButTheCallback_NeedsTheToken()
    {
        using var anonymous = _factory.CreateClient();

        using var start = await anonymous.PostAsync("/mcp/signin/notes", null);
        using var list = await anonymous.GetAsync("/mcp/signin");
        using var signOut = await anonymous.PostAsync("/mcp/signout/notes", null);
        using var postedCallback = await anonymous.PostAsync("/mcp-oauth/callback?code=c&state=s", null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, start.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, list.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, signOut.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, postedCallback.StatusCode);
        Assert.IsEmpty(_bridge.Requests);
    }

    /// <summary>Stands in for the bridge: records what the Host sends and answers with <see cref="Reply"/>.</summary>
    private sealed class FakeBridge : HttpMessageHandler
    {
        public string Reply { get; set; } = "{}";

        public List<(string Uri, string? Authorization, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(),
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Reply, System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }
}
