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
/// The Host asks every caller for the access token, and its thread list has the user's chats and
/// the sessions whose replies go to the feed.
/// </summary>
[TestClass]
public sealed class HostAccessTests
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
            b.UseSetting("Kernel:AutoTitles", "false"); // its calls would take the scripted steps
            b.UseSetting("Sandbox:Url", "http://127.0.0.1:9/");
            b.UseSetting("Sandbox:Token", "unused");
            b.ConfigureServices(s =>
            {
                s.AddSingleton<IModelCatalog>(new ModelCatalog([new ModelEntry("test", new ScriptedChatClient(), 100_000), new ModelEntry("other", new ScriptedChatClient(), 100_000, ModelId: "other-model")]));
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
    [DataRow("GET", "/agui/threads")]
    [DataRow("GET", "/")]
    [DataRow("GET", "/index.html")]
    [DataRow("GET", "/ui/app.js")]
    [DataRow("GET", "/favicon.ico")]
    [DataRow("POST", "/")]
    public async Task EverythingButTheSignInCallback_NeedsTheToken(string method, string path)
    {
        // The browser client has moved to the web UI (ui/RockBot.Ui): the Host serves no page, so
        // its old paths are no longer let through without the token.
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
        CollectionAssert.AreEquivalent(new[] { "test", "other-model" }, body.GetProperty("models").EnumerateArray().Select(m => m.GetString()).ToArray());
        Assert.AreEqual("other-model", body.GetProperty("threads").EnumerateArray().Single(t => t.GetProperty("id").GetString() == "schedule-1").GetProperty("model").GetString());
        var threads = body.GetProperty("threads").EnumerateArray().Select(t => (t.GetProperty("id").GetString(), t.GetProperty("kind").GetString())).ToList();
        Assert.AreEqual(("chat-new", "user"), threads[0]);
        CollectionAssert.AreEquivalent(new[] { "chat-new", "chat-old", "schedule-1" }, threads.Select(t => t.Item1).ToArray());
    }
}
