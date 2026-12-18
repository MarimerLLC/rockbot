using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using RockBot.Kernel;
using RockBot.Kernel.Store;
using RockBot.Kernel.Tests;
using RockBot.Kernel.Workspace;

namespace RockBot.Host.Tests;

/// <summary>
/// The browser client: its files come without the access token, nothing else does, and the
/// thread list it shows has the user's chats and the sessions whose replies go to the feed.
/// </summary>
[TestClass]
public sealed class WebUiEndpointTests
{
    private string _dataDirectory = null!;
    private WebApplicationFactory<Program> _factory = null!;

    [TestInitialize]
    public void Init()
    {
        _dataDirectory = Path.Combine(Path.GetTempPath(), "rockbot-host-tests", Guid.NewGuid().ToString("N"));
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Host:AccessToken", "test-token");
            b.UseSetting("Kernel:DataDirectory", _dataDirectory);
            b.UseSetting("Kernel:DefaultModel", "test");
            b.UseSetting("Sandbox:Url", "http://127.0.0.1:9/");
            b.UseSetting("Sandbox:Token", "unused");
            b.ConfigureServices(s =>
            {
                s.AddSingleton<IModelCatalog>(new ModelCatalog([new ModelEntry("test", new ScriptedChatClient(), 100_000), new ModelEntry("other", new ScriptedChatClient(), 100_000)]));
                s.AddSingleton<ISandbox>(new InMemorySandbox());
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

    private HttpClient Authorized()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-token");
        return client;
    }

    [TestMethod]
    [DataRow("/", "text/html")]
    [DataRow("/ui/app.js", "text/javascript")]
    [DataRow("/ui/app.css", "text/css")]
    [DataRow("/ui/rockbot-mark-64.png", "image/png")]
    [DataRow("/favicon.ico", "image/x-icon")]
    public async Task ClientFiles_AreServedWithoutTheToken_WithAStrictPolicy(string path, string type)
    {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync(path);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(type, response.Content.Headers.ContentType?.MediaType);
        StringAssert.Contains(string.Join(";", response.Headers.GetValues("Content-Security-Policy")), "default-src 'none'");
        Assert.IsGreaterThan(100, (await response.Content.ReadAsStringAsync()).Length);
    }

    [TestMethod]
    public async Task TheClientPage_OffersAnAttachButton_AndAFilePicker()
    {
        using var client = _factory.CreateClient();

        var page = await client.GetStringAsync("/");

        StringAssert.Contains(page, "id=\"attach\"");
        StringAssert.Contains(page, "Attach files");
        StringAssert.Contains(page, "type=\"file\"");
        StringAssert.Contains(page, "multiple");
    }

    [TestMethod]
    [DataRow("GET", "/agui/threads")]
    [DataRow("GET", "/index.html")]
    [DataRow("GET", "/ui/other.js")]
    [DataRow("POST", "/")]
    public async Task EverythingElse_StillNeedsTheToken(string method, string path)
    {
        using var client = _factory.CreateClient();
        using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task Threads_ListsChatsAndFeedSessions_NewestFirst_WithTheModels()
    {
        var store = _factory.Services.GetRequiredService<KernelStore>();
        await store.InitializeAsync();
        await store.GetOrCreateSessionAsync("chat-old", SessionKinds.User, "test");
        await store.GetOrCreateSessionAsync("schedule-1", SessionKinds.Schedule, "other");
        await store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "test", parentId: "chat-old");
        await Task.Delay(20);
        await store.GetOrCreateSessionAsync("chat-new", SessionKinds.User, "test");

        using var client = Authorized();
        var body = JsonDocument.Parse(await client.GetStringAsync("/agui/threads")).RootElement;

        Assert.AreEqual("test", body.GetProperty("defaultModel").GetString());
        CollectionAssert.AreEquivalent(new[] { "test", "other" }, body.GetProperty("models").EnumerateArray().Select(m => m.GetString()).ToArray());
        var threads = body.GetProperty("threads").EnumerateArray().Select(t => (t.GetProperty("id").GetString(), t.GetProperty("kind").GetString())).ToList();
        Assert.AreEqual(("chat-new", "user"), threads[0]);
        CollectionAssert.AreEquivalent(new[] { "chat-new", "chat-old", "schedule-1" }, threads.Select(t => t.Item1).ToArray());
    }
}
