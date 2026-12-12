using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MiniRockBot.Bridge.Mcp;
using ModelContextProtocol.Client;

namespace MiniRockBot.Bridge.Tests;

/// <summary>
/// The bridge against a real MCP server over HTTP: discovery, the call path and its error rules,
/// reconnects, configuration reload and list changes (audit lessons 1–9).
/// </summary>
[TestClass]
public sealed class McpGatewayTests
{
    private const string HostToken = "host-token";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private McpHarness _server = null!;
    private LiveConfig _config = null!;
    private WebApplicationFactory<Program>? _bridge;
    private HttpClient _http = null!;

    [TestInitialize]
    public async Task Init()
    {
        _server = new McpHarness();
        await _server.StartAsync();
        _config = new LiveConfig();
        _config.Set("Bridge:ReconnectSweepSeconds", "1");
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        _bridge?.Dispose();
        await _server.DisposeAsync();
    }

    private void UseNotesServer(string name = "notes", string? url = null)
    {
        _config.Set($"Bridge:Servers:{name}:Url", url ?? _server.Url);
        _config.Set($"Bridge:Servers:{name}:DeniedTools:0", "secret");
        _config.Set($"Bridge:Servers:{name}:TimeoutSeconds", "2");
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

    private async Task<McpSearchResponse> SearchAsync(string query, string? server = null)
    {
        using var response = await _http.PostAsJsonAsync("/mcp/search", new { query, server });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<McpSearchResponse>())!;
    }

    private async Task<McpCallResponse> CallAsync(string server, string tool, object? arguments = null)
    {
        using var response = await _http.PostAsJsonAsync("/mcp/call", new { server, tool, arguments, session = "s1" });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<McpCallResponse>())!;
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

    private Task Connected(string name = "notes") =>
        Until(async () => (await SearchAsync("")).Servers.Any(s => s.Name == name && s.Connected), $"{name} is connected");

    private McpClient? ClientOf(string name) =>
        _bridge!.Services.GetRequiredService<McpServerConnections>().TryGet(name, out var server) ? server.Client : null;

    private static string Text(McpCallResponse response) => string.Join("\n", response.Content.Select(c => c.Text));

    [TestMethod]
    public async Task Search_FindsTools_WithTheirEffects_AndNeverADeniedTool()
    {
        UseNotesServer();
        StartBridge();
        await Connected();

        var found = await SearchAsync("note");

        // Every tool of a server named "notes" scores a little; the two named for notes come first.
        CollectionAssert.AreEquivalent(new[] { "read_notes", "send_note" }, found.Tools.Take(2).Select(t => t.Name).ToArray());
        Assert.AreEqual("read-only", found.Tools.Single(t => t.Name == "read_notes").Effect);
        Assert.AreEqual("destructive", found.Tools.Single(t => t.Name == "send_note").Effect);
        StringAssert.Contains(found.Tools.Single(t => t.Name == "send_note").InputSchema.GetRawText(), "\"text\"");
        var server = found.Servers.Single();
        Assert.AreEqual("Harness", server.Title);
        Assert.AreEqual("9.9", server.Version);
        Assert.AreEqual("Harness instructions: notes are short.", server.Instructions);

        var listed = await SearchAsync("", "notes");
        Assert.HasCount(5, listed.Tools, "every tool but the denied one");
        Assert.IsEmpty((await SearchAsync("secret")).Tools);
    }

    [TestMethod]
    public async Task Call_ReturnsTheResult()
    {
        UseNotesServer();
        StartBridge();
        await Connected();

        var result = await CallAsync("notes", "send_note", new { text = "hi" });

        Assert.IsFalse(result.IsError);
        Assert.AreEqual("sent hi", Text(result));
        Assert.AreEqual(1, _server.State.Sends);
    }

    [TestMethod]
    public async Task Call_ADeniedTool_IsUnknown_AndNeverReachesTheServer()
    {
        // Audit lesson 7: a hidden tool was once callable by name.
        UseNotesServer();
        StartBridge();
        await Connected();

        var result = await CallAsync("notes", "secret");

        Assert.AreEqual("unknown-tool", result.Error);
        Assert.DoesNotContain("secret", Text(result).Replace("tool 'secret'", ""));
        Assert.AreEqual(0, _server.State.Secrets);
    }

    [TestMethod]
    public async Task Call_AnUnknownServer_OrArgumentsThatAreNotAnObject_IsRefused()
    {
        UseNotesServer();
        StartBridge();
        await Connected();

        var unknown = await CallAsync("nope", "read_notes");
        var badArguments = await CallAsync("notes", "send_note", "hi");

        Assert.AreEqual("unknown-server", unknown.Error);
        StringAssert.Contains(Text(unknown), "Servers: notes.");
        Assert.AreEqual("invalid-arguments", badArguments.Error);
    }

    [TestMethod]
    public async Task Call_ATimeout_IsReported_AndTheConnectionIsKept()
    {
        // Audit lesson 4: never reconnect or retry on a timeout.
        UseNotesServer();
        StartBridge();
        await Connected();
        var before = ClientOf("notes");

        var result = await CallAsync("notes", "slow", new { seconds = 10 });

        Assert.AreEqual("timeout", result.Error);
        StringAssert.Contains(Text(result), "within 2 seconds");
        Assert.AreSame(before, ClientOf("notes"));
    }

    [TestMethod]
    public async Task Call_AProtocolError_IsRejectedWithTheSchema_AndTheConnectionIsKept()
    {
        UseNotesServer();
        StartBridge();
        await Connected();
        var before = ClientOf("notes");

        var result = await CallAsync("notes", "picky", new { mode = "no" });

        Assert.AreEqual("rejected", result.Error);
        StringAssert.Contains(Text(result), "mode must be 'ok'");
        StringAssert.Contains(Text(result), "Its input schema");
        Assert.AreSame(before, ClientOf("notes"));
    }

    [TestMethod]
    public async Task Call_AfterTheServerRestarts_AReadOnlyCallWorks()
    {
        // The SDK re-initializes a session the server forgot; the bridge needs no reconnect for it.
        UseNotesServer();
        StartBridge();
        await Connected();
        var port = _server.Port;
        await _server.StopAsync();
        await _server.StartAsync(port);

        var result = await CallAsync("notes", "read_notes");

        Assert.IsFalse(result.IsError, Text(result));
        Assert.AreEqual("note one", Text(result));
        Assert.AreEqual(1, _server.State.Reads);
    }

    [TestMethod]
    public async Task Call_WhenTheConnectionFails_AReadOnlyCallIsReconnectedAndRetried()
    {
        // Audit lessons 3 and 4: any non-protocol failure reconnects; one transparent retry.
        UseNotesServer();
        StartBridge();
        await Connected();
        var before = ClientOf("notes");
        _server.FailNextCalls = 1;

        var result = await CallAsync("notes", "read_notes");

        Assert.IsFalse(result.IsError, Text(result));
        Assert.AreEqual("note one", Text(result));
        Assert.AreEqual(1, _server.State.Reads);
        Assert.AreNotSame(before, ClientOf("notes"), "reconnected");
    }

    [TestMethod]
    public async Task Call_WhenTheConnectionFails_ADestructiveCallIsReconnectedButNotRetried()
    {
        UseNotesServer();
        StartBridge();
        await Connected();
        var before = ClientOf("notes");
        _server.FailNextCalls = 1;

        var result = await CallAsync("notes", "send_note", new { text = "once" });

        Assert.AreEqual("failed", result.Error);
        StringAssert.Contains(Text(result), "may or may not have run");
        Assert.AreEqual(0, _server.State.Sends, "not retried");
        Assert.AreNotSame(before, ClientOf("notes"), "reconnected");
        Assert.AreEqual("sent again", Text(await CallAsync("notes", "send_note", new { text = "again" })));
    }

    [TestMethod]
    public async Task Call_AfterTheServerRestarts_ADestructiveCallRunsAtMostOnce()
    {
        UseNotesServer();
        StartBridge();
        await Connected();
        var port = _server.Port;
        await _server.StopAsync();
        await _server.StartAsync(port);

        var result = await CallAsync("notes", "send_note", new { text = "once" });

        Assert.IsLessThanOrEqualTo(1, _server.State.Sends);
        if (result.IsError)
        {
            Assert.AreEqual("failed", result.Error);
            StringAssert.Contains(Text(result), "may or may not have run");
        }
        else
        {
            Assert.AreEqual(1, _server.State.Sends);
        }
        Assert.IsFalse((await CallAsync("notes", "read_notes")).IsError, "the reconnected server serves the next call");
    }

    [TestMethod]
    public async Task Call_WhenTheServerIsDown_TheDeadConnectionIsDropped_AndTheSweepRestoresIt()
    {
        UseNotesServer();
        // Long enough for the SDK to give up on a refused connection (it retries for a few seconds).
        _config.Set("Bridge:Servers:notes:TimeoutSeconds", "30");
        StartBridge();
        await Connected();
        var port = _server.Port;
        await _server.StopAsync();

        var down = await CallAsync("notes", "read_notes");

        Assert.IsTrue(down.IsError);
        var server = (await SearchAsync("")).Servers.Single();
        Assert.IsFalse(server.Connected, $"not reported as connected on a dead client; the call said {down.Error}: {Text(down)}");
        Assert.AreEqual("the server could not be reached", server.Error);

        await _server.StartAsync(port);
        await Connected();
        Assert.AreEqual("note one", Text(await CallAsync("notes", "read_notes")));
    }

    [TestMethod]
    public async Task AServerThatNeverListsItsTools_TimesOut_WithoutHoldingUpTheOthers()
    {
        await using var stuck = new McpHarness { StallToolList = true };
        await stuck.StartAsync();
        _config.Set("Bridge:ConnectTimeoutSeconds", "2");
        _config.Set("Bridge:Servers:stuck:Url", stuck.Url);
        UseNotesServer();
        StartBridge();

        await Connected("notes");
        await Until(async () => (await SearchAsync("")).Servers.Single(s => s.Name == "stuck").Error?.StartsWith("the server") == true,
            "stuck times out");
        Assert.AreEqual("the server did not answer in time", (await SearchAsync("")).Servers.Single(s => s.Name == "stuck").Error);
    }

    [TestMethod]
    public async Task AServerDownAtStartup_IsConnectedByTheSweep()
    {
        // Audit lesson 2: settings are recorded before the first attempt, so the sweep retries it.
        var port = _server.Port;
        await _server.StopAsync();
        UseNotesServer(url: $"http://127.0.0.1:{port}/mcp");
        StartBridge();
        await Until(async () => (await SearchAsync("")).Servers.Single().Error is not null, "the failure is reported");
        var down = await CallAsync("notes", "read_notes");
        Assert.AreEqual("unavailable", down.Error);

        await _server.StartAsync(port);

        await Connected();
        Assert.AreEqual("note one", Text(await CallAsync("notes", "read_notes")));
    }

    [TestMethod]
    public async Task ConfigurationChanges_AddFilterAndRemoveServers_WithoutARestart()
    {
        StartBridge();
        Assert.IsEmpty((await SearchAsync("")).Servers);

        UseNotesServer();
        _config.Reload();
        await Connected();

        _config.Set("Bridge:Servers:notes:DeniedTools:1", "send_note");
        _config.Reload();
        await Until(async () => (await SearchAsync("note")).Tools.All(t => t.Name != "send_note"), "send_note is denied");
        Assert.AreEqual("unknown-tool", (await CallAsync("notes", "send_note", new { text = "x" })).Error);

        _config.RemovePrefix("Bridge:Servers:notes");
        _config.Reload();
        await Until(async () => (await SearchAsync("")).Servers.Count == 0, "notes is removed");
        Assert.AreEqual("unknown-server", (await CallAsync("notes", "read_notes")).Error);
    }

    [TestMethod]
    public async Task AToolListChange_IsPickedUp()
    {
        // The periodic refresh is minutes away; only list_changed can make this pass. The SDK server
        // advertises no listChanged for a static tool list, so the harness sends it from a tool.
        UseNotesServer();
        StartBridge();
        await Connected();

        _server.State.Ping = true;
        Assert.AreEqual("announced", Text(await CallAsync("notes", "announce")));

        await Until(async () => (await SearchAsync("ping")).Tools.Any(t => t.Name == "ping"), "ping is listed");
        Assert.AreEqual("pong", Text(await CallAsync("notes", "ping")));
    }

    [TestMethod]
    public async Task Headers_AreSent_AndARefusedKeyIsReported()
    {
        await using var keyed = new McpHarness { ApiKey = "right-key" };
        await keyed.StartAsync();
        _config.Set("Bridge:Servers:good:Url", keyed.Url);
        _config.Set("Bridge:Servers:good:Headers:X-Api-Key", "right-key");
        _config.Set("Bridge:Servers:bad:Url", keyed.Url);
        _config.Set("Bridge:Servers:bad:Headers:X-Api-Key", "wrong-key");
        StartBridge();

        await Connected("good");
        await Until(async () => (await SearchAsync("")).Servers.Single(s => s.Name == "bad").Error?.StartsWith("the server") == true, "bad fails");

        var bad = (await SearchAsync("")).Servers.Single(s => s.Name == "bad");
        Assert.IsFalse(bad.Connected);
        Assert.AreEqual("the server answered HTTP 401", bad.Error);
        Assert.DoesNotContain("wrong-key", bad.Error!);
    }

    [TestMethod]
    public async Task TheEndpoints_RequireTheHostToken()
    {
        UseNotesServer();
        StartBridge();
        using var anonymous = _bridge!.CreateClient();

        using var search = await anonymous.PostAsJsonAsync("/mcp/search", new { query = "note" });
        using var call = await anonymous.PostAsJsonAsync("/mcp/call", new { server = "notes", tool = "read_notes" });

        Assert.AreEqual(HttpStatusCode.Unauthorized, search.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, call.StatusCode);
        Assert.AreEqual(0, _server.State.Reads);
    }

    /// <summary>Configuration a test can change while the bridge runs, as an edited appsettings.json would.</summary>
    private sealed class LiveConfig : ConfigurationProvider, IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

        public void RemovePrefix(string prefix)
        {
            foreach (var key in Data.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                Data.Remove(key);
        }

        public void Reload() => OnReload();
    }
}
