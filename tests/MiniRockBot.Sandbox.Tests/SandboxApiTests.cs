using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace MiniRockBot.Sandbox.Tests;

/// <summary>The sandbox API in process, on a temporary workspace. Command tests need bash and Linux.</summary>
[TestClass]
public sealed class SandboxApiTests
{
    private const string Token = "sandbox-token";
    private const string BridgeToken = "bridge-files-token";

    private string _root = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Init()
    {
        _root = Path.Combine(Path.GetTempPath(), "minirockbot-sandbox-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Sandbox:Token", Token);
            b.UseSetting("Sandbox:BridgeToken", BridgeToken);
            b.UseSetting("Sandbox:Root", _root);
        });
        _client = _factory.CreateClient();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _factory.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [TestMethod]
    public async Task Health_NeedsNoToken_ButEverythingElseDoes()
    {
        using var anonymous = _factory.CreateClient();

        Assert.AreEqual(HttpStatusCode.OK, (await anonymous.GetAsync("/health")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/files?path=a.txt")).StatusCode);
    }

    [TestMethod]
    public async Task AFile_WrittenIntoANewDirectory_ReadsBack_AndIsListed()
    {
        using var put = await _client.PutAsync("/files?path=notes/a.md", new StringContent("héllo\n", Encoding.UTF8));
        Assert.AreEqual(HttpStatusCode.NoContent, put.StatusCode);

        Assert.AreEqual("héllo\n", await _client.GetStringAsync("/files?path=notes/a.md"));
        Assert.AreEqual("héllo\n", await File.ReadAllTextAsync(Path.Combine(_root, "notes", "a.md")));
        var root = (await _client.GetFromJsonAsync<List<ListEntry>>("/files/list?path=."))!;
        Assert.AreEqual(("notes", true, (long?)null), (root.Single().Name, root.Single().Directory, root.Single().Size));
        var notes = (await _client.GetFromJsonAsync<List<ListEntry>>("/files/list?path=notes"))!;
        Assert.AreEqual(("a.md", false, (long?)7), (notes.Single().Name, notes.Single().Directory, notes.Single().Size));
    }

    [TestMethod]
    public async Task ABinaryFile_DownloadsByteForByte()
    {
        var bytes = new byte[] { 0x25, 0x50, 0x44, 0x46, 0xFF, 0xFE, 0x00, 0x80 };
        Directory.CreateDirectory(Path.Combine(_root, "out"));
        await File.WriteAllBytesAsync(Path.Combine(_root, "out", "report.pdf"), bytes);

        using var response = await _client.GetAsync("/files/raw?path=out/report.pdf");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("application/octet-stream", response.Content.Headers.ContentType?.MediaType);
        CollectionAssert.AreEqual(bytes, await response.Content.ReadAsByteArrayAsync());
    }

    [TestMethod]
    public async Task TheBridgeToken_ReadsAnyFile_AndWritesUnderInboxOnly()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "report.txt"), "for onedrive");
        using var bridge = _factory.CreateClient();
        bridge.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", BridgeToken);

        Assert.AreEqual("for onedrive", await bridge.GetStringAsync("/files/raw?path=report.txt"));
        using var saved = await bridge.PutAsync("/files?path=inbox/abc/big.pdf", new ByteArrayContent([1, 2, 3]));
        Assert.AreEqual(HttpStatusCode.NoContent, saved.StatusCode);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(Path.Combine(_root, "inbox", "abc", "big.pdf")));

        foreach (var refused in new[]
        {
            await bridge.PutAsync("/files?path=AGENTS.md", new StringContent("x")),
            await bridge.PutAsync("/files?path=inbox/../AGENTS.md", new StringContent("x")),
            await bridge.PutAsync("/files?path=inbox", new StringContent("x")),
            await bridge.GetAsync("/files?path=report.txt"),
            await bridge.GetAsync("/files/list?path=."),
            await bridge.PostAsJsonAsync("/exec", new { command = "id" }),
        })
        {
            using (refused)
                Assert.AreEqual(HttpStatusCode.Forbidden, refused.StatusCode, refused.RequestMessage!.RequestUri!.ToString());
        }
        Assert.IsFalse(File.Exists(Path.Combine(_root, "AGENTS.md")));
    }

    [TestMethod]
    public async Task AFileOverKestrelsDefaultLimit_IsWrittenAndRead()
    {
        var bytes = new byte[40 * 1024 * 1024];
        Random.Shared.NextBytes(bytes);

        using var put = await _client.PutAsync("/files?path=inbox/large.bin", new ByteArrayContent(bytes));
        using var get = await _client.GetAsync("/files/raw?path=inbox/large.bin");

        Assert.AreEqual(HttpStatusCode.NoContent, put.StatusCode);
        CollectionAssert.AreEqual(bytes, await get.Content.ReadAsByteArrayAsync());
    }

    [TestMethod]
    [DataRow("../outside.txt", HttpStatusCode.BadRequest)]
    [DataRow("", HttpStatusCode.BadRequest)]
    [DataRow("nope.pdf", HttpStatusCode.NotFound)]
    public async Task ADownloadOutsideTheWorkspaceOrMissing_IsRefused(string path, HttpStatusCode expected)
    {
        using var response = await _client.GetAsync("/files/raw?path=" + Uri.EscapeDataString(path));

        Assert.AreEqual(expected, response.StatusCode);
    }

    [TestMethod]
    public async Task ABinaryFile_IsWrittenByteForByte()
    {
        // An MCP image, say: bytes that are not valid UTF-8 must not be re-encoded.
        var bytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0xFF, 0xFE, 0x00, 0x80 };

        using var put = await _client.PutAsync("/files?path=inbox/logo.png", new ByteArrayContent(bytes));

        Assert.AreEqual(HttpStatusCode.NoContent, put.StatusCode);
        CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(Path.Combine(_root, "inbox", "logo.png")));
    }

    [TestMethod]
    public async Task AnUploadThatFailsMidway_LeavesTheOldFileWhole()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "script.sh"), "echo old\n");

        try
        {
            using var _ = await _client.PutAsync("/files?path=script.sh", new BrokenContent());
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException)
        {
            // The client sees its own upload fail; what matters is the file.
        }

        Assert.AreEqual("echo old\n", await File.ReadAllTextAsync(Path.Combine(_root, "script.sh")));
        Assert.HasCount(1, Directory.GetFiles(_root), "no temp file left behind");
    }

    /// <summary>Sends a few bytes, then fails, as an upload cut off mid-way would.</summary>
    private sealed class BrokenContent : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            await stream.WriteAsync("echo new"u8.ToArray());
            await stream.FlushAsync();
            throw new IOException("connection lost");
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [TestMethod]
    public async Task AMissingFile_IsNotFound()
    {
        Assert.AreEqual(HttpStatusCode.NotFound, (await _client.GetAsync("/files?path=nope.md")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await _client.GetAsync("/files/list?path=nope")).StatusCode);
    }

    [TestMethod]
    [DataRow("../outside.txt")]
    [DataRow("a/../../outside.txt")]
    [DataRow("")]
    public async Task APathOutsideTheWorkspace_IsRefused(string path)
    {
        using var get = await _client.GetAsync("/files?path=" + Uri.EscapeDataString(path));
        using var put = await _client.PutAsync("/files?path=" + Uri.EscapeDataString(path), new StringContent("x"));

        Assert.AreEqual(HttpStatusCode.BadRequest, get.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, put.StatusCode);
    }

    [TestMethod]
    public async Task AnAbsolutePathElsewhere_IsRefused()
    {
        var elsewhere = Path.Combine(Path.GetTempPath(), "elsewhere.txt");

        using var get = await _client.GetAsync("/files?path=" + Uri.EscapeDataString(elsewhere));

        Assert.AreEqual(HttpStatusCode.BadRequest, get.StatusCode);
    }

    [TestMethod]
    public async Task APathThroughASymbolicLink_IsRefused()
    {
        var outside = Path.Combine(Path.GetTempPath(), "minirockbot-sandbox-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "secret.txt"), "secret");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_root, "link"), outside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive($"Cannot create symbolic links here: {ex.Message}");
        }

        try
        {
            using var get = await _client.GetAsync("/files?path=link/secret.txt");
            using var list = await _client.GetAsync("/files/list?path=link");
            using var raw = await _client.GetAsync("/files/raw?path=link/secret.txt");

            Assert.AreEqual(HttpStatusCode.BadRequest, get.StatusCode);
            Assert.AreEqual(HttpStatusCode.BadRequest, list.StatusCode);
            Assert.AreEqual(HttpStatusCode.BadRequest, raw.StatusCode);
            // Listed by name only: its size and time would describe the target outside.
            var link = (await _client.GetFromJsonAsync<List<ListEntry>>("/files/list?path=."))!.Single(e => e.Name == "link");
            Assert.AreEqual((null, null), (link.Size, link.Modified));
        }
        finally
        {
            Directory.Delete(Path.Combine(_root, "link"));
            Directory.Delete(outside, recursive: true);
        }
    }

    [TestMethod]
    public async Task ACwdOutsideTheWorkspace_IsRefused()
    {
        using var response = await _client.PostAsJsonAsync("/exec", new { command = "pwd", cwd = "../" });

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ACommand_ReportsItsExitCodeAndStreams_InTheWorkspace()
    {
        RequireBash();

        var result = await ExecAsync("echo out; echo err >&2; pwd; exit 3");

        Assert.AreEqual(3, result.ExitCode);
        Assert.AreEqual($"out\n{Path.GetFullPath(_root)}\n", result.Stdout);
        Assert.AreEqual("err\n", result.Stderr);
        Assert.IsNull(result.StdoutPath);
    }

    [TestMethod]
    public async Task ACommandPastItsTimeout_IsKilled()
    {
        RequireBash();

        var result = await ExecAsync("sleep 30", timeoutSeconds: 1);

        Assert.IsTrue(result.TimedOut);
        Assert.IsNull(result.ExitCode);
    }

    [TestMethod]
    public async Task LongOutput_IsCutToHeadAndTail_AndKeptInFull()
    {
        RequireBash();

        var result = await ExecAsync("seq 1 20000");

        Assert.IsNotNull(result.StdoutPath);
        StringAssert.StartsWith(result.Stdout, "1\n2\n");
        StringAssert.EndsWith(result.Stdout, "19999\n20000\n");
        StringAssert.Contains(result.Stdout, "[cut: ");
        var full = await File.ReadAllLinesAsync(Path.Combine(_root, result.StdoutPath));
        Assert.HasCount(20000, full);
    }

    [TestMethod]
    public async Task Commands_DoNotSeeTheToken()
    {
        RequireBash();
        Environment.SetEnvironmentVariable("Sandbox__Token", Token);
        try
        {
            var result = await ExecAsync("env");

            Assert.DoesNotContain(Token, result.Stdout);
            Assert.AreEqual("[0][][]\n", (await ExecAsync("echo \"[$#][$1][$2]\"")).Stdout);
        }
        finally
        {
            Environment.SetEnvironmentVariable("Sandbox__Token", null);
        }
    }

    [TestMethod]
    public async Task ACommand_GetsItsSessionAndRun_AndNoOtherVariableFromTheCaller()
    {
        RequireBash();

        var result = await ExecAsync("echo \"$MINIROCKBOT_SESSION|$MINIROCKBOT_RUN|$EVIL\"", environment: new()
        {
            ["MINIROCKBOT_SESSION"] = "s1",
            ["MINIROCKBOT_RUN"] = "r1",
            ["EVIL"] = "x",
        });

        Assert.AreEqual("s1|r1|\n", result.Stdout);
    }

    private async Task<ExecResponse> ExecAsync(string command, int timeoutSeconds = 30, Dictionary<string, string>? environment = null)
    {
        using var response = await _client.PostAsJsonAsync("/exec", new { command, timeoutSeconds, environment });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ExecResponse>())!;
    }

    private static void RequireBash()
    {
        if (OperatingSystem.IsWindows())
            Assert.Inconclusive("Command tests run on Linux (CI) and in the Docker test.");
    }
}
