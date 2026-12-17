// Ported from MarimerLLC/rockbot src/RockBot.Tools.Web/Brave/BraveSearchProvider.cs and
// src/RockBot.Tools.Web/SearchRetryPolicy.cs at ff6c5cc.
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiniRockBot.Web.Search;

/// <summary>One search result.</summary>
public sealed record SearchResult(string Title, string Url, string Snippet);

/// <summary>Why a search could not be done, in words the model can act on.</summary>
public sealed class SearchFailedException(string message) : Exception(message);

/// <summary>Web search through the Brave Search API, throttled and retried on 429/503.</summary>
internal sealed partial class BraveSearch
{
    internal const string HttpClientName = "brave";
    private const string BaseUrl = "https://api.search.brave.com/res/v1/web/search";

    private readonly IHttpClientFactory _http;
    private readonly WebOptions _options;
    private readonly ILogger<BraveSearch> _logger;
    private readonly TimeProvider _time;
    private readonly SearchThrottle _throttle;

    public BraveSearch(IHttpClientFactory http, WebOptions options, ILogger<BraveSearch> logger, TimeProvider? time = null)
    {
        _http = http;
        _options = options;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _throttle = new SearchThrottle(TimeSpan.FromMilliseconds(Math.Max(0, options.SearchMinIntervalMs)), _time);
    }

    /// <summary>The base URL, replaceable for tests.</summary>
    internal string Endpoint { get; init; } = BaseUrl;

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int count, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_options.BraveApiKey))
            throw new SearchFailedException(
                "Web search is not set up on this server: it has no Brave Search API key (Web:BraveApiKey). " +
                "web_fetch still works on a known URL.");

        var url = $"{Endpoint}?q={Uri.EscapeDataString(query)}&count={Math.Clamp(count, 1, 20)}";
        var maxRetries = Math.Max(0, _options.SearchMaxRetries);
        using var client = _http.CreateClient(HttpClientName);
        // Held for the whole search, retries included: parallel searches queue here.
        using var lease = await _throttle.AcquireAsync(ct);

        for (var attempt = 0; ; attempt++)
        {
            await lease.WaitForSlotAsync(ct);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Accept", "application/json");
            request.Headers.Add("X-Subscription-Token", _options.BraveApiKey);
            using var response = await client.SendAsync(request, ct);

            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                var status = (int)response.StatusCode;
                var delay = RetryDelay(response, attempt + 1, _options, _time.GetUtcNow());
                // Whether or not this search retries, the provider asked for a pause.
                lease.DeferNextSlot(delay);
                if (attempt >= maxRetries)
                {
                    _logger.LogWarning("Brave search still rate-limited (HTTP {Status}) after {Retries} retries", status, attempt);
                    throw new SearchFailedException(
                        $"web_search was {(status == 503 ? "throttled" : "rate-limited")} by the search provider (HTTP {status}) " +
                        $"after {attempt} {(attempt == 1 ? "retry" : "retries")}: wait a few seconds and retry this query, " +
                        "or continue with web_fetch on a known URL.");
                }
                _logger.LogInformation("Brave search rate-limited (HTTP {Status}); retry {Retry} in {DelayMs} ms",
                    status, attempt + 1, (long)delay.TotalMilliseconds);
                continue;
            }

            if (!response.IsSuccessStatusCode)
                throw new SearchFailedException($"The search provider answered HTTP {(int)response.StatusCode} {response.ReasonPhrase}.");

            var body = await JsonSerializer.DeserializeAsync<BraveResponse>(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return body?.Web?.Results?
                .Where(r => r.Title is not null && r.Url is not null)
                .Select(r => new SearchResult(Plain(r.Title!), r.Url!, Plain(r.Description ?? "")))
                .ToList() ?? [];
        }
    }

    /// <summary>Brave marks matches with &lt;strong&gt; and escapes entities; the model wants plain text.</summary>
    internal static string Plain(string html) => WebUtility.HtmlDecode(Tags().Replace(html, ""));

    [System.Text.RegularExpressions.GeneratedRegex("<[^>]+>")]
    private static partial System.Text.RegularExpressions.Regex Tags();

    /// <summary>
    /// The wait before retry <paramref name="retryNumber"/> (1-based): a <c>Retry-After</c> header
    /// wins, else the base delay doubled per retry; both capped at the maximum.
    /// </summary>
    internal static TimeSpan RetryDelay(HttpResponseMessage response, int retryNumber, WebOptions options, DateTimeOffset now)
    {
        var max = TimeSpan.FromMilliseconds(Math.Max(0, options.SearchRetryMaxDelayMs));
        TimeSpan? requested = response.Headers.RetryAfter switch
        {
            { Delta: { } delta } => delta,
            { Date: { } date } => date - now,
            _ => null,
        };
        var delay = requested is { } r
            ? (r < TimeSpan.Zero ? TimeSpan.Zero : r)
            : TimeSpan.FromMilliseconds(Math.Min(
                Math.Max(0, options.SearchRetryBaseDelayMs) * Math.Pow(2, Math.Clamp(retryNumber - 1, 0, 30)),
                max.TotalMilliseconds));
        return delay > max ? max : delay;
    }

    private sealed record BraveResponse([property: JsonPropertyName("web")] BraveWeb? Web);
    private sealed record BraveWeb([property: JsonPropertyName("results")] List<BraveResult>? Results);
    private sealed record BraveResult(
        [property: JsonPropertyName("title")] string? Title,
        [property: JsonPropertyName("url")] string? Url,
        [property: JsonPropertyName("description")] string? Description);
}
