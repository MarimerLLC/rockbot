using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using MiniRockBot.Bridge.Mcp;
using MiniRockBot.TestMcp;

namespace MiniRockBot.Bridge.Tests;

/// <summary><c>POST /mcp/read</c>: listing and reading the resources a server publishes.</summary>
[TestClass]
public sealed class McpReadTests
{
    private const string HostToken = "host-token";
    private const string SandboxToken = "sandbox-token";

    private McpHarness _resources = null!;
    private McpHarness _plain = null!;
    private WebApplicationFactory<Program> _bridge = null!;
    private HttpClient _http = null!;
    private readonly string _data = TestData.NewDirectory();

    [TestInitialize]
    public async Task Init()
    {
        _resources = new McpHarness { Watchable = true };
        await _resources.StartAsync();
        _resources.Watches.Set("credentials", "bluesky-rocky: Bluesky (bsky.app)");
        _plain = new McpHarness();
        await _plain.StartAsync();

        var config = new LiveConfig();
        config.Set("Bridge:DataDirectory", _data);
        config.Set("Bridge:ReconnectSweepSeconds", "1");
        config.Set("Bridge:Servers:docs:Url", _resources.Url);
        config.Set("Bridge:Servers:plain:Url", _plain.Url);
        _bridge = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Bridge:HostToken", HostToken);
            b.UseSetting("Bridge:SandboxToken", SandboxToken);
            b.ConfigureAppConfiguration((_, c) => c.Add(config));
        });
        _http = _bridge.CreateClient();
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", HostToken);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while ((await SearchAsync()).Servers.Count(s => s.Connected) < 2)
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail("Timed out waiting for both servers to connect.");
            await Task.Delay(100);
        }
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        _bridge.Dispose();
        await _resources.DisposeAsync();
        await _plain.DisposeAsync();
        TestData.Delete(_data);
    }

    private async Task<McpSearchResponse> SearchAsync()
    {
        using var response = await _http.PostAsJsonAsync("/mcp/search", new { query = "" });
        return (await response.Content.ReadFromJsonAsync<McpSearchResponse>())!;
    }

    private async Task<McpCallResponse> ReadAsync(object body, HttpClient? http = null)
    {
        using var response = await (http ?? _http).PostAsJsonAsync("/mcp/read", body);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<McpCallResponse>())!;
    }

    private static string Text(McpCallResponse response) => string.Join("\n", response.Content.Select(c => c.Text));

    [TestMethod]
    public async Task Search_says_which_servers_publish_resources()
    {
        var servers = (await SearchAsync()).Servers;

        Assert.IsTrue(servers.Single(s => s.Name == "docs").Resources);
        Assert.IsTrue(servers.Single(s => s.Name == "docs").Prompts);
        Assert.IsFalse(servers.Single(s => s.Name == "plain").Resources);
        Assert.IsFalse(servers.Single(s => s.Name == "plain").Prompts);
    }

    [TestMethod]
    public async Task Without_a_uri_the_server_lists_its_resources_and_templates()
    {
        var listed = await ReadAsync(new { server = "docs" });

        Assert.IsFalse(listed.IsError, Text(listed));
        StringAssert.Contains(Text(listed), "Resource templates on docs");
        StringAssert.Contains(Text(listed), WatchableResources.UriPrefix + "{name}");
    }

    [TestMethod]
    public async Task A_resource_is_read_as_text()
    {
        var read = await ReadAsync(new { server = "docs", uri = WatchableResources.UriFor("credentials") });

        Assert.IsFalse(read.IsError, Text(read));
        StringAssert.Contains(Text(read), "bluesky-rocky: Bluesky (bsky.app)");
        StringAssert.Contains(Text(read), $"[resource {WatchableResources.UriFor("credentials")}");
    }

    [TestMethod]
    public async Task Prompts_are_listed_with_their_arguments_and_got_filled_in()
    {
        using var listResponse = await _http.PostAsJsonAsync("/mcp/prompt", new { server = "docs" });
        var listed = (await listResponse.Content.ReadFromJsonAsync<McpCallResponse>())!;
        StringAssert.Contains(Text(listed), "- review");
        StringAssert.Contains(Text(listed), "language (required): The language.");

        using var getResponse = await _http.PostAsJsonAsync("/mcp/prompt", new { server = "docs", name = "review", arguments = new { language = "C#" } });
        var got = (await getResponse.Content.ReadFromJsonAsync<McpCallResponse>())!;
        Assert.IsFalse(got.IsError, Text(got));
        StringAssert.Contains(Text(got), "[user]");
        StringAssert.Contains(Text(got), "Review this C# change for bugs.");

        using var plainResponse = await _http.PostAsJsonAsync("/mcp/prompt", new { server = "plain" });
        Assert.AreEqual("unsupported", (await plainResponse.Content.ReadFromJsonAsync<McpCallResponse>())!.Error);
    }

    [TestMethod]
    public async Task The_sandbox_token_may_read_too()
    {
        using var sandbox = _bridge.CreateClient();
        sandbox.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", SandboxToken);

        var read = await ReadAsync(new { server = "docs", uri = WatchableResources.UriFor("credentials") }, sandbox);

        Assert.IsFalse(read.IsError, Text(read));
    }

    [TestMethod]
    public async Task Failures_say_why()
    {
        var missing = await ReadAsync(new { server = "docs", uri = WatchableResources.UriFor("nothing") });
        Assert.IsTrue(missing.IsError);
        Assert.AreEqual("rejected", missing.Error);

        var plain = await ReadAsync(new { server = "plain" });
        Assert.AreEqual("unsupported", plain.Error);

        var unknown = await ReadAsync(new { server = "nope" });
        Assert.AreEqual("unknown-server", unknown.Error);
    }
}
