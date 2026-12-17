using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MiniRockBot.Bridge.Approvals;
using MiniRockBot.Bridge.Mcp;
using MiniRockBot.Bridge.Push;

namespace MiniRockBot.Bridge.Tests;

/// <summary>Push through ntfy: the agent's notify_user, approvals waiting, and rule proposals.</summary>
[TestClass]
public sealed class PushTests
{
    private const string HostToken = "host-token";
    private const string SandboxToken = "sandbox-token";
    private const string NtfyToken = "ntfy-secret";

    private readonly string _data = TestData.NewDirectory();
    private McpHarness _server = null!;
    private FakeNtfy _ntfy = null!;
    private LiveConfig _config = null!;
    private WebApplicationFactory<Program>? _bridge;
    private HttpClient _http = null!;

    [TestInitialize]
    public async Task Init()
    {
        _server = new McpHarness();
        await _server.StartAsync();
        _ntfy = new FakeNtfy();
        await _ntfy.StartAsync();
        _config = new LiveConfig();
        _config.Set("Bridge:DataDirectory", _data);
        _config.Set("Bridge:Servers:notes:Url", _server.Url);
        _config.Set("Bridge:Push:Url", _ntfy.Url);
        _config.Set("Bridge:Push:Token", NtfyToken);
        _config.Set("Bridge:Push:Topic", "agent");
        _config.Set("Bridge:Push:ApprovalTopic", "approvals");
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        _bridge?.Dispose();
        await _server.DisposeAsync();
        await _ntfy.DisposeAsync();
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
        _http = Client(HostToken);
    }

    private HttpClient Client(string token)
    {
        var client = _bridge!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<NotifyResponse> NotifyAsync(object body, HttpClient? client = null)
    {
        using var response = await (client ?? _http).PostAsJsonAsync("/push/notify", body);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<NotifyResponse>())!;
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Timed out waiting until {what}.");
            await Task.Delay(50);
        }
    }

    private async Task<string> WaitingCallAsync(object arguments)
    {
        await Until(() => _bridge!.Services.GetRequiredService<McpServerConnections>().TryGet("notes", out _), "notes is connected");
        using var response = await _http.PostAsJsonAsync("/mcp/call", new { server = "notes", tool = "send_note", arguments, session = "s1" });
        var result = (await response.Content.ReadFromJsonAsync<McpCallResponse>())!;
        Assert.AreEqual("waiting-for-approval", result.Error);
        var text = result.Content.Single().Text!;
        return text.Substring(text.IndexOf("apr-", StringComparison.Ordinal), 12);
    }

    [TestMethod]
    public async Task NotifyUser_PublishesToTheTopic_WithTheBridgesToken()
    {
        StartBridge();

        var result = await NotifyAsync(new { message = "The report is ready.", title = "Report", priority = "high", session = "s1" });

        Assert.IsTrue(result.Sent, result.Message);
        var sent = _ntfy.Received.Single();
        Assert.AreEqual(("agent", "Report", "The report is ready.", 4, $"Bearer {NtfyToken}"),
            (sent.Topic, sent.Title, sent.Message, sent.Priority, sent.Authorization));
    }

    [TestMethod]
    public async Task NotifyUser_IsRateLimited_AndSaysSo()
    {
        _config.Set("Bridge:Push:NotifyPerHour", "2");
        StartBridge();

        Assert.IsTrue((await NotifyAsync(new { message = "one" })).Sent);
        Assert.IsTrue((await NotifyAsync(new { message = "two" })).Sent);
        var third = await NotifyAsync(new { message = "three" });

        Assert.IsFalse(third.Sent);
        StringAssert.Contains(third.Message, "2 notifications have gone out in the last hour");
        Assert.HasCount(2, _ntfy.Received);
    }

    [TestMethod]
    public async Task NotifyUser_WithoutAPushChannel_OrWithTheServerDown_IsNotSent_AndSaysSo()
    {
        _config.Set("Bridge:Push:Url", "");
        StartBridge();
        StringAssert.Contains((await NotifyAsync(new { message = "hi" })).Message, "No push channel is configured");

        _config.Set("Bridge:Push:Url", "http://127.0.0.1:9");
        _config.Reload();
        var down = await NotifyAsync(new { message = "hi" });
        Assert.IsFalse(down.Sent);
        StringAssert.Contains(down.Message, "could not be reached");
    }

    [TestMethod]
    public async Task AFailedPush_DoesNotUseUpTheHour()
    {
        _config.Set("Bridge:Push:NotifyPerHour", "1");
        _config.Set("Bridge:Push:Url", "http://127.0.0.1:9");
        StartBridge();
        Assert.IsFalse((await NotifyAsync(new { message = "lost" })).Sent);

        _config.Set("Bridge:Push:Url", _ntfy.Url);
        _config.Reload();
        await Task.Delay(200);

        Assert.IsTrue((await NotifyAsync(new { message = "arrives" })).Sent);
    }

    [TestMethod]
    [DataRow("short", 4096, "short")]
    [DataRow("ééééé", 9, "ééé…")]
    [DataRow("a😀b", 5, "a…")]
    public void Cut_KeepsTheTextWithinNtfysBytes_OnACharacterBoundary(string text, int bytes, string expected)
    {
        var cut = PushService.Cut(text, bytes);

        Assert.AreEqual(expected, cut);
        Assert.IsLessThanOrEqualTo(bytes, System.Text.Encoding.UTF8.GetByteCount(cut));
    }

    [TestMethod]
    public async Task TheSandbox_CannotPush()
    {
        StartBridge();
        using var rb = Client(SandboxToken);

        using var response = await rb.PostAsJsonAsync("/push/notify", new { message = "spam" });

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.IsEmpty(_ntfy.Received);
    }

    [TestMethod]
    public async Task AWaitingCall_IsPushedToTheApprovalTopic_WithoutItsArguments_ByDefault()
    {
        StartBridge();

        var id = await WaitingCallAsync(new { text = "private words" });

        await Until(() => _ntfy.Received.Count == 1, "the approval is pushed");
        var sent = _ntfy.Received.Single();
        Assert.AreEqual(("approvals", "Approve notes/send_note?", 4), (sent.Topic, sent.Title, sent.Priority));
        StringAssert.Contains(sent.Message, $"minirockbot approve {id}");
        Assert.DoesNotContain("private words", sent.Message);
    }

    [TestMethod]
    public async Task IncludeArguments_ShowsThem_WithSecretsHidden()
    {
        _config.Set("Bridge:Push:IncludeArguments", "true");
        StartBridge();

        await WaitingCallAsync(new { text = "see you at noon", api_key = "k-123" });

        await Until(() => _ntfy.Received.Count == 1, "the approval is pushed");
        StringAssert.Contains(_ntfy.Received.Single().Message, "see you at noon");
        Assert.DoesNotContain("k-123", _ntfy.Received.Single().Message);
    }

    [TestMethod]
    public async Task AProposedRule_IsPushed()
    {
        StartBridge();
        for (var i = 0; i < 3; i++)
            (await _http.PostAsJsonAsync($"/approvals/{await WaitingCallAsync(new { text = "standup" })}/approve", new { })).Dispose();

        await Until(() => _ntfy.Received.Any(r => r.Title == "Rule proposed for notes/send_note"), "the proposal is pushed");
        StringAssert.Contains(_ntfy.Received.Single(r => r.Title.StartsWith("Rule")).Message, "\"text\":\"standup\"");
    }

    /// <summary>An ntfy server's JSON publish endpoint.</summary>
    internal sealed class FakeNtfy : IAsyncDisposable
    {
        private WebApplication? _app;
        private readonly ConcurrentQueue<Published> _received = new();

        public sealed record Published(string Topic, string Title, string Message, int Priority, string Authorization);

        public IReadOnlyList<Published> Received => [.. _received];

        public string Url { get; private set; } = "";

        public async Task StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = ["--urls=http://127.0.0.1:0"] });
            builder.Logging.ClearProviders();
            _app = builder.Build();
            _app.MapPost("/", (JsonElement body, HttpContext context) =>
            {
                _received.Enqueue(new Published(body.GetProperty("topic").GetString()!, body.GetProperty("title").GetString()!,
                    body.GetProperty("message").GetString()!, body.GetProperty("priority").GetInt32(),
                    context.Request.Headers.Authorization.ToString()));
                return Results.Ok();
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
