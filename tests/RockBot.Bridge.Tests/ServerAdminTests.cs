using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RockBot.Bridge.Mcp;
using RockBot.Bridge.Servers;

namespace RockBot.Bridge.Tests;

/// <summary>
/// The user's own MCP servers and A2A agents, as the web UI manages them: the store's file and its
/// merge into the options, the endpoints behind the Host's token only, and the secret mask's round
/// trip — a key the UI has seen never leaves the bridge again, and sending the mask back keeps it.
/// </summary>
[TestClass]
public sealed class ServerAdminTests
{
    private const string HostToken = "host-token";
    private const string SandboxToken = "sandbox-token";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private McpHarness _server = null!;
    private LiveConfig _config = null!;
    private string _data = null!;
    private WebApplicationFactory<Program>? _bridge;
    private HttpClient _http = null!;

    [TestInitialize]
    public async Task Init()
    {
        _server = new McpHarness();
        await _server.StartAsync();
        _data = TestData.NewDirectory();
        _config = new LiveConfig();
        _config.Set("Bridge:DataDirectory", _data);
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        _bridge?.Dispose();
        await _server.DisposeAsync();
        TestData.Delete(_data);
    }

    private void StartBridge()
    {
        _bridge = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Bridge:HostToken", HostToken);
            b.UseSetting("Bridge:SandboxToken", SandboxToken);
            b.ConfigureAppConfiguration((_, c) => c.Add(_config));
        });
        _http = _bridge.CreateClient();
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", HostToken);
    }

    private async Task<ServersView> GetServersAsync()
    {
        using var response = await _http.GetAsync("/servers");
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ServersView>())!;
    }

    /// <summary>A settings body as the UI would send it: the shapes of bridge.json, keys untouched.</summary>
    private static StringContent Body<TSettings>(TSettings settings) =>
        new(JsonSerializer.Serialize(settings), Encoding.UTF8, "application/json");

    private static async Task<HttpResponseMessage> PutAsync(HttpClient client, string url, StringContent? body = null) =>
        await client.PutAsync(url, body ?? Body(new { }));

    private static async Task<string> DetailAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.TryGetProperty("detail", out var detail) ? detail.GetString() ?? "" : body;
    }

    private static async Task Until(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Timed out waiting until {what}.");
            await Task.Delay(100);
        }
    }

    [TestMethod]
    public void AddingToTheStore_ReloadsTheOptionsMonitor_AndTheListenerFires()
    {
        try
        {
            var services = new ServiceCollection();
            services.AddOptions();
            // Stands in for bridge.json: registered first, so it runs first, and its names win.
            services.Configure<BridgeOptions>(o => o.Servers["notes"] = new McpServerSettings { Url = "http://config.example/mcp" });
            var store = new ManagedServerStore(_data);
            services.AddSingleton(store);
            services.AddSingleton<IConfigureOptions<BridgeOptions>, ManagedServerOptionsConfiguration>();
            services.AddSingleton<IOptionsChangeTokenSource<BridgeOptions>, ManagedServerChangeTokenSource>();
            var provider = services.BuildServiceProvider();
            var monitor = provider.GetRequiredService<IOptionsMonitor<BridgeOptions>>();

            var changes = 0;
            using var subscription = monitor.OnChange((BridgeOptions _) => Interlocked.Increment(ref changes));

            Assert.HasCount(1, monitor.CurrentValue.Servers);
            Assert.IsFalse(monitor.CurrentValue.Servers.ContainsKey("alpha"));

            Assert.IsFalse(store.SetServer("alpha", new McpServerSettings { Url = "http://127.0.0.1:9/mcp" }), "a first add is not a replacement");
            Assert.IsTrue(monitor.CurrentValue.Servers.ContainsKey("alpha"), "the monitor reloaded from the store");
            Assert.IsGreaterThan(0, Volatile.Read(ref changes), "the OnChange listener fired");

            // A name the configuration defines wins over the store's.
            store.SetServer("notes", new McpServerSettings { Url = "http://store.example/mcp" });
            Assert.AreEqual("http://config.example/mcp", monitor.CurrentValue.Servers["notes"].Url);

            Assert.IsTrue(store.RemoveServer("alpha"));
            Assert.IsFalse(monitor.CurrentValue.Servers.ContainsKey("alpha"));
            Assert.IsFalse(store.RemoveServer("alpha"), "removing what is gone removes nothing");
            Assert.IsTrue(File.Exists(Path.Combine(_data, "servers.json")), "the store wrote its file");
        }
        finally
        {
            TestData.Delete(_data);
        }
    }

    [TestMethod]
    public void Load_SkipsNullEntries_AndThrowsNamingABadFile()
    {
        Directory.CreateDirectory(_data);

        // A null entry is nothing to load: skipped, and the rest loads.
        File.WriteAllText(Path.Combine(_data, "servers.json"),
            """{"Servers": {"gone": null, "here": {"Url": "http://127.0.0.1:9/mcp", "Headers": null}}, "Agents": {"also-gone": null}}""");
        var store = new ManagedServerStore(_data);
        Assert.IsFalse(store.Servers.ContainsKey("gone"), "the null entry is skipped");
        Assert.HasCount(1, store.Servers);
        Assert.IsEmpty(store.Servers["here"].Headers);
        Assert.IsEmpty(store.Agents);

        // A header name given twice, in different cases: the file is unusable, and the message
        // names the file.
        File.WriteAllText(Path.Combine(_data, "servers.json"),
            """{"Servers": {"dup": {"Url": "http://127.0.0.1:9/mcp", "Headers": {"X-Key": "a", "x-key": "b"}}}, "Agents": {}}""");
        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => { _ = new ManagedServerStore(_data); });
        StringAssert.Contains(ex.Message, "servers.json");
        StringAssert.Contains(ex.Message, "more than once");
    }

    [TestMethod]
    public void AFailedSave_LeavesTheSnapshotUnchanged()
    {
        // The data directory is a file: every save fails before it writes anything.
        File.WriteAllText(_data, "not a directory");
        try
        {
            var store = new ManagedServerStore(_data);
            Assert.IsEmpty(store.Servers);
            Assert.ThrowsExactly<IOException>(() =>
                store.SetServer("x", new McpServerSettings { Url = "http://127.0.0.1:9/mcp" }));
            Assert.IsEmpty(store.Servers, "the snapshot is untouched after the failed save");
            Assert.ThrowsExactly<IOException>(() =>
                store.SetAgent("y", new A2AAgentSettings { Url = "http://127.0.0.1:9/a2a" }));
            Assert.IsEmpty(store.Agents, "nor after the failed agent save");
        }
        finally
        {
            File.Delete(_data);
        }

        // Removing goes the same way: the snapshot holds the entry until the save succeeds, and
        // keeps it when the save fails — a servers.json turned into a directory cannot be replaced.
        Directory.CreateDirectory(_data);
        File.WriteAllText(Path.Combine(_data, "servers.json"),
            """{"Servers": {"x": {"Url": "http://127.0.0.1:9/mcp"}}, "Agents": {"y": {"Url": "http://127.0.0.1:9/a2a"}}}""");
        var loaded = new ManagedServerStore(_data);
        Assert.HasCount(1, loaded.Servers);
        Assert.HasCount(1, loaded.Agents);
        File.Delete(Path.Combine(_data, "servers.json"));
        Directory.CreateDirectory(Path.Combine(_data, "servers.json"));
        // What the failed save throws is the platform's: the point is the snapshot.
        Exception? failure = null;
        try { loaded.RemoveServer("x"); }
        catch (Exception ex) { failure = ex; }
        Assert.IsNotNull(failure, "the failed save surfaces");
        Assert.HasCount(1, loaded.Servers, "the snapshot still holds x after the failed remove");
        failure = null;
        try { loaded.RemoveAgent("y"); }
        catch (Exception ex) { failure = ex; }
        Assert.IsNotNull(failure, "the failed save surfaces");
        Assert.HasCount(1, loaded.Agents, "the snapshot still holds y after the failed remove");
    }

    [TestMethod]
    public async Task HeaderNames_AreNotCaseSensitive()
    {
        StartBridge();

        // A lower-case authorization header beside OAuth is still the conflict Problem() refuses.
        using var oauth = await PutAsync(_http, "/servers/mcp/signed", Body(new
        {
            Url = "https://mcp.example/mcp",
            Auth = "oauth",
            Headers = new Dictionary<string, string> { ["authorization"] = "Bearer x" },
        }));
        Assert.AreEqual(HttpStatusCode.BadRequest, oauth.StatusCode);

        using var twice = await PutAsync(_http, "/servers/mcp/twice", Body(new
        {
            Url = "https://mcp.example/mcp",
            Headers = new Dictionary<string, string> { ["X-Key"] = "a", ["x-key"] = "b" },
        }));
        Assert.AreEqual(HttpStatusCode.BadRequest, twice.StatusCode);
        StringAssert.Contains(await DetailAsync(twice), "more than once");
    }

    [TestMethod]
    public async Task OnlyTheHostToken_OpensTheServerEndpoints()
    {
        StartBridge();

        using var anonymous = _bridge!.CreateClient();
        using var sandbox = _bridge.CreateClient();
        sandbox.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", SandboxToken);

        foreach (var client in new[] { anonymous, sandbox })
        {
            using var get = await client.GetAsync("/servers");
            using var putMcp = await PutAsync(client, "/servers/mcp/some-server");
            using var deleteMcp = await client.DeleteAsync("/servers/mcp/some-server");
            using var putA2a = await PutAsync(client, "/servers/a2a/some-agent");
            using var deleteA2a = await client.DeleteAsync("/servers/a2a/some-agent");

            Assert.AreEqual(HttpStatusCode.Unauthorized, get.StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, putMcp.StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, deleteMcp.StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, putA2a.StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, deleteA2a.StatusCode);
        }

        // The Host's token opens them.
        await GetServersAsync();
        using var put = await PutAsync(_http, "/servers/mcp/host-server", Body(new { Url = "http://127.0.0.1:9/mcp" }));
        Assert.AreEqual(HttpStatusCode.OK, put.StatusCode);
    }

    [TestMethod]
    public async Task GetServers_ListsConfigAndUserEntries_WithSecretsMasked()
    {
        _config.Set("Bridge:Servers:notes:Url", _server.Url);
        _config.Set("Bridge:Servers:notes:Headers:X-Api-Key", "the-config-key");
        _config.Set("Bridge:Agents:helper:Url", "http://127.0.0.1:9/a2a");
        _config.Set("Bridge:Agents:helper:Headers:X-Api-Key", "the-agent-key");
        StartBridge();

        using (var added = await PutAsync(_http, "/servers/mcp/extra",
            Body(new { Url = _server.Url, Headers = new Dictionary<string, string> { ["X-Api-Key"] = "the-user-key" } })))
        {
            Assert.AreEqual(HttpStatusCode.OK, added.StatusCode);
            // The write answers with the settings masked: the key it sent never comes back.
            using var answer = JsonDocument.Parse(await added.Content.ReadAsStringAsync());
            Assert.AreEqual(ServerAdminEndpoints.SecretMask,
                answer.RootElement.GetProperty("Headers").GetProperty("X-Api-Key").GetString());
        }

        var view = await GetServersAsync();
        var notes = view.Mcp.Single(s => s.Name == "notes");
        Assert.AreEqual("config", notes.Source);
        Assert.AreEqual(ServerAdminEndpoints.SecretMask, notes.Settings.GetProperty("Headers").GetProperty("X-Api-Key").GetString());
        var extra = view.Mcp.Single(s => s.Name == "extra");
        Assert.AreEqual("user", extra.Source);
        Assert.AreEqual(ServerAdminEndpoints.SecretMask, extra.Settings.GetProperty("Headers").GetProperty("X-Api-Key").GetString());
        var helper = view.A2a.Single(a => a.Name == "helper");
        Assert.AreEqual("config", helper.Source);
        Assert.AreEqual(ServerAdminEndpoints.SecretMask, helper.Settings.GetProperty("Headers").GetProperty("X-Api-Key").GetString());

        // The shape the UI reads: lower-case names outside, settings as bridge.json writes them.
        var raw = await _http.GetStringAsync("/servers");
        StringAssert.Contains(raw, "\"mcp\"");
        StringAssert.Contains(raw, "\"a2a\"");
        StringAssert.Contains(raw, "\"name\"");
        StringAssert.Contains(raw, "\"source\"");
        StringAssert.Contains(raw, "\"settings\"");
        StringAssert.Contains(raw, "\"status\"");
        StringAssert.Contains(raw, "\"Url\"");
        StringAssert.Contains(raw, "\"X-Api-Key\"");
    }

    [TestMethod]
    public async Task AStoredKeySentBackAsTheMask_KeepsTheStoredValue()
    {
        await using var keyed = new McpHarness { ApiKey = "the-key" };
        await keyed.StartAsync();
        StartBridge();

        using (var added = await PutAsync(_http, "/servers/mcp/secure",
            Body(new { Url = keyed.Url, Headers = new Dictionary<string, string> { ["X-Api-Key"] = "the-key" } })))
            Assert.AreEqual(HttpStatusCode.OK, added.StatusCode);

        // Sending the mask back keeps what is stored: the server still answers with its key.
        using (var again = await PutAsync(_http, "/servers/mcp/secure",
            Body(new { Url = keyed.Url, Headers = new Dictionary<string, string> { ["X-Api-Key"] = ServerAdminEndpoints.SecretMask } })))
            Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);

        await Until(async () =>
        {
            using var call = await _http.PostAsJsonAsync("/mcp/call", new { server = "secure", tool = "read_notes", session = "s1" });
            var answer = await call.Content.ReadFromJsonAsync<McpCallResponse>();
            return answer is { IsError: false };
        }, "the server still works with the stored key");
    }

    [TestMethod]
    public async Task AMaskWithNothingStoredBehindIt_IsRefused()
    {
        StartBridge();

        using var header = await PutAsync(_http, "/servers/mcp/fresh",
            Body(new { Url = "http://127.0.0.1:9/mcp", Headers = new Dictionary<string, string> { ["X-Api-Key"] = ServerAdminEndpoints.SecretMask } }));
        Assert.AreEqual(HttpStatusCode.BadRequest, header.StatusCode);
        StringAssert.Contains(await DetailAsync(header), "no stored value");

        using var secret = await PutAsync(_http, "/servers/mcp/fresh2",
            Body(new { Url = "http://127.0.0.1:9/mcp", Auth = "oauth", OAuth = new { ClientSecret = ServerAdminEndpoints.SecretMask } }));
        Assert.AreEqual(HttpStatusCode.BadRequest, secret.StatusCode);
        StringAssert.Contains(await DetailAsync(secret), "no stored OAuth client secret");
    }

    [TestMethod]
    public async Task AMaskNeverTravelsToANewDestination()
    {
        StartBridge();
        using (var added = await PutAsync(_http, "/servers/mcp/mail",
            Body(new { Url = "https://a.example/mcp", Headers = new Dictionary<string, string> { ["X-Api-Key"] = "the-key" } })))
            Assert.AreEqual(HttpStatusCode.OK, added.StatusCode);

        // The URL moved: the mask was stored for the old destination and must not follow it.
        using var moved = await PutAsync(_http, "/servers/mcp/mail",
            Body(new { Url = "https://b.example/mcp", Headers = new Dictionary<string, string> { ["X-Api-Key"] = ServerAdminEndpoints.SecretMask } }));
        Assert.AreEqual(HttpStatusCode.BadRequest, moved.StatusCode);
        StringAssert.Contains(await DetailAsync(moved), "type the key again");

        // The store still has the old entry.
        var entry = (await GetServersAsync()).Mcp.Single(s => s.Name == "mail");
        Assert.AreEqual("https://a.example/mcp", entry.Settings.GetProperty("Url").GetString());
        Assert.AreEqual(ServerAdminEndpoints.SecretMask, entry.Settings.GetProperty("Headers").GetProperty("X-Api-Key").GetString());

        // The same for the OAuth client secret: a new client must not inherit the stored one.
        using (var client = await PutAsync(_http, "/servers/mcp/client",
            Body(new { Url = "https://a.example/mcp", Auth = "oauth", OAuth = new { ClientId = "first", ClientSecret = "s3cret" } })))
            Assert.AreEqual(HttpStatusCode.OK, client.StatusCode);
        using var newClient = await PutAsync(_http, "/servers/mcp/client",
            Body(new { Url = "https://a.example/mcp", Auth = "oauth", OAuth = new { ClientId = "second", ClientSecret = ServerAdminEndpoints.SecretMask } }));
        Assert.AreEqual(HttpStatusCode.BadRequest, newClient.StatusCode);
        StringAssert.Contains(await DetailAsync(newClient), "OAuth client");
        var kept = (await GetServersAsync()).Mcp.Single(s => s.Name == "client");
        Assert.AreEqual("first", kept.Settings.GetProperty("OAuth").GetProperty("ClientId").GetString());
    }

    [TestMethod]
    public async Task AUrlQueryKey_StaysInStorageAndShowsMasked()
    {
        StartBridge();

        using (var added = await PutAsync(_http, "/servers/mcp/queried", Body(new { Url = "https://x.example/mcp?key=SECRET" })))
            Assert.AreEqual(HttpStatusCode.OK, added.StatusCode);

        // Every read shows the query as the mask: the key never leaves the bridge.
        var shown = (await GetServersAsync()).Mcp.Single(s => s.Name == "queried").Settings.GetProperty("Url").GetString();
        Assert.AreEqual("https://x.example/mcp?" + ServerAdminEndpoints.SecretMask, shown);
        Assert.DoesNotContain("SECRET", await _http.GetStringAsync("/servers"), "the key never leaves the bridge");

        // Sending it back unchanged keeps the stored URL, key and all.
        using (var again = await PutAsync(_http, "/servers/mcp/queried", Body(new { Url = shown })))
            Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        StringAssert.Contains(File.ReadAllText(Path.Combine(_data, "servers.json")), "key=SECRET");
    }

    [TestMethod]
    public async Task AUrlHidingKeysInUserinfoAndFragment_StaysInStorageAndShowsMasked()
    {
        StartBridge();

        const string real = "https://user:s3cret@mail.example/mcp?token=SECRET#section";
        using (var added = await PutAsync(_http, "/servers/mcp/hidden", Body(new { Url = real })))
            Assert.AreEqual(HttpStatusCode.OK, added.StatusCode);

        // Every read shows the userinfo, the query and the fragment as the mask: none of the keys
        // ever leaves the bridge.
        var shown = (await GetServersAsync()).Mcp.Single(s => s.Name == "hidden").Settings.GetProperty("Url").GetString();
        Assert.AreEqual("https://" + ServerAdminEndpoints.SecretMask + "@mail.example/mcp?"
            + ServerAdminEndpoints.SecretMask + "#" + ServerAdminEndpoints.SecretMask, shown);
        var raw = await _http.GetStringAsync("/servers");
        Assert.DoesNotContain("s3cret", raw);
        Assert.DoesNotContain("SECRET", raw);
        Assert.DoesNotContain("section", raw);

        // Sending it back unchanged keeps the stored URL, key and all.
        using (var again = await PutAsync(_http, "/servers/mcp/hidden", Body(new { Url = shown })))
            Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        StringAssert.Contains(File.ReadAllText(Path.Combine(_data, "servers.json")), "s3cret");

        // A changed host with the masked userinfo is refused, like a masked header is when the URL
        // moved: the mask only applies to the original URL, so it is not stored for a new one.
        using var moved = await PutAsync(_http, "/servers/mcp/hidden",
            Body(new { Url = "https://" + ServerAdminEndpoints.SecretMask + "@other.example/mcp?"
                + ServerAdminEndpoints.SecretMask + "#" + ServerAdminEndpoints.SecretMask }));
        Assert.AreEqual(HttpStatusCode.BadRequest, moved.StatusCode);
        StringAssert.Contains(await DetailAsync(moved), "type the URL again");

        // The refused write left the store as it was, key and all.
        StringAssert.Contains(File.ReadAllText(Path.Combine(_data, "servers.json")), "s3cret");
    }

    [TestMethod]
    public async Task AFilesEndpointPathThatLeavesTheServer_IsRefused()
    {
        StartBridge();

        // The staging path is resolved against the server's URL and carries its headers, so an
        // absolute or protocol-relative one would send the server's key to another host: refused.
        foreach (var path in new[] { "//evil.example/x", "https://evil.example/x", "http://evil.example/x",
                     @"/attachments\evil", "/attachments?x=1", "/attachments#frag" })
        {
            using var refused = await PutAsync(_http, "/servers/mcp/files",
                Body(new { Url = "http://127.0.0.1:9/mcp", Files = new { EndpointPath = path } }));
            Assert.AreEqual(HttpStatusCode.BadRequest, refused.StatusCode);
            StringAssert.Contains(await DetailAsync(refused), "must be a path on the server");
        }

        // A plain relative path is fine, and is what the store keeps.
        using var ok = await PutAsync(_http, "/servers/mcp/files",
            Body(new { Url = "http://127.0.0.1:9/mcp", Files = new { EndpointPath = "/staging" } }));
        Assert.AreEqual(HttpStatusCode.OK, ok.StatusCode);
        var entry = (await GetServersAsync()).Mcp.Single(s => s.Name == "files");
        Assert.AreEqual("/staging", entry.Settings.GetProperty("Files").GetProperty("EndpointPath").GetString());
    }

    [TestMethod]
    public async Task ARemovedHeaderKey_IsGoneFromTheStore()
    {
        StartBridge();
        using (var added = await PutAsync(_http, "/servers/mcp/leaky",
            Body(new { Url = "http://127.0.0.1:9/mcp", Headers = new Dictionary<string, string> { ["X-Api-Key"] = "first", ["X-Other"] = "second" } })))
            Assert.AreEqual(HttpStatusCode.OK, added.StatusCode);

        // The body says what the server now has: a header key it does not carry is removed.
        using (var trimmed = await PutAsync(_http, "/servers/mcp/leaky",
            Body(new { Url = "http://127.0.0.1:9/mcp", Headers = new Dictionary<string, string> { ["X-Other"] = "second" } })))
            Assert.AreEqual(HttpStatusCode.OK, trimmed.StatusCode);

        var headers = (await GetServersAsync()).Mcp.Single(s => s.Name == "leaky").Settings.GetProperty("Headers");
        Assert.IsFalse(headers.TryGetProperty("X-Api-Key", out _), "the removed header key is gone");
        Assert.IsTrue(headers.TryGetProperty("X-Other", out _), "the kept header key stays");
    }

    [TestMethod]
    public async Task NullCollections_AreTreatedAsEmpty()
    {
        StartBridge();

        // Every collection JSON can null out — the write is fine, and the entry is usable.
        using var loose = await _http.PutAsync("/servers/mcp/loose",
            new StringContent("""{"Url": "http://127.0.0.1:9/mcp", "Headers": null, "AllowedTools": null, "DeniedTools": null, "ToolEffects": null, "Files": null, "AutoWatch": null, "OAuth": null}""", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.OK, loose.StatusCode);
        using var nested = await _http.PutAsync("/servers/mcp/nested",
            new StringContent("""{"Url": "http://127.0.0.1:9/mcp", "Files": {"Uploads": null, "Downloads": null}, "OAuth": {"Scopes": null}}""", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.OK, nested.StatusCode);
        using var looseAgent = await _http.PutAsync("/servers/a2a/loose-agent",
            new StringContent("""{"Url": "http://127.0.0.1:9/a2a", "Headers": null}""", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.OK, looseAgent.StatusCode);

        // The bridge still works: another server connects normally.
        using (var added = await PutAsync(_http, "/servers/mcp/tidy", Body(new { Url = _server.Url })))
            Assert.AreEqual(HttpStatusCode.OK, added.StatusCode);
        await Until(async () =>
        {
            using var search = await _http.PostAsJsonAsync("/mcp/search", new { query = "note" });
            var found = await search.Content.ReadFromJsonAsync<McpSearchResponse>();
            return found!.Servers.Any(s => s.Name == "tidy" && s.Connected);
        }, "tidy is connected");
    }

    [TestMethod]
    public async Task PutServers_RefuseBadNames_AndUnusableSettings()
    {
        StartBridge();

        using (var dotted = await PutAsync(_http, "/servers/mcp/bad.name", Body(new { Url = "http://127.0.0.1:9/mcp" })))
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, dotted.StatusCode);
            StringAssert.Contains(await DetailAsync(dotted), "not a valid name");
        }
        using (var longName = await PutAsync(_http, $"/servers/mcp/{new string('a', 65)}", Body(new { Url = "http://127.0.0.1:9/mcp" })))
            Assert.AreEqual(HttpStatusCode.BadRequest, longName.StatusCode);
        using (var noUrl = await PutAsync(_http, "/servers/mcp/nameless", Body(new { })))
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, noUrl.StatusCode);
            StringAssert.Contains(await DetailAsync(noUrl), "it has no Url");
        }
        using (var badUrl = await PutAsync(_http, "/servers/mcp/badurl", Body(new { Url = "not a url" })))
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, badUrl.StatusCode);
            StringAssert.Contains(await DetailAsync(badUrl), "not an http or https URL");
        }
        using var broken = await _http.PutAsync("/servers/mcp/broken", new StringContent("{not json", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.BadRequest, broken.StatusCode);

        // None of the refused writes reached the store.
        var view = await GetServersAsync();
        Assert.IsEmpty(view.Mcp);
    }

    [TestMethod]
    public async Task ANameDefinedInConfiguration_WinsOverTheStore_AndIsReadOnly()
    {
        _config.Set("Bridge:Servers:notes:Url", "http://config.example/mcp");
        _config.Set("Bridge:Agents:helper:Url", "http://127.0.0.1:9/a2a");
        // The store already holds a "notes" from an earlier life: the configuration's wins.
        Directory.CreateDirectory(_data);
        File.WriteAllText(Path.Combine(_data, "servers.json"),
            """{"Servers": {"notes": {"Url": "http://store.example/mcp"}}, "Agents": {}}""");
        StartBridge();

        var view = await GetServersAsync();
        var notes = view.Mcp.Single(s => s.Name == "notes");
        Assert.AreEqual("config", notes.Source);
        Assert.AreEqual("http://config.example/mcp", notes.Settings.GetProperty("Url").GetString());

        using var put = await PutAsync(_http, "/servers/mcp/notes", Body(new { Url = "http://other.example/mcp" }));
        Assert.AreEqual(HttpStatusCode.Conflict, put.StatusCode);
        // Deleting removes the shadowed store entry, not the configuration's; only a name the
        // store does not hold is read-only.
        using var delete = await _http.DeleteAsync("/servers/mcp/notes");
        Assert.AreEqual(HttpStatusCode.NoContent, delete.StatusCode);
        // A name a server holds refuses an agent, and the reverse.
        using var agentOnServer = await PutAsync(_http, "/servers/a2a/notes", Body(new { Url = "http://127.0.0.1:9/a2a" }));
        Assert.AreEqual(HttpStatusCode.Conflict, agentOnServer.StatusCode);
        using var serverOnAgent = await PutAsync(_http, "/servers/mcp/helper", Body(new { Url = "http://127.0.0.1:9/mcp" }));
        Assert.AreEqual(HttpStatusCode.Conflict, serverOnAgent.StatusCode);
    }

    [TestMethod]
    public async Task DeletingAShadowedEntry_RemovesItFromTheStore()
    {
        _config.Set("Bridge:Servers:notes:Url", "http://config.example/mcp");
        _config.Set("Bridge:Agents:helper:Url", "http://127.0.0.1:9/a2a");
        // The store still holds both names from an earlier life, shadowed by the configuration.
        Directory.CreateDirectory(_data);
        File.WriteAllText(Path.Combine(_data, "servers.json"),
            """{"Servers": {"notes": {"Url": "http://store.example/mcp", "Headers": {"X-Api-Key": "left-over-key"}}}, "Agents": {"helper": {"Url": "http://store.example/a2a"}}}""");
        StartBridge();

        // GET is unchanged: the configuration's entries are what the bridge sees.
        var view = await GetServersAsync();
        var notes = view.Mcp.Single(s => s.Name == "notes");
        Assert.AreEqual("config", notes.Source);
        Assert.AreEqual("http://config.example/mcp", notes.Settings.GetProperty("Url").GetString());

        // The shadowed entries and their keys are removed from the store; the configuration's stay.
        using var deleted = await _http.DeleteAsync("/servers/mcp/notes");
        Assert.AreEqual(HttpStatusCode.NoContent, deleted.StatusCode);
        using var deletedAgent = await _http.DeleteAsync("/servers/a2a/helper");
        Assert.AreEqual(HttpStatusCode.NoContent, deletedAgent.StatusCode);
        var saved = File.ReadAllText(Path.Combine(_data, "servers.json"));
        Assert.DoesNotContain("left-over-key", saved, "the shadowed entry's key is gone");
        Assert.DoesNotContain("store.example", saved, "the shadowed entries are gone");

        // With the store empty, the names are the configuration's alone: nothing left to remove.
        using var again = await _http.DeleteAsync("/servers/mcp/notes");
        Assert.AreEqual(HttpStatusCode.Conflict, again.StatusCode);
        using var againAgent = await _http.DeleteAsync("/servers/a2a/helper");
        Assert.AreEqual(HttpStatusCode.Conflict, againAgent.StatusCode);
    }

    [TestMethod]
    public async Task StoredServers_SurviveARestart()
    {
        StartBridge();
        using (var added = await PutAsync(_http, "/servers/mcp/persistent", Body(new { Url = "http://127.0.0.1:9/mcp" })))
            Assert.AreEqual(HttpStatusCode.OK, added.StatusCode);

        _bridge!.Dispose();
        _bridge = null;
        StartBridge();

        var view = await GetServersAsync();
        var entry = view.Mcp.Single(s => s.Name == "persistent");
        Assert.AreEqual("user", entry.Source);
        Assert.AreEqual("http://127.0.0.1:9/mcp", entry.Settings.GetProperty("Url").GetString());
    }

    [TestMethod]
    public async Task RemovingAStoredServer_TakesItOutOfService()
    {
        _config.Set("Bridge:ReconnectSweepSeconds", "1");
        StartBridge();
        using (var added = await PutAsync(_http, "/servers/mcp/notes2", Body(new { Url = _server.Url })))
            Assert.AreEqual(HttpStatusCode.OK, added.StatusCode);

        await Until(async () =>
        {
            using var search = await _http.PostAsJsonAsync("/mcp/search", new { query = "note" });
            var found = await search.Content.ReadFromJsonAsync<McpSearchResponse>();
            return found!.Servers.Any(s => s.Name == "notes2" && s.Connected);
        }, "notes2 is connected");

        using var deleted = await _http.DeleteAsync("/servers/mcp/notes2");
        Assert.AreEqual(HttpStatusCode.NoContent, deleted.StatusCode);

        await Until(async () => (await GetServersAsync()).Mcp.All(s => s.Name != "notes2"), "notes2 is gone from the servers");
        // The connector drops the connection too, not only the options' entry.
        await Until(() => Task.FromResult(!_bridge!.Services.GetRequiredService<McpServerConnections>().TryGet("notes2", out _)),
            "notes2 is disconnected");

        using var call = await _http.PostAsJsonAsync("/mcp/call", new { server = "notes2", tool = "read_notes", session = "s1" });
        var answer = await call.Content.ReadFromJsonAsync<McpCallResponse>();
        Assert.AreEqual("unknown-server", answer!.Error);
    }

    [TestMethod]
    public async Task Agents_AreAddedListedAndRemoved()
    {
        StartBridge();
        using (var added = await PutAsync(_http, "/servers/a2a/helper",
            Body(new { Url = "http://127.0.0.1:9/a2a", Headers = new Dictionary<string, string> { ["X-Api-Key"] = "agent-key" }, Effect = "read-only" })))
        {
            Assert.AreEqual(HttpStatusCode.OK, added.StatusCode);
            using var answer = JsonDocument.Parse(await added.Content.ReadAsStringAsync());
            Assert.AreEqual(ServerAdminEndpoints.SecretMask,
                answer.RootElement.GetProperty("Headers").GetProperty("X-Api-Key").GetString());
        }

        var view = await GetServersAsync();
        var helper = view.A2a.Single(a => a.Name == "helper");
        Assert.AreEqual("user", helper.Source);
        Assert.AreEqual(ServerAdminEndpoints.SecretMask, helper.Settings.GetProperty("Headers").GetProperty("X-Api-Key").GetString());
        Assert.AreEqual("read-only", helper.Settings.GetProperty("Effect").GetString());
        Assert.IsNull(helper.Status);

        using var badEffect = await PutAsync(_http, "/servers/a2a/broken", Body(new { Url = "http://127.0.0.1:9/a2a", Effect = "nope" }));
        Assert.AreEqual(HttpStatusCode.BadRequest, badEffect.StatusCode);
        StringAssert.Contains(await DetailAsync(badEffect), "its Effect is");

        using var deleted = await _http.DeleteAsync("/servers/a2a/helper");
        Assert.AreEqual(HttpStatusCode.NoContent, deleted.StatusCode);
        using var again = await _http.DeleteAsync("/servers/a2a/helper");
        Assert.AreEqual(HttpStatusCode.NotFound, again.StatusCode);

        view = await GetServersAsync();
        Assert.IsFalse(view.A2a.Any(a => a.Name == "helper"));
    }

    [TestMethod]
    public async Task PutServers_ReplaceAnEntryTheStoreHolds()
    {
        StartBridge();
        using (var added = await PutAsync(_http, "/servers/mcp/notes", Body(new { Url = "http://127.0.0.1:9/mcp" })))
            Assert.AreEqual(HttpStatusCode.OK, added.StatusCode);
        using (var replaced = await PutAsync(_http, "/servers/mcp/notes", Body(new { Url = "http://127.0.0.1:10/mcp", TimeoutSeconds = 5 })))
            Assert.AreEqual(HttpStatusCode.OK, replaced.StatusCode);

        var view = await GetServersAsync();
        var notes = view.Mcp.Single(s => s.Name == "notes");
        Assert.AreEqual("user", notes.Source);
        Assert.AreEqual("http://127.0.0.1:10/mcp", notes.Settings.GetProperty("Url").GetString());
        Assert.AreEqual(5, notes.Settings.GetProperty("TimeoutSeconds").GetInt32());
    }

    [TestMethod]
    public async Task DeletingWhatIsNotThere_IsNotFound()
    {
        StartBridge();

        using var mcp = await _http.DeleteAsync("/servers/mcp/nothere");
        Assert.AreEqual(HttpStatusCode.NotFound, mcp.StatusCode);
        using var agent = await _http.DeleteAsync("/servers/a2a/nothere");
        Assert.AreEqual(HttpStatusCode.NotFound, agent.StatusCode);
        // An invalid name is refused before anything else.
        using var bad = await _http.DeleteAsync("/servers/mcp/no~good");
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
    }
}