using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using MiniRockBot.Kernel;
using MiniRockBot.Kernel.Tests;
using MiniRockBot.Kernel.Workspace;

namespace MiniRockBot.Host.Tests;

/// <summary>Documents the agent makes in the workspace can be listed and downloaded, with the access token.</summary>
[TestClass]
public sealed class WorkspaceEndpointTests
{
    private const string Token = "test-token";

    private string _dataDirectory = null!;
    private InMemorySandbox _sandbox = null!;
    private WebApplicationFactory<Program> _factory = null!;

    [TestInitialize]
    public void Init()
    {
        _dataDirectory = Path.Combine(Path.GetTempPath(), "minirockbot-host-tests", Guid.NewGuid().ToString("N"));
        _sandbox = new InMemorySandbox();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Host:AccessToken", Token);
            b.UseSetting("Kernel:DataDirectory", _dataDirectory);
            b.UseSetting("Kernel:DefaultModel", "test");
            b.UseSetting("Sandbox:Url", "http://127.0.0.1:9/");
            b.UseSetting("Sandbox:Token", "unused");
            b.ConfigureServices(s =>
            {
                s.AddSingleton<IModelCatalog>(new ModelCatalog([new ModelEntry("test", new ScriptedChatClient(), 100_000)]));
                s.AddSingleton<ISandbox>(_sandbox);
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

    [TestMethod]
    public async Task TheWorkspace_IsListedByDirectory_WithSizes()
    {
        _sandbox.Files["notes.md"] = "hi";
        _sandbox.Binaries["out/report.pdf"] = [1, 2, 3, 4];
        using var client = Client();

        var root = JsonNode.Parse(await client.GetStringAsync("/workspace/files"))!;
        var output = JsonNode.Parse(await client.GetStringAsync("/workspace/files?path=out"))!;

        Assert.AreEqual(".", (string?)root["path"]);
        var names = root["entries"]!.AsArray().Select(e => ((string?)e!["name"], (bool)e["directory"]!)).ToList();
        CollectionAssert.AreEqual(new[] { ("notes.md", false), ("out", true) }, names);
        Assert.AreEqual(4L, (long)output["entries"]![0]!["size"]!);
    }

    [TestMethod]
    public async Task AFile_DownloadsAsAnAttachment_ByteForByte()
    {
        var bytes = new byte[] { 0x25, 0x50, 0x44, 0x46, 0xFF, 0x00 };
        _sandbox.Binaries["out/report.pdf"] = bytes;
        using var client = Client();

        using var response = await client.GetAsync("/workspace/download?path=out/report.pdf");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("application/octet-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.AreEqual("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.AreEqual("report.pdf", response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName);
        Assert.AreEqual("nosniff", string.Join(",", response.Headers.GetValues("X-Content-Type-Options")));
        CollectionAssert.AreEqual(bytes, await response.Content.ReadAsByteArrayAsync());
    }

    [TestMethod]
    public async Task AMissingFile_IsNotFound_AndARefusal_IsABadRequest()
    {
        using var client = Client();

        using var missing = await client.GetAsync("/workspace/download?path=nope.pdf");
        using var empty = await client.GetAsync("/workspace/download");
        _sandbox.Unreachable = "'../x' is outside the workspace or passes through a link.";
        using var refused = await client.GetAsync("/workspace/download?path=../x");
        using var refusedList = await client.GetAsync("/workspace/files?path=../");

        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(), "outside the workspace");
        Assert.AreEqual(HttpStatusCode.BadRequest, refusedList.StatusCode);
    }

    [TestMethod]
    public async Task TheWorkspace_NeedsTheAccessToken()
    {
        _sandbox.Files["notes.md"] = "hi";
        using var client = _factory.CreateClient();

        using var list = await client.GetAsync("/workspace/files");
        using var download = await client.GetAsync("/workspace/download?path=notes.md");

        Assert.AreEqual(HttpStatusCode.Unauthorized, list.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, download.StatusCode);
    }
}
