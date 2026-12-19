using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenAI;
using RockBot.Kernel;
using RockBot.Llm.Anthropic;

namespace RockBot.Host.Tests;

[TestClass]
public sealed class ProviderErrorHandlerTests
{
    [TestMethod]
    public async Task ARateLimit_ReachesTheKernelWithItsRetryAfter_ThroughTheAnthropicSdk()
    {
        var stub = new Stub(HttpStatusCode.TooManyRequests, """{"type":"error","error":{"type":"rate_limit_error","message":"slow down"}}""",
            ("retry-after", "7"));
        var client = AnthropicChatClientFactory.Create("token", "claude-test", "http://bridge/llm/strong", null,
            new AnthropicProviderOptions(), sdkRetries: false, httpClient: ProviderErrorHandler.CreateClient(stub));

        var (kind, retryAfter) = ModelErrors.Classify(await FailAsync(client));

        Assert.AreEqual(ModelErrorKind.RateLimited, kind);
        Assert.AreEqual(TimeSpan.FromSeconds(7), retryAfter);
        Assert.AreEqual(1, stub.Calls, "the SDK does not retry");
    }

    [TestMethod]
    public async Task OutOfCredit_ReachesTheKernelAsQuota_ThroughTheOpenAISdk()
    {
        var stub = new Stub(HttpStatusCode.TooManyRequests, """{"error":{"code":"insufficient_quota"}}""", ("retry-after-ms", "1500"));
        var client = new OpenAIClient(new ApiKeyCredential("token"), new OpenAIClientOptions
        {
            Endpoint = new Uri("http://bridge/llm/local"),
            RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
            Transport = new HttpClientPipelineTransport(ProviderErrorHandler.CreateClient(stub)),
        }).GetChatClient("local-test").AsIChatClient();

        var (kind, retryAfter) = ModelErrors.Classify(await FailAsync(client));

        Assert.AreEqual(ModelErrorKind.QuotaExhausted, kind);
        Assert.AreEqual(TimeSpan.FromMilliseconds(1500), retryAfter);
        Assert.AreEqual(1, stub.Calls);
    }

    [TestMethod]
    public async Task ABadGateway_FromTheBridge_IsTransient()
    {
        var stub = new Stub(HttpStatusCode.BadGateway, "Model 'strong' is unreachable from the bridge.");
        var anthropic = AnthropicChatClientFactory.Create("t", "claude-test", "http://bridge/llm/strong", null,
            new AnthropicProviderOptions(), sdkRetries: false, httpClient: ProviderErrorHandler.CreateClient(stub));
        Assert.AreEqual(ModelErrorKind.Transient, ModelErrors.Classify(await FailAsync(anthropic)).Kind);
    }

    [TestMethod]
    public async Task AnOverloadedStream_IsTransient()
    {
        // Anthropic reports an overload that comes after the stream started as an SSE error event.
        var stub = new Stub(HttpStatusCode.OK,
            "event: error\ndata: {\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"Overloaded\"}}\n\n",
            ("content-type", "text/event-stream"));
        var client = AnthropicChatClientFactory.Create("t", "claude-test", "http://bridge/llm/strong", null,
            new AnthropicProviderOptions(), sdkRetries: false, httpClient: ProviderErrorHandler.CreateClient(stub));

        var error = await FailAsync(client);

        Assert.AreEqual(ModelErrorKind.Transient, ModelErrors.Classify(error).Kind, error.ToString());
    }

    [TestMethod]
    [DataRow("strong")]
    [DataRow("local")]
    public async Task EveryConfiguredModel_HandsTheKernelTheRetryAfter(string alias)
    {
        // A bridge that throttles everything, on a real port: the clients ModelConfiguration builds must
        // read the 429's retry-after (the SDKs' own exceptions don't carry it) and must not retry.
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var bridge = builder.Build();
        var calls = 0;
        bridge.MapPost("/llm/{alias}/{**path}", (HttpContext context) =>
        {
            Interlocked.Increment(ref calls);
            context.Response.Headers.RetryAfter = "11";
            return Results.StatusCode(429);
        });
        await bridge.StartAsync();
        var catalog = ModelConfiguration.Build(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bridge:Url"] = bridge.Urls.Single(), ["Bridge:Token"] = "t",
            ["Models:strong:Provider"] = "Anthropic", ["Models:strong:ModelId"] = "claude-test",
            ["Models:local:Provider"] = "OpenAICompatible", ["Models:local:ModelId"] = "local-test",
        }).Build(), NullLogger.Instance);

        var (kind, retryAfter) = ModelErrors.Classify(await FailAsync(catalog.Find(alias)!.Client));

        Assert.AreEqual(ModelErrorKind.RateLimited, kind);
        Assert.AreEqual(TimeSpan.FromSeconds(11), retryAfter);
        Assert.AreEqual(1, calls, "the SDK does not retry");
    }

    [TestMethod]
    public void UnknownFallbacks_AreDropped()
    {
        var catalog = ModelConfiguration.Build(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bridge:Url"] = "http://bridge", ["Bridge:Token"] = "t",
            ["Models:strong:ModelId"] = "claude-a", ["Models:strong:Fallbacks:0"] = "missing",
            ["Models:strong:Fallbacks:1"] = "strong", ["Models:strong:Fallbacks:2"] = "backup",
            ["Models:backup:ModelId"] = "claude-b",
        }).Build(), NullLogger.Instance);

        CollectionAssert.AreEqual(new[] { "backup" }, catalog.Find("strong")!.Fallbacks!.ToArray());
    }

    private static async Task<Exception> FailAsync(IChatClient client)
    {
        try
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            {
            }
        }
        catch (Exception ex)
        {
            return ex;
        }
        throw new AssertFailedException("the call did not fail");
    }

    private sealed class Stub(HttpStatusCode status, string body, params (string Name, string Value)[] headers) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var response = new HttpResponseMessage(status) { Content = new StringContent(body) };
            foreach (var (name, value) in headers)
                response.Headers.TryAddWithoutValidation(name, value);
            return Task.FromResult(response);
        }
    }
}
