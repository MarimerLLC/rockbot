using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Microsoft.Extensions.Options;
using MiniRockBot.Bridge.Mcp;

namespace MiniRockBot.Bridge;

/// <summary>
/// Sends events to a session through the Host's <c>/internal/events</c>: an approved call's
/// outcome, an operation's ending. The Host routes one for a session it no longer has to its
/// <c>operations</c> session; a 404 (an older Host, or no such session at all) ends the attempt.
/// </summary>
internal sealed class HostEvents(IOptionsMonitor<BridgeOptions> options, IHttpClientFactory clients, ILogger<HostEvents> logger)
{
    public const string HttpClientName = "host-events";

    /// <summary>Longest result text sent to a session; the whole one stays with the bridge.</summary>
    public const int MaxEventChars = 20_000;

    /// <summary>
    /// True once there is nothing more to do for the event: the Host took it, or it has nowhere to
    /// go (no session, no Host, a session the Host doesn't have, a refusal that sending again won't
    /// change). False when it should be sent again later.
    /// </summary>
    public async Task<bool> SendAsync(string? session, string kind, string text, string what, CancellationToken ct)
    {
        var host = options.CurrentValue.HostUrl;
        if (session is null || string.IsNullOrWhiteSpace(host))
            return true;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(host.EndsWith('/') ? host : host + "/"), "internal/events"))
            {
                Content = JsonContent.Create(new { session, kind, text }),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.CurrentValue.HostToken);
            using var response = await clients.CreateClient(HttpClientName).SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // No session to take it (an older Host refuses unknown sessions); a script may name any.
                logger.LogWarning("{What}: the Host has no session {Session}; the outcome stays with the bridge", what, session);
                return true;
            }
            if (response.IsSuccessStatusCode)
                return true;
            var status = (int)response.StatusCode;
            var final = status is >= 400 and < 500 and not 408 and not 429;
            logger.LogWarning(final
                    ? "{What}: the Host refused the outcome (HTTP {Status}); it stays with the bridge"
                    : "{What}: the Host answered HTTP {Status}; trying again later",
                what, status);
            return final;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("{What}: the Host could not be reached ({Error}); trying again later", what, ex.Message);
            return false;
        }
    }

    /// <summary>A call's result as text for a session: binary named, not passed on; cut at <see cref="MaxEventChars"/>.</summary>
    public static string ResultText(McpCallResponse? result)
    {
        if (result is null)
            return "(no result)";
        var text = new StringBuilder();
        if (result.IsError)
            text.AppendLine($"The call failed ({result.Error}).");
        foreach (var item in result.Content)
        {
            text.AppendLine(item.Data is null
                ? item.Text
                : $"[{item.Type}{(item.MimeType is null ? "" : $" {item.MimeType}")}: not passed on; call a read-only tool to fetch it if it is needed]");
        }
        var whole = text.ToString().TrimEnd();
        return whole.Length <= MaxEventChars
            ? whole
            : $"{whole[..MaxEventChars]}\n[cut at {MaxEventChars.ToString("N0", CultureInfo.InvariantCulture)} of {whole.Length.ToString("N0", CultureInfo.InvariantCulture)} characters]";
    }
}
