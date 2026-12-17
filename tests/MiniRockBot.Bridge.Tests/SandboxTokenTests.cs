using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using MiniRockBot.Bridge.Mcp;

namespace MiniRockBot.Bridge.Tests;

/// <summary>
/// The sandbox's token (what <c>rb</c> presents) reaches MCP search and call, the same path as
/// the Host's, and nothing else: not the model passthrough, not sign-ins.
/// </summary>
[TestClass]
public sealed class SandboxTokenTests
{
    private const string HostToken = "host-token";
    private const string SandboxToken = "sandbox-token";

    private McpHarness _server = null!;
    private WebApplicationFactory<Program> _bridge = null!;

    [TestInitialize]
    public async Task Init()
    {
        _server = new McpHarness();
        await _server.StartAsync();
        _bridge = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Bridge:HostToken", HostToken);
            b.UseSetting("Bridge:DataDirectory", TestData.NewDirectory());
            b.UseSetting("Bridge:SandboxToken", SandboxToken);
            b.UseSetting("Bridge:Servers:notes:Url", _server.Url);
            b.UseSetting("Bridge:Models:strong:Provider", "Anthropic");
            b.UseSetting("Bridge:Models:strong:Endpoint", "http://127.0.0.1:9");
        });
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        _bridge.Dispose();
        await _server.DisposeAsync();
    }

    private HttpClient Client(string token)
    {
        var client = _bridge.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task TheSandboxToken_SearchesAndCalls()
    {
        using var rb = Client(SandboxToken);
        var deadline = DateTime.UtcNow.AddSeconds(15);
        McpSearchResponse? found;
        do
        {
            using var search = await rb.PostAsJsonAsync("/mcp/search", new { query = "notes" });
            Assert.AreEqual(HttpStatusCode.OK, search.StatusCode);
            found = await search.Content.ReadFromJsonAsync<McpSearchResponse>();
            if (found!.Servers.Single().Connected)
                break;
            await Task.Delay(100);
        } while (DateTime.UtcNow < deadline);
        Assert.IsTrue(found.Tools.Any(t => t.Name == "read_notes"));

        using var call = await rb.PostAsJsonAsync("/mcp/call", new { server = "notes", tool = "read_notes", session = "s1", run = "r1" });
        Assert.AreEqual(HttpStatusCode.OK, call.StatusCode);
        var result = (await call.Content.ReadFromJsonAsync<McpCallResponse>())!;
        Assert.IsFalse(result.IsError, result.Error);
        Assert.AreEqual(1, _server.State.Reads);
    }

    [TestMethod]
    public async Task TheSandboxToken_OpensNothingElse()
    {
        using var rb = Client(SandboxToken);

        using var model = await rb.PostAsync("/llm/strong/v1/messages", JsonContent.Create(new { }));
        using var signIn = await rb.PostAsJsonAsync("/mcp/signin/start", new { server = "notes", redirectUri = "http://127.0.0.1/cb" });
        using var list = await rb.GetAsync("/mcp/signin");
        using var signOut = await rb.PostAsJsonAsync("/mcp/signout", new { server = "notes" });

        Assert.AreEqual(HttpStatusCode.Unauthorized, model.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, signIn.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, list.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, signOut.StatusCode);
    }

    [TestMethod]
    public async Task TokensMadeEqualByAReload_RefuseEveryone()
    {
        var config = new LiveConfig();
        using var bridge = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Bridge:HostToken", HostToken);
            b.UseSetting("Bridge:DataDirectory", TestData.NewDirectory());
            b.ConfigureAppConfiguration((_, c) => c.Add(config));
        });
        using var client = bridge.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", HostToken);

        config.Set("Bridge:SandboxToken", HostToken);
        config.Reload();
        using var model = await client.PostAsync("/llm/strong/v1/messages", JsonContent.Create(new { }));

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, model.StatusCode, "the sandbox's token would pass as the Host's");
    }

    [TestMethod]
    public void ASandboxTokenEqualToTheHostToken_IsRefusedAtStartup()
    {
        using var bad = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Bridge:HostToken", HostToken);
            b.UseSetting("Bridge:DataDirectory", TestData.NewDirectory());
            b.UseSetting("Bridge:SandboxToken", HostToken);
        });

        var error = Assert.ThrowsExactly<InvalidOperationException>(() => bad.CreateClient());
        StringAssert.Contains(error.Message, "must differ");
    }
}
