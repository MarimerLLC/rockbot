using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using RockBot.Kernel;
using RockBot.Kernel.Tests;
using RockBot.Kernel.Workspace;

namespace RockBot.Host.Tests;

/// <summary>
/// The Host passes the UI's server calls on to the bridge (the SignInEndpointTests pattern): the
/// method, the path and the body as they came, with the bridge's token; the bridge's answer —
/// status and body — comes back as it is; and every route needs the UI's token like the sign-in
/// endpoints do.
/// </summary>
[TestClass]
public sealed class ServerEndpointTests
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

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task Get_ForwardsToTheBridge_WithTheBridgeToken_AndPassesTheAnswerBack()
    {
        _bridge.Reply = """{"mcp":[],"a2a":[]}""";
        using var client = AuthorizedClient();

        using var response = await client.GetAsync("/servers");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("""{"mcp":[],"a2a":[]}""", await response.Content.ReadAsStringAsync());
        var sent = _bridge.Requests.Single();
        Assert.AreEqual("GET", sent.Method);
        Assert.AreEqual("http://bridge.test:8080/servers", sent.Uri);
        Assert.AreEqual($"Bearer {BridgeToken}", sent.Authorization);
        Assert.AreEqual("", sent.Body);
    }

    [TestMethod]
    public async Task Put_ForwardsTheBodyAsItCame_NotThroughATypedModel()
    {
        using var client = AuthorizedClient();

        using var response = await client.PutAsync("/servers/mcp/notes", Json(
            """{"Url":"https://mcp.example/mcp","TimeoutSeconds":30,"ToolEffects":{"search":"read-only"},"Files":{"uploads":["a"]},"SomethingNew":true}"""));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var sent = _bridge.Requests.Single();
        Assert.AreEqual("PUT", sent.Method);
        Assert.AreEqual("http://bridge.test:8080/servers/mcp/notes", sent.Uri);
        Assert.AreEqual($"Bearer {BridgeToken}", sent.Authorization);

        // Every field arrives as it came, the ones the bridge's model doesn't know included.
        var forwarded = JsonNode.Parse(sent.Body)!;
        Assert.AreEqual("https://mcp.example/mcp", (string?)forwarded["Url"]);
        Assert.AreEqual(30, (int?)forwarded["TimeoutSeconds"]);
        Assert.AreEqual("read-only", (string?)forwarded["ToolEffects"]?["search"]);
        Assert.AreEqual("a", (string?)forwarded["Files"]?["uploads"]?[0]);
        Assert.IsTrue(forwarded["SomethingNew"]!.GetValue<bool>());
    }

    [TestMethod]
    public async Task PutA2A_AndDelete_ReachTheBridgeAtTheirPaths()
    {
        _bridge.ReplyStatus = HttpStatusCode.NoContent;
        _bridge.Reply = "";
        using var client = AuthorizedClient();

        using (await client.PutAsync("/servers/a2a/helper", Json("""{"Url":"https://agent.example/a2a"}""")))
        {
        }
        using var deleted = await client.DeleteAsync("/servers/mcp/notes");

        Assert.AreEqual(HttpStatusCode.NoContent, deleted.StatusCode);
        CollectionAssert.AreEqual(
            new[] { "PUT", "DELETE" }, _bridge.Requests.Select(r => r.Method).ToArray());
        Assert.AreEqual("http://bridge.test:8080/servers/a2a/helper", _bridge.Requests[0].Uri);
        Assert.AreEqual("""{"Url":"https://agent.example/a2a"}""", _bridge.Requests[0].Body);
        Assert.AreEqual("http://bridge.test:8080/servers/mcp/notes", _bridge.Requests[1].Uri);
    }

    [TestMethod]
    public async Task ANameWithSpecialCharacters_GoesToTheBridgeEscaped()
    {
        using var client = AuthorizedClient();

        using var response = await client.PutAsync("/servers/mcp/a%23b", Json("""{"Url":"https://mcp.example/mcp"}"""));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("http://bridge.test:8080/servers/mcp/a%23b", _bridge.Requests.Single().Uri);
    }

    [TestMethod]
    public async Task TheBridgeAnswer_ComesBackWithItsStatusAndBody()
    {
        _bridge.ReplyStatus = HttpStatusCode.Conflict;
        _bridge.Reply = """{"type":"https://tools.ietf.org/html/rfc9110#section-15.5.10","title":"Conflict","status":409,"detail":"MCP server 'notes' is defined in the configuration; it is read-only here."}""";
        using var client = AuthorizedClient();

        using var response = await client.PutAsync("/servers/mcp/notes", Json("""{"Url":"https://mcp.example/mcp"}"""));

        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "read-only here");
    }

    [TestMethod]
    public async Task ARequestBodyThatIsNotJson_IsRefusedWithoutReachingTheBridge()
    {
        using var client = AuthorizedClient();

        using var response = await client.PutAsync("/servers/mcp/notes", Json("{not json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.IsEmpty(_bridge.Requests);
    }

    [TestMethod]
    public async Task EveryRoute_NeedsTheUiToken()
    {
        using var anonymous = _factory.CreateClient();

        using var get = await anonymous.GetAsync("/servers");
        using var putMcp = await anonymous.PutAsync("/servers/mcp/notes", Json("{}"));
        using var deleteMcp = await anonymous.DeleteAsync("/servers/mcp/notes");
        using var putA2a = await anonymous.PutAsync("/servers/a2a/helper", Json("{}"));
        using var deleteA2a = await anonymous.DeleteAsync("/servers/a2a/helper");

        Assert.AreEqual(HttpStatusCode.Unauthorized, get.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, putMcp.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, deleteMcp.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, putA2a.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, deleteA2a.StatusCode);
        Assert.IsEmpty(_bridge.Requests);
    }

    /// <summary>Stands in for the bridge: records what the Host sends and answers with
    /// <see cref="ReplyStatus"/> and <see cref="Reply"/>.</summary>
    private sealed class FakeBridge : HttpMessageHandler
    {
        public HttpStatusCode ReplyStatus { get; set; } = HttpStatusCode.OK;

        public string Reply { get; set; } = "{}";

        public List<(string Method, string Uri, string? Authorization, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(),
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(ReplyStatus)
            {
                Content = new StringContent(Reply, Encoding.UTF8, "application/json"),
            };
        }
    }
}