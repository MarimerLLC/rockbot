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

/// <summary>Documents the agent makes in the workspace can be listed and downloaded, files the person
/// hands the agent can be uploaded, and all of it needs the access token.</summary>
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
        _dataDirectory = Path.Combine(Path.GetTempPath(), "rockbot-host-tests", Guid.NewGuid().ToString("N"));
        _sandbox = new InMemorySandbox();
        _factory = Factory(_dataDirectory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _factory.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dataDirectory, recursive: true); } catch (IOException) { }
    }

    private WebApplicationFactory<Program> Factory(string dataDirectory, Action<IWebHostBuilder>? extra = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Host:AccessToken", Token);
            b.UseSetting("Kernel:DataDirectory", dataDirectory);
            b.UseSetting("Kernel:DefaultModel", "test");
            b.UseSetting("Kernel:AutoTitles", "false"); // its calls would take the scripted steps
            b.UseSetting("Sandbox:Url", "http://127.0.0.1:9/");
            b.UseSetting("Sandbox:Token", "unused");
            extra?.Invoke(b);
            b.ConfigureServices(s =>
            {
                s.AddSingleton<IModelCatalog>(new ModelCatalog([new ModelEntry("test", new ScriptedChatClient(), 100_000)]));
                s.AddSingleton<ISandbox>(_sandbox);
            });
        });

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
        using var upload = await client.PostAsync("/workspace/uploads", new MultipartFormDataContent());

        Assert.AreEqual(HttpStatusCode.Unauthorized, list.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, download.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, upload.StatusCode);
    }

    [TestMethod]
    public async Task AnUpload_StoringEachFile_UnderItsOwnId_WithItsNameAndSize()
    {
        using var client = Client();
        using var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent([1, 2, 3]), "file", "report.pdf");
        content.Add(new ByteArrayContent([4, 5]), "file", "scan.png");

        using var response = await client.PostAsync("/workspace/uploads", content);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var files = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["files"]!.AsArray();
        Assert.HasCount(2, files);
        var ids = new HashSet<string>();
        foreach (var file in files)
        {
            var path = (string)file!["path"]!;
            var segments = path.Split('/');
            Assert.HasCount(4, segments, path);
            Assert.AreEqual("inbox", segments[0]);
            Assert.AreEqual("uploads", segments[1]);
            Assert.AreEqual(12, segments[2].Length, path);
            Assert.IsTrue(segments[2].All(Uri.IsHexDigit) && segments[2] == segments[2].ToLowerInvariant(), path);
            ids.Add(segments[2]);
        }
        CollectionAssert.AreEqual(new[] { "report.pdf", "scan.png" }, files.Select(f => (string?)f!["name"]).ToArray());
        CollectionAssert.AreEqual(new long?[] { 3, 2 }, files.Select(f => (long?)f!["size"]).ToArray());
        Assert.HasCount(2, ids);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, _sandbox.Binaries[(string)files[0]!["path"]!]);
        CollectionAssert.AreEqual(new byte[] { 4, 5 }, _sandbox.Binaries[(string)files[1]!["path"]!]);
    }

    [TestMethod]
    public async Task AnUpload_MakesTheNameSafe_KeepingTheExtensionWhenCutting()
    {
        using var client = Client();
        using var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent([1]), "file", "../../etc/passwd");
        content.Add(new ByteArrayContent([2]), "file", "ab:c?.txt");
        content.Add(new ByteArrayContent([3]), "file", "..");
        content.Add(new ByteArrayContent([4]), "file", "...");
        var longName = new string('a', 200) + ".txt";
        content.Add(new ByteArrayContent([5]), "file", longName);

        using var response = await client.PostAsync("/workspace/uploads", content);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var names = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["files"]!.AsArray().Select(f => (string?)f!["name"]).ToArray();
        // "ab:c?.txt" rather than "a:b?.txt": Windows Path.GetFileName treats a single
        // character before ':' as a drive letter, so the two platforms would disagree.
        CollectionAssert.AreEqual(new[] { "passwd", "ab_c_.txt", "upload", "upload", new string('a', 116) + ".txt" }, names);
    }

    [TestMethod]
    public async Task AnUpload_OverTheCap_IsRefused_AndStoresNothing()
    {
        // A small cap keeps the test quick; the body limit follows the cap.
        var directory = Path.Combine(Path.GetTempPath(), "rockbot-host-tests", Guid.NewGuid().ToString("N"));
        try
        {
            using var factory = Factory(directory, b => b.UseSetting("Host:MaxUploadBytes", "64"));
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
            using var content = new MultipartFormDataContent();
            content.Add(new ByteArrayContent(new byte[128]), "file", "big.bin");

            using var response = await client.PostAsync("/workspace/uploads", content);

            Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
            StringAssert.Contains(await response.Content.ReadAsStringAsync(), "64");
            Assert.IsEmpty(_sandbox.Binaries);
            Assert.IsEmpty(_sandbox.Files);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task AnUpload_WithoutAFile_OrWithAnUnreachableSandbox_IsABadRequest()
    {
        using var client = Client();
        using var noFiles = new MultipartFormDataContent();
        noFiles.Add(new StringContent("not a file"), "note");

        using var empty = await client.PostAsync("/workspace/uploads", noFiles);
        Assert.AreEqual(HttpStatusCode.BadRequest, empty.StatusCode);

        _sandbox.Unreachable = "the sandbox is unreachable";
        using var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent([1]), "file", "report.pdf");
        using var refused = await client.PostAsync("/workspace/uploads", content);

        Assert.AreEqual(HttpStatusCode.BadRequest, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(), "unreachable");
    }
}
