// Ported from MarimerLLC/rockbot src/RockBot.Llm/FallbackChatClient.cs at ff6c5cc (the error classes).
using System.Collections.Concurrent;
using System.Net.Sockets;

namespace RockBot.Kernel;

/// <summary>What a failed model call means for the chain.</summary>
public enum ModelErrorKind
{
    /// <summary>Worth another try on the same model: a 5xx, a timeout, no response.</summary>
    Transient,

    /// <summary>A 429: the model is paused for the provider's retry-after window.</summary>
    RateLimited,

    /// <summary>Out of credit or quota: the model cools down and the chain moves on.</summary>
    QuotaExhausted,

    /// <summary>The provider's content filter refused this request; the next model may not.</summary>
    ContentFilter,

    /// <summary>401, 403 or 404: wrong key or model; the model cools down and the chain moves on.</summary>
    HardError,

    /// <summary>Anything else, such as a prompt too long: another model would fail the same way.</summary>
    Unknown,
}

/// <summary>
/// A provider's error response, as the Host's HTTP handler saw it: status, retry hint and the start
/// of the body. The SDKs' own exceptions don't all carry the headers, so the handler throws this.
/// </summary>
public sealed class ModelCallException(int status, TimeSpan? retryAfter, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public int Status { get; } = status;

    public TimeSpan? RetryAfter { get; } = retryAfter;
}

public static class ModelErrors
{
    // Narrow on purpose: a context-length 400 ("maximum context length ... exceeded") must stay Unknown.
    private static readonly string[] QuotaPhrases = ["credit balance", "API usage limits", "insufficient_quota"];

    // Errors a stream reports after it started (Anthropic's SSE error event), which carry no status.
    private static readonly string[] StreamTransientPhrases = ["overloaded", "api_error", "Retry failed after", "temporarily unavailable"];

    /// <summary>What <paramref name="ex"/> means for the chain, and how long the provider asked to wait.</summary>
    public static (ModelErrorKind Kind, TimeSpan? RetryAfter) Classify(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is ModelCallException call)
                return (ByStatus(call.Status, call.Message), call.RetryAfter);
        }

        if (Has(ex.Message, "content_filter"))
            return (ModelErrorKind.ContentFilter, null);
        if (Has(ex.Message, QuotaPhrases))
            return (ModelErrorKind.QuotaExhausted, null);
        if (ex is HttpRequestException http)
            return (http.StatusCode is { } status ? ByStatus((int)status, http.Message) : ModelErrorKind.Transient, null);
        // A timeout (not the caller's cancellation, which never gets here).
        if (ex is OperationCanceledException)
            return (ModelErrorKind.Transient, null);
        for (var e = ex.InnerException; e is not null; e = e.InnerException)
        {
            if (e is SocketException or IOException or HttpRequestException)
                return (ModelErrorKind.Transient, null);
        }
        return (Has(ex.Message, StreamTransientPhrases) ? ModelErrorKind.Transient : ModelErrorKind.Unknown, null);
    }

    private static ModelErrorKind ByStatus(int status, string body) =>
        Has(body, "content_filter") ? ModelErrorKind.ContentFilter
        // Out of credit has no status of its own: Anthropic sends 400, OpenAI 429.
        : Has(body, QuotaPhrases) ? ModelErrorKind.QuotaExhausted
        : status switch
        {
            0 or 408 or 500 or 502 or 503 or 504 or 529 => ModelErrorKind.Transient,
            429 => ModelErrorKind.RateLimited,
            402 => ModelErrorKind.QuotaExhausted,
            401 or 403 or 404 => ModelErrorKind.HardError,
            _ => ModelErrorKind.Unknown,
        };

    /// <summary>A few words on why a model was passed over, for the run's outcome.</summary>
    public static string Describe(ModelErrorKind kind) => kind switch
    {
        ModelErrorKind.Transient => "unavailable",
        ModelErrorKind.RateLimited => "rate limited",
        ModelErrorKind.QuotaExhausted => "out of credit or quota",
        ModelErrorKind.ContentFilter => "blocked by its content filter",
        ModelErrorKind.HardError => "refused by the provider (key or model id)",
        _ => "failing",
    };

    private static bool Has(string text, params string[] values) =>
        values.Any(v => text.Contains(v, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Which models are paused (rate limited) or cooling down (out of quota, refused), shared by every
/// session, so concurrent runs stop piling onto a model that is failing.
/// </summary>
public sealed class ModelHealth(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, (DateTimeOffset Until, string Reason)> _held = new(StringComparer.OrdinalIgnoreCase);

    public bool IsAvailable(string alias) => Held(alias) is null;

    /// <summary>Why the model is held out of its chain now, or null when it isn't.</summary>
    public string? Held(string alias) =>
        _held.TryGetValue(alias, out var held) && held.Until > _time.GetUtcNow() ? held.Reason : null;

    /// <summary>Keeps the model out of the chain for <paramref name="span"/>, unless it is out for longer already.</summary>
    public void Hold(string alias, TimeSpan span, string reason)
    {
        var until = _time.GetUtcNow() + span;
        _held.AddOrUpdate(alias, (until, reason), (_, current) => current.Until > until ? current : (until, reason));
    }
}
