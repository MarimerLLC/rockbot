using System.Globalization;
using RockBot.Kernel;

namespace RockBot.Host;

/// <summary>
/// Turns a provider's error response into a <see cref="ModelCallException"/> with its status, its
/// retry hint and the start of its body, before the SDK sees it: the Anthropic SDK's exceptions
/// carry no headers, so its 429s would lose their retry-after. The kernel decides what to do.
/// </summary>
public sealed class ProviderErrorHandler : DelegatingHandler
{
    private const int MaxBodyChars = 4096;

    public ProviderErrorHandler(HttpMessageHandler inner) : base(inner)
    {
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if ((int)response.StatusCode < 400)
            return response;

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (body.Length > MaxBodyChars)
                body = body[..MaxBodyChars];
            throw new ModelCallException((int)response.StatusCode, RetryAfter(response),
                $"The model provider answered {(int)response.StatusCode} {response.ReasonPhrase}: {body}");
        }
    }

    /// <summary>
    /// The provider's retry hint: <c>retry-after-ms</c> (Azure OpenAI) first, then <c>retry-after</c>
    /// in seconds or as a date. Null when there is none.
    /// </summary>
    internal static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("retry-after-ms", out var ms)
            && double.TryParse(ms.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var millis) && millis > 0)
            return TimeSpan.FromMilliseconds(millis);
        return response.Headers.RetryAfter switch
        {
            { Delta: { } delta } when delta > TimeSpan.Zero => delta,
            { Date: { } date } when date > DateTimeOffset.UtcNow => date - DateTimeOffset.UtcNow,
            _ => null,
        };
    }

    /// <summary>An HTTP client for a model's SDK, with this handler in front (of <paramref name="inner"/>, for tests).</summary>
    public static HttpClient CreateClient(HttpMessageHandler? inner = null) =>
        new(new ProviderErrorHandler(inner ?? new SocketsHttpHandler())) { Timeout = Timeout.InfiniteTimeSpan };
}
