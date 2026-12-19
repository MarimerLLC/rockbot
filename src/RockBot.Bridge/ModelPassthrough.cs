using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace RockBot.Bridge;

/// <summary>
/// Forwards the Host's model calls to the provider with the real key, so the key stays in this
/// container. The request and the response pass through unchanged, streaming included; only the
/// credential is swapped. Only the configured aliases and their providers' completion paths are
/// reachable.
/// </summary>
public static class ModelPassthrough
{
    public const string HttpClientName = "upstream";

    /// <summary>Above the providers' own request limits (Anthropic's is 32 MB), so the bridge never refuses first.</summary>
    private const long MaxRequestBytes = 64 * 1024 * 1024;

    private static readonly Dictionary<string, string[]> AllowedPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Anthropic"] = ["v1/messages", "v1/messages/count_tokens"],
        ["OpenAICompatible"] = ["chat/completions"],
    };

    /// <summary>Request headers the provider needs; everything else (credentials included) stays behind.</summary>
    private static readonly string[] ForwardedRequestHeaders = ["accept", "anthropic-version", "anthropic-beta", "user-agent"];

    /// <summary>Response headers that describe this hop, not the content.</summary>
    private static readonly HashSet<string> HopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "connection", "keep-alive", "transfer-encoding", "content-length", "upgrade", "proxy-authenticate",
    };

    /// <summary>
    /// Gateways whose Anthropic Messages API takes their own key as <c>Authorization: Bearer</c>:
    /// OpenRouter reads an <c>x-api-key</c> as a direct Anthropic credential.
    /// Ported from MarimerLLC/rockbot src/RockBot.Llm.Anthropic/AnthropicChatClientFactory.cs at ff6c5cc.
    /// </summary>
    internal static bool UsesBearerAuth(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
        && (uri.Host.Equals("openrouter.ai", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".openrouter.ai", StringComparison.OrdinalIgnoreCase));

    public static void MapModelPassthrough(this WebApplication app) =>
        app.MapPost("/llm/{alias}/{**path}", ForwardAsync).RequireHostToken();

    private static async Task ForwardAsync(HttpContext context, string alias, string path,
        IOptionsMonitor<BridgeOptions> options, IHttpClientFactory clients, ILoggerFactory loggers)
    {
        if (!options.CurrentValue.Models.TryGetValue(alias, out var model)
            || !AllowedPaths.TryGetValue(model.Provider, out var allowed)
            || !allowed.Contains(path.TrimEnd('/'), StringComparer.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        var endpoint = !string.IsNullOrWhiteSpace(model.Endpoint) ? model.Endpoint
            : model.Provider == "Anthropic" ? "https://api.anthropic.com" : null;
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            await context.Response.WriteAsync($"Model '{alias}' has no endpoint configured in the bridge.");
            return;
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MaxRequestBytes;

        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{endpoint.TrimEnd('/')}/{path.TrimStart('/')}{context.Request.QueryString}")
        {
            Content = new StreamContent(context.Request.Body),
        };
        if (context.Request.ContentType is { } contentType)
            request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        // Sent with its length, not chunked: some OpenAI-compatible servers refuse chunked bodies.
        request.Content.Headers.ContentLength = context.Request.ContentLength;
        foreach (var name in ForwardedRequestHeaders)
        {
            if (context.Request.Headers.TryGetValue(name, out var value))
                request.Headers.TryAddWithoutValidation(name, (IEnumerable<string?>)value);
        }
        if (!string.IsNullOrWhiteSpace(model.ApiKey))
        {
            if (model.Provider == "Anthropic" && !UsesBearerAuth(endpoint))
                request.Headers.TryAddWithoutValidation("x-api-key", model.ApiKey);
            else
                request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {model.ApiKey}");
        }

        HttpResponseMessage response;
        try
        {
            response = await clients.CreateClient(HttpClientName)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !context.RequestAborted.IsCancellationRequested))
        {
            // The message names the host, never the key.
            loggers.CreateLogger(typeof(ModelPassthrough)).LogWarning("Model '{Alias}' is unreachable: {Message}", alias, ex.Message);
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            await context.Response.WriteAsync($"Model '{alias}' is unreachable from the bridge.");
            return;
        }

        using (response)
        {
            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var header in response.Headers.Concat(response.Content.Headers))
            {
                if (!HopHeaders.Contains(header.Key))
                    context.Response.Headers[header.Key] = header.Value.ToArray();
            }

            // Streamed responses go on as they arrive.
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            await using var body = await response.Content.ReadAsStreamAsync(context.RequestAborted);
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await body.ReadAsync(buffer, context.RequestAborted)) > 0)
            {
                await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }
        }
    }
}
