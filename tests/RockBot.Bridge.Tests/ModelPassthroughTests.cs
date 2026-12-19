using System.ClientModel;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using OpenAI;
using RockBot.Llm.Anthropic;

namespace RockBot.Bridge.Tests;

[TestClass]
public sealed class ModelPassthroughTests
{
    private const string HostToken = "host-token";
    private const string AnthropicKey = "sk-real-anthropic-key";
    private const string LocalKey = "local-key";

    private FakeProvider _provider = null!;
    private WebApplicationFactory<Program> _bridge = null!;

    [TestInitialize]
    public void Init()
    {
        _provider = new FakeProvider();
        _bridge = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Bridge:HostToken", HostToken);
            b.UseSetting("Bridge:DataDirectory", TestData.NewDirectory());
            b.UseSetting("Bridge:Models:strong:Provider", "Anthropic");
            b.UseSetting("Bridge:Models:strong:Endpoint", "https://anthropic.example");
            b.UseSetting("Bridge:Models:strong:ApiKey", AnthropicKey);
            b.UseSetting("Bridge:Models:local:Provider", "OpenAICompatible");
            b.UseSetting("Bridge:Models:local:Endpoint", "http://local.example/v1");
            b.UseSetting("Bridge:Models:local:ApiKey", LocalKey);
            b.ConfigureServices(s => s.AddHttpClient(ModelPassthrough.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _provider));
        });
    }

    [TestCleanup]
    public void Cleanup() => _bridge.Dispose();

    [TestMethod]
    public async Task TheAnthropicClient_WorksThroughTheBridge_AndOnlyTheBridgeSendsTheKey()
    {
        _provider.Respond = _ => Json("""
            {"id":"msg_1","type":"message","role":"assistant","model":"claude-test",
             "content":[{"type":"text","text":"hello from upstream"}],
             "stop_reason":"end_turn","usage":{"input_tokens":3,"output_tokens":4}}
            """);
        // The factory takes an endpoint, not an HttpClient, so the bridge listens on a real port here.
        _bridge.UseKestrel(0);
        _bridge.StartServer();
        var client = AnthropicChatClientFactory.Create(HostToken, "claude-test", $"{_bridge.ClientOptions.BaseAddress}llm/strong",
            reasoningEffort: null, new AnthropicProviderOptions(), sdkRetries: false, timeout: null);

        var response = await client.GetResponseAsync("hi");

        Assert.AreEqual("hello from upstream", response.Text);
        var sent = _provider.Requests.Single();
        Assert.AreEqual("https://anthropic.example/v1/messages", sent.Url);
        Assert.AreEqual(AnthropicKey, sent.Header("x-api-key"));
        Assert.IsNull(sent.Header("authorization"));
        Assert.IsNotNull(sent.Header("anthropic-version"));
        Assert.AreEqual(sent.Body.Length.ToString(), sent.Header("content-length"), "sent with its length, not chunked");
        Assert.DoesNotContain(HostToken, sent.AllHeaders);
        StringAssert.Contains(sent.Body, "claude-test");
    }

    [TestMethod]
    public async Task TheOpenAIClient_WorksThroughTheBridge_WithTheLocalKeyAsBearer()
    {
        _provider.Respond = _ => Json("""
            {"id":"c1","object":"chat.completion","created":1,"model":"m",
             "choices":[{"index":0,"message":{"role":"assistant","content":"local reply"},"finish_reason":"stop"}],
             "usage":{"prompt_tokens":1,"completion_tokens":2,"total_tokens":3}}
            """);
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri("http://bridge/llm/local"),
            Transport = new System.ClientModel.Primitives.HttpClientPipelineTransport(_bridge.CreateClient()),
        };
        var client = new OpenAIClient(new ApiKeyCredential(HostToken), options).GetChatClient("m").AsIChatClient();

        var response = await client.GetResponseAsync("hi");

        Assert.AreEqual("local reply", response.Text);
        var sent = _provider.Requests.Single();
        Assert.AreEqual("http://local.example/v1/chat/completions", sent.Url);
        Assert.AreEqual($"Bearer {LocalKey}", sent.Header("authorization"));
        Assert.DoesNotContain(HostToken, sent.AllHeaders);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("wrong-token")]
    public async Task AWrongOrMissingToken_IsRefused_AndNothingIsSent(string? token)
    {
        using var http = _bridge.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/llm/strong/v1/messages") { Content = new StringContent("{}") };
        if (token is not null)
            request.Headers.Add("x-api-key", token);

        using var response = await http.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.IsEmpty(_provider.Requests);
    }

    [TestMethod]
    [DataRow("/llm/nosuch/v1/messages")]
    [DataRow("/llm/strong/v1/models")]
    [DataRow("/llm/strong/v1/files")]
    [DataRow("/llm/local/v1/messages")]
    [DataRow("/llm/strong/v1/messages/../files")]
    public async Task OnlyConfiguredAliasesAndTheirCompletionPaths_AreReachable(string path)
    {
        using var http = _bridge.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent("{}") };
        request.Headers.Add("x-api-key", HostToken);

        using var response = await http.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.IsEmpty(_provider.Requests);
    }

    [TestMethod]
    public async Task OpenRoutersMessagesApi_GetsItsKeyAsBearer_AndRetryAfterComesBack()
    {
        using var bridge = _bridge.WithWebHostBuilder(b =>
        {
            b.UseSetting("Bridge:Models:openrouter:Provider", "Anthropic");
            b.UseSetting("Bridge:Models:openrouter:Endpoint", "https://openrouter.ai/api");
            b.UseSetting("Bridge:Models:openrouter:ApiKey", "sk-or-key");
        });
        _provider.Respond = _ =>
        {
            var throttled = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}") };
            throttled.Headers.Add("retry-after", "9");
            return throttled;
        };
        using var http = bridge.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/llm/openrouter/v1/messages") { Content = new StringContent("{}") };
        request.Headers.Add("x-api-key", HostToken);

        using var response = await http.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.AreEqual(TimeSpan.FromSeconds(9), response.Headers.RetryAfter?.Delta, "the Host reads the provider's retry hint");
        var sent = _provider.Requests.Single();
        Assert.AreEqual("Bearer sk-or-key", sent.Header("authorization"));
        Assert.IsNull(sent.Header("x-api-key"));
    }

    [TestMethod]
    public async Task AStreamedResponse_IsPassedOnAsItArrives()
    {
        var rest = new TaskCompletionSource();
        _provider.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new SlowStream(Encoding.UTF8.GetBytes("event: one\n\n"), rest.Task, Encoding.UTF8.GetBytes("event: two\n\n"))),
        };
        using var http = _bridge.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/llm/strong/v1/messages") { Content = new StringContent("{}") };
        request.Headers.Add("x-api-key", HostToken);

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        var first = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
        rest.SetResult();
        var remainder = await reader.ReadToEndAsync();

        Assert.AreEqual("event: one", first);
        StringAssert.Contains(remainder, "event: two");
    }

    [TestMethod]
    public async Task AnUnreachableProvider_IsA502_ThatNamesNoKey()
    {
        _provider.Respond = _ => throw new HttpRequestException("connection refused (anthropic.example:443)");
        using var http = _bridge.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/llm/strong/v1/messages") { Content = new StringContent("{}") };
        request.Headers.Add("x-api-key", HostToken);

        using var response = await http.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain(AnthropicKey, await response.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task Health_NeedsNoToken()
    {
        using var http = _bridge.CreateClient();
        Assert.AreEqual(HttpStatusCode.OK, (await http.GetAsync("/health")).StatusCode);
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    /// <summary>Stands in for the model provider: records what the bridge sent and answers.</summary>
    private sealed class FakeProvider : HttpMessageHandler
    {
        public List<SentRequest> Requests { get; } = [];

        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.OK);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
                .ToDictionary(h => h.Key.ToLowerInvariant(), h => string.Join(",", h.Value));
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            lock (Requests)
                Requests.Add(new SentRequest(request.RequestUri!.ToString(), headers, body));
            return Respond(request);
        }
    }

    private sealed record SentRequest(string Url, Dictionary<string, string> Headers, string Body)
    {
        public string? Header(string name) => Headers.GetValueOrDefault(name);

        public string AllHeaders => string.Join("\n", Headers.Select(h => $"{h.Key}: {h.Value}"));
    }

    /// <summary>Yields its first part, then waits before the second, like a model stream.</summary>
    private sealed class SlowStream(byte[] first, Task gate, byte[] second) : Stream
    {
        private int _part;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            switch (_part++)
            {
                case 0:
                    first.CopyTo(buffer);
                    return first.Length;
                case 1:
                    await gate.WaitAsync(ct);
                    second.CopyTo(buffer);
                    return second.Length;
                default:
                    return 0;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
