using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using RockBot.Ui.Services;

namespace RockBot.Ui.Tests;

/// <summary>The UI against a fake Host: the page shows a thread's history, and the token stays on the server.</summary>
[TestClass]
public sealed class ChatPageTests
{
    private const string Token = "ui-test-token";
    private WebApplication _host = null!;
    private string _hostUrl = "";
    private readonly ConcurrentQueue<string?> _authorizations = new();
    private WebApplicationFactory<Program> _ui = null!;
    private volatile string? _brokenThreads; // a content type to answer /agui/threads with garbage in

    [TestInitialize]
    public async Task Init()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _host = builder.Build();
        _host.Use(async (context, next) =>
        {
            _authorizations.Enqueue(context.Request.Headers.Authorization.ToString());
            await next();
        });
        _host.MapGet("/agui/threads", () => _brokenThreads is { } type ? Results.Text("<html>not json", type) : Results.Json(new
        {
            defaultModel = "strong",
            models = new[] { "strong", "local" },
            threads = new[]
            {
                new { id = "main", kind = "user", model = "strong", created = DateTimeOffset.UtcNow, lastActivity = DateTimeOffset.UtcNow, running = false },
                new { id = "schedule-1", kind = "schedule", model = "local", created = DateTimeOffset.UtcNow, lastActivity = DateTimeOffset.UtcNow, running = true },
            },
        }));
        _host.MapGet("/agui/threads/{id}/messages", (string id) => id == "main"
            ? Results.Json(new[]
            {
                new { seq = 1L, role = "user", text = "What is on today?", at = DateTimeOffset.UtcNow },
                new { seq = 2L, role = "assistant", text = "**Two** meetings.", at = DateTimeOffset.UtcNow },
            })
            : Results.NotFound());
        await _host.StartAsync();
        _hostUrl = _host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

        _ui = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Host:Url", _hostUrl);
            b.UseSetting("Host:AccessToken", Token);
        });
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await _ui.DisposeAsync();
        await _host.DisposeAsync();
    }

    [TestMethod]
    public async Task ThePage_ShowsTheMainThreadsHistory_AndTheThreadList()
    {
        using var client = _ui.CreateClient();
        using var response = await client.GetAsync("/");
        var html = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, html);

        StringAssert.Contains(html, "What is on today?");
        StringAssert.Contains(html, "<strong>Two</strong> meetings.");
        StringAssert.Contains(html, "schedule-1 (schedule)");
        Assert.DoesNotContain(Token, html, "the Host token never reaches the browser");
        Assert.IsGreaterThanOrEqualTo(2, _authorizations.Count);
        Assert.IsTrue(_authorizations.All(a => a == $"Bearer {Token}"));
    }

    [TestMethod]
    [DataRow("application/json")]
    [DataRow("text/html")]
    public async Task AnAnswerThatIsNotAThreadList_ShowsTheError_NotA500(string type)
    {
        _brokenThreads = type;
        using var client = _ui.CreateClient();
        using var response = await client.GetAsync("/");
        var html = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, html);
        StringAssert.Contains(html, "Can&#x27;t reach RockBot&#x27;s Host");
    }

    [TestMethod]
    public async Task Health_IsAnonymous()
    {
        using var client = _ui.CreateClient();
        using var response = await client.GetAsync("/health");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    [DataRow("", "token")]
    [DataRow("not a url", "token")]
    [DataRow("http://host:8080", "")]
    public void MissingConnectionSettings_AreRefused(string url, string token) =>
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            HostClient.Validate(new HostConnectionOptions { Url = url, AccessToken = token }));
}
