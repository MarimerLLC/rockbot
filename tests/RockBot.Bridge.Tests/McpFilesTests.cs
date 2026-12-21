using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RockBot.Bridge.Mcp;
using ModelContextProtocol.Server;

using ToolDescription = System.ComponentModel.DescriptionAttribute;

namespace RockBot.Bridge.Tests;

/// <summary>
/// Files between the workspace and a server that stages them (as MarimerLLC/onedrive-mcp does):
/// uploads by workspace path, small inline and large staged; downloads saved under inbox/.
/// </summary>
[TestClass]
public sealed class McpFilesTests
{
    private const string HostToken = "host-token";
    private const string WorkspaceToken = "workspace-token";

    private readonly FilesServer _server = new();
    private readonly FakeWorkspace _workspace = new();
    private readonly LiveConfig _config = new();
    private readonly string _data = TestData.NewDirectory();
    private WebApplicationFactory<Program> _bridge = null!;
    private HttpClient _http = null!;

    [TestInitialize]
    public async Task Init()
    {
        await _server.StartAsync();
        await _workspace.StartAsync();
        _config.Set("Bridge:DataDirectory", _data);
        _config.Set("Bridge:ReconnectSweepSeconds", "1");
        _config.Set("Bridge:Workspace:Url", _workspace.Url);
        _config.Set("Bridge:Workspace:Token", WorkspaceToken);
        _config.Set("Bridge:Servers:drive:Url", _server.Url);
        _config.Set("Bridge:Servers:drive:Headers:X-Api-Key", FilesServer.Key);
        _config.Set("Bridge:Servers:drive:Files:InlineMaxBytes", "1024");
        _config.Set("Bridge:Servers:drive:Files:Uploads:store_files", "files");
        _config.Set("Bridge:Servers:drive:Files:Downloads:fetch_file:mode", "stash");
        _bridge = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Bridge:HostToken", HostToken);
            b.ConfigureAppConfiguration((_, c) => c.Add(_config));
        });
        _http = _bridge.CreateClient();
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", HostToken);
        for (var deadline = DateTime.UtcNow.AddSeconds(15); !(await SearchAsync()).Servers.Single().Connected;)
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail("The files server did not connect.");
            await Task.Delay(100);
        }
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        _bridge.Dispose();
        await _server.DisposeAsync();
        await _workspace.DisposeAsync();
        TestData.Delete(_data);
    }

    private void AllowWrites()
    {
        _config.Set("Bridge:Autonomy:drive:Server", "drive");
        _config.Set("Bridge:Autonomy:drive:Tool", "*");
        _config.Reload();
    }

    private async Task<McpSearchResponse> SearchAsync()
    {
        using var response = await _http.PostAsJsonAsync("/mcp/search", new { query = "", server = "drive" });
        return (await response.Content.ReadFromJsonAsync<McpSearchResponse>())!;
    }

    private async Task<McpCallResponse> CallAsync(string tool, object arguments)
    {
        using var response = await _http.PostAsJsonAsync("/mcp/call", new { server = "drive", tool, arguments, session = "s1" });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<McpCallResponse>())!;
    }

    [TestMethod]
    public async Task Search_SaysWhatTheBridgeDoesWithTheFiles()
    {
        var tools = (await SearchAsync()).Tools;

        StringAssert.Contains(tools.Single(t => t.Name == "store_files").Description, "{\"path\": \"<workspace path>\"}");
        StringAssert.Contains(tools.Single(t => t.Name == "fetch_file").Description, "under inbox/");
    }

    [TestMethod]
    public async Task WorkspaceFiles_GoInline_WhenSmall_AndStaged_WhenLarge()
    {
        AllowWrites();
        var big = new byte[300_000];
        Random.Shared.NextBytes(big);
        _workspace.Files["notes/small.txt"] = "hello"u8.ToArray();
        _workspace.Files["docs/big.bin"] = big;

        var result = await CallAsync("store_files", new { files = new object[] { new { path = "notes/small.txt" }, new { path = "docs/big.bin", name = "renamed.bin" } } });

        Assert.IsFalse(result.IsError, result.Content[0].Text);
        var received = _server.Received.ToArray();
        Assert.AreEqual(("small.txt", "hello"), (received[0].Name, System.Text.Encoding.UTF8.GetString(received[0].Bytes)));
        Assert.AreEqual(("renamed.bin", true), (received[1].Name, received[1].Staged));
        CollectionAssert.AreEqual(big, received[1].Bytes);
    }

    [TestMethod]
    public async Task AnUpload_WaitsForApproval_BeforeAnyFileIsRead()
    {
        _workspace.Files["notes/small.txt"] = "hello"u8.ToArray();

        var result = await CallAsync("store_files", new { files = new object[] { new { path = "notes/small.txt" } } });

        Assert.AreEqual("waiting-for-approval", result.Error);
        Assert.AreEqual(0, _workspace.Reads);
    }

    [TestMethod]
    public async Task AMissingWorkspaceFile_FailsTheCall_BeforeTheToolRuns()
    {
        AllowWrites();

        var result = await CallAsync("store_files", new { files = new object[] { new { path = "nope.pdf" } } });

        Assert.AreEqual("invalid-arguments", result.Error);
        StringAssert.Contains(result.Content[0].Text, "files[0].path 'nope.pdf'");
        Assert.IsEmpty(_server.Received);
    }

    [TestMethod]
    public async Task ADownload_IsStashed_SavedUnderInbox_AndDroppedFromTheServer()
    {
        var bytes = new byte[500_000];
        Random.Shared.NextBytes(bytes);
        _server.Document = bytes;

        // The model's mode is replaced: the bridge always fetches the file itself.
        var result = await CallAsync("fetch_file", new { name = "Q4 report.pdf", mode = "inline" });

        Assert.IsFalse(result.IsError, result.Content[0].Text);
        Assert.AreEqual("stash", _server.LastMode);
        var answer = JsonNode.Parse(result.Content.Single().Text!)!.AsObject();
        var saved = (string)answer["savedTo"]!;
        StringAssert.Matches(saved, new System.Text.RegularExpressions.Regex(@"^inbox/[0-9a-f]{8}/Q4 report\.pdf$"));
        Assert.IsFalse(answer.ContainsKey("attachmentId"));
        CollectionAssert.AreEqual(bytes, _workspace.Files[saved]);
        Assert.IsEmpty(_server.Staged, "the staged copy is dropped once saved");
    }

    [TestMethod]
    public async Task AWorkspaceThatCantBeReached_FailsTheCall_InWords()
    {
        _server.Document = [1, 2, 3];
        await _workspace.DisposeAsync();

        var result = await CallAsync("fetch_file", new { name = "a.pdf" });

        Assert.AreEqual("failed", result.Error);
        StringAssert.Contains(result.Content[0].Text, "could not be saved to the workspace");
    }

    [TestMethod]
    public async Task AStagingPathThatLeavesTheServer_IsRefused_BeforeAnyKeyIsSent()
    {
        // Defense in depth: Problem() refuses a staging path that leaves the server when it is
        // saved, but settings can arrive another way. SendServerAsync compares the resolved
        // target's origin with the server's URL and refuses — attaching no header — when they
        // differ. The recording handler below stands in for the network: it must see no request.
        var handler = new RecordingHandler();
        var services = new ServiceCollection();
        services.AddOptions();
        services.Configure<BridgeOptions>(o => o.Workspace = new WorkspaceSettings { Url = "http://workspace.invalid", Token = "tok" });
        services.AddHttpClient(McpFiles.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        var provider = services.BuildServiceProvider();
        var files = new McpFiles(provider.GetRequiredService<IHttpClientFactory>(),
            provider.GetRequiredService<IOptionsMonitor<BridgeOptions>>(), NullLogger<McpFiles>.Instance);

        // The server's own URL is one origin; the staging path redirects the request — and the
        // server's key — to another. Fetching the staged attachment must be refused, not sent.
        var settings = new McpServerSettings { Url = "http://127.0.0.1:1/mcp", Headers = { ["X-Api-Key"] = FilesServer.Key } };
        settings.Files.EndpointPath = "//elsewhere.example/attachments";
        settings.Files.Downloads["fetch_tool"] = new();
        var answered = new McpCallResponse(false, null, [new McpContentItem("text", """{"attachmentId":"abc123","name":"f.pdf"}""")]);

        var result = await files.CompleteAsync("drive", settings, "fetch_tool", answered, CancellationToken.None);

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(result.Content[0].Text, "another origin");
        Assert.IsEmpty(handler.Requests, "the other origin was never contacted, so the server's key never left the bridge");
    }

    /// <summary>Records every request the bridge sends through it, so a test can prove none was.</summary>
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage());
        }
    }

    /// <summary>An MCP server with a staging endpoint and two tools that use it.</summary>
    private sealed class FilesServer : IAsyncDisposable
    {
        public const string Key = "files-key";
        private WebApplication? _app;

        public sealed record Upload(string Name, byte[] Bytes, bool Staged);

        public ConcurrentDictionary<string, (string Name, byte[] Bytes)> Staged { get; } = new();

        public ConcurrentQueue<Upload> Received { get; } = new();

        public byte[] Document { get; set; } = [];

        public string? LastMode { get; set; }

        public string Url { get; private set; } = "";

        public async Task StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = ["--urls=http://127.0.0.1:0"] });
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton(this);
            builder.Services.AddMcpServer().WithHttpTransport().WithTools<FilesTools>();
            _app = builder.Build();
            _app.Use(async (context, next) =>
            {
                if (context.Request.Headers["X-Api-Key"] != Key)
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                else
                    await next(context);
            });
            _app.MapPost("/attachments", async (HttpRequest request) =>
            {
                var form = await request.ReadFormAsync();
                var file = form.Files.Single();
                using var memory = new MemoryStream();
                await file.CopyToAsync(memory);
                var id = Guid.NewGuid().ToString("N");
                Staged[id] = (file.FileName, memory.ToArray());
                return Results.Created($"/attachments/{id}", new { attachmentId = id, name = file.FileName, size = memory.Length });
            }).DisableAntiforgery();
            _app.MapGet("/attachments/{id}", (string id) =>
                Staged.TryGetValue(id, out var file) ? Results.File(file.Bytes, "application/octet-stream", file.Name) : Results.NotFound());
            _app.MapDelete("/attachments/{id}", (string id) => Staged.TryRemove(id, out _) ? Results.NoContent() : Results.NotFound());
            _app.MapMcp("/mcp");
            await _app.StartAsync();
            Url = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First() + "/mcp";
        }

        public async ValueTask DisposeAsync()
        {
            if (_app is not null)
                await _app.DisposeAsync();
        }
    }

    [McpServerToolType]
    private sealed class FilesTools(FilesServer server)
    {
        [McpServerTool(Name = "store_files"), ToolDescription("Store files.")]
        public string StoreFiles(JsonElement[] files)
        {
            foreach (var file in files)
            {
                var name = file.GetProperty("name").GetString()!;
                if (file.TryGetProperty("attachmentId", out var id))
                {
                    server.Staged.TryRemove(id.GetString()!, out var staged);
                    server.Received.Enqueue(new(name, staged.Bytes, true));
                }
                else
                {
                    server.Received.Enqueue(new(name, Convert.FromBase64String(file.GetProperty("base64Content").GetString()!), false));
                }
            }
            return $"stored {files.Length}";
        }

        [McpServerTool(Name = "fetch_file", ReadOnly = true), ToolDescription("Fetch a file.")]
        public string FetchFile(string name, string mode = "file")
        {
            server.LastMode = mode;
            var id = Guid.NewGuid().ToString("N");
            server.Staged[id] = (name, server.Document);
            return JsonSerializer.Serialize(new { name, size = server.Document.Length, attachmentId = id, expiresAt = DateTimeOffset.UtcNow.AddMinutes(30), note = "fetch it" });
        }
    }

    /// <summary>The sandbox's file API, as the bridge's token reaches it.</summary>
    private sealed class FakeWorkspace : IAsyncDisposable
    {
        private WebApplication? _app;

        public ConcurrentDictionary<string, byte[]> Files { get; } = new();

        public int Reads;

        public string Url { get; private set; } = "";

        public async Task StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = ["--urls=http://127.0.0.1:0"] });
            builder.Logging.ClearProviders();
            _app = builder.Build();
            _app.Use(async (context, next) =>
            {
                if (context.Request.Headers.Authorization != $"Bearer {WorkspaceToken}")
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                else
                    await next(context);
            });
            _app.MapGet("/files/raw", (string path) =>
            {
                Interlocked.Increment(ref Reads);
                return Files.TryGetValue(path, out var bytes)
                    ? Results.File(bytes, "application/octet-stream")
                    : Results.Text($"'{path}' does not exist.", statusCode: 404);
            });
            _app.MapPut("/files", async (string path, HttpRequest request) =>
            {
                using var memory = new MemoryStream();
                await request.Body.CopyToAsync(memory);
                Files[path] = memory.ToArray();
                return Results.NoContent();
            });
            await _app.StartAsync();
            Url = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        }

        public async ValueTask DisposeAsync()
        {
            if (_app is not null)
                await _app.DisposeAsync();
        }
    }
}
