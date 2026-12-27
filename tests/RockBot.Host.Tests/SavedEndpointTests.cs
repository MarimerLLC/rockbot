using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using RockBot.Kernel;
using RockBot.Kernel.Store;
using RockBot.Kernel.Tests;
using RockBot.Kernel.Workspace;

namespace RockBot.Host.Tests;

/// <summary>The Host's saved responses: one list for every client.</summary>
[TestClass]
public sealed class SavedEndpointTests
{
    private const string Token = "test-token";

    private string _dataDirectory = null!;
    private WebApplicationFactory<Program> _factory = null!;

    [TestInitialize]
    public void Init()
    {
        _dataDirectory = Path.Combine(Path.GetTempPath(), "rockbot-host-tests", Guid.NewGuid().ToString("N"));
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Host:AccessToken", Token);
            b.UseSetting("Kernel:DataDirectory", _dataDirectory);
            b.UseSetting("Kernel:DefaultModel", "test");
            b.UseSetting("Kernel:AutoTitles", "false"); // its calls would take the scripted steps
            b.UseSetting("Sandbox:Url", "http://127.0.0.1:9/");
            b.UseSetting("Sandbox:Token", "unused");
            b.ConfigureServices(s =>
            {
                s.AddSingleton<IModelCatalog>(new ModelCatalog([new ModelEntry("test", new ScriptedChatClient(), 100_000)]));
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

    private HttpClient Client()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return client;
    }

    private static async Task<JsonArray> ListAsync(HttpClient client) => JsonNode.Parse(await client.GetStringAsync("/saved"))!.AsArray();

    [TestMethod]
    public async Task Saved_OneClientSaves_AnotherSeesIt_NewestFirst()
    {
        using var phone = Client();
        using var pc = Client();
        // Two offsets: the order is by time, not by how the time is written.
        using var newer = await phone.PutAsJsonAsync("/saved/b", new { label = " Trip ", text = "Pack light.", threadId = "t1", savedAt = "2026-12-27T01:00:00-06:00" });
        using var older = await phone.PutAsJsonAsync("/saved/a", new { text = "Older.", threadId = "t1", savedAt = "2026-12-27T03:00:00+00:00" });
        Assert.AreEqual((HttpStatusCode.NoContent, HttpStatusCode.NoContent), (newer.StatusCode, older.StatusCode));

        var list = await ListAsync(pc);
        CollectionAssert.AreEqual(new[] { "b", "a" }, list.Select(s => (string?)s!["id"]).ToArray());
        Assert.AreEqual(("Trip", "Pack light.", "t1"), ((string?)list[0]!["label"], (string?)list[0]!["text"], (string?)list[0]!["threadId"]));
        Assert.AreEqual(DateTimeOffset.Parse("2026-12-27T07:00:00Z"), (DateTimeOffset)list[0]!["savedAt"]!, "the client's own time is kept");
    }

    [TestMethod]
    public async Task Saved_SentTwice_IsKeptOnce_AndADeletedOneStaysDeleted()
    {
        using var client = Client();
        for (var i = 0; i < 2; i++)
            (await client.PutAsJsonAsync("/saved/a", new { text = "One." })).EnsureSuccessStatusCode();
        Assert.HasCount(1, await ListAsync(client));

        (await client.DeleteAsync("/saved/a")).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync("/saved/a", new { text = "One." })).EnsureSuccessStatusCode();
        Assert.IsEmpty(await ListAsync(client), "a browser sending its old copy again doesn't bring it back");
    }

    [TestMethod]
    public async Task Saved_RefusesNoText_AndNoToken()
    {
        using var client = Client();
        using var empty = await client.PutAsJsonAsync("/saved/a", new { text = "  " });
        Assert.AreEqual(HttpStatusCode.BadRequest, empty.StatusCode);
        using var anonymous = _factory.CreateClient();
        using var refused = await anonymous.GetAsync("/saved");
        Assert.AreEqual(HttpStatusCode.Unauthorized, refused.StatusCode);
    }
}
