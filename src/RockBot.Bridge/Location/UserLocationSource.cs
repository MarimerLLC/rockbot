// Ported from MarimerLLC/rockbot src/RockBot.Host/OwnTracksRecorderLocationProvider.cs at ff6c5cc.
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace RockBot.Bridge.Location;

/// <summary>Where the user's location comes from: an OwnTracks Recorder. Without a <see cref="BaseUrl"/>, there is none.</summary>
public sealed class LocationSettings
{
    /// <summary>The Recorder, such as <c>http://owntracks-recorder:8083</c>.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>The Recorder user the phone publishes as.</summary>
    public string? User { get; set; }

    /// <summary>A device id; empty takes the newest fix across the user's devices.</summary>
    public string? Device { get; set; }

    /// <summary>Basic auth, when a proxy in front of the Recorder asks for it. A credential, so it lives here.</summary>
    public string? Username { get; set; }

    public string? Password { get; set; }
}

/// <summary>
/// The user's latest fix, cut down to what the kernel may see: the time zone, the city and the
/// country. Coordinates and the street address never leave the bridge.
/// </summary>
public sealed record LocationFix(string? Zone, string? City, string? Country, DateTimeOffset ReportedAt);

/// <summary><c>GET /location</c> for the Host: the latest fix, 204 with none, 404 with no source configured.</summary>
public static class UserLocationSource
{
    public const string HttpClientName = "location";

    /// <summary>The Recorder fields asked for; <c>addr</c> only to find the city in, and never kept.</summary>
    internal const string Fields = "tst,tzname,locality,addr,cc";

    public static void MapLocationEndpoints(this IEndpointRouteBuilder app) =>
        app.MapGet("/location", async (IOptionsMonitor<BridgeOptions> options, IHttpClientFactory clients, CancellationToken ct) =>
        {
            var settings = options.CurrentValue.Location;
            if (string.IsNullOrWhiteSpace(settings.BaseUrl))
                return Results.Problem("No location source is configured.", statusCode: StatusCodes.Status404NotFound);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, RequestUri(settings));
                if (!string.IsNullOrEmpty(settings.Username))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue(
                        "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.Username}:{settings.Password}")));
                }
                using var response = await clients.CreateClient(HttpClientName).SendAsync(request, ct);
                response.EnsureSuccessStatusCode();
                using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                return ParseNewest(doc.RootElement) is { } fix ? Results.Ok(fix) : Results.NoContent();
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                return Results.Problem($"The location source failed: {ex.Message}", statusCode: StatusCodes.Status502BadGateway);
            }
        }).RequireHostToken();

    internal static Uri RequestUri(LocationSettings settings)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(settings.User))
            query.Add("user=" + Uri.EscapeDataString(settings.User));
        if (!string.IsNullOrWhiteSpace(settings.Device))
            query.Add("device=" + Uri.EscapeDataString(settings.Device));
        query.Add("fields=" + Fields);
        return new Uri($"{settings.BaseUrl!.TrimEnd('/')}/api/0/last?{string.Join('&', query)}");
    }

    internal static LocationFix? ParseNewest(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array)
            return null;
        LocationFix? newest = null;
        foreach (var item in root.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("tst", out var tst) || !tst.TryGetInt64(out var seconds))
                continue;
            var fix = new LocationFix(
                Text(item, "tzname"), Text(item, "locality") ?? CityFromAddress(Text(item, "addr")), Text(item, "cc"),
                DateTimeOffset.FromUnixTimeSeconds(seconds));
            if (newest is null || fix.ReportedAt > newest.ReportedAt)
                newest = fix;
        }
        return newest;
    }

    /// <summary>
    /// The city in a formatted address such as <c>"unnamed road, Springfield, IL 62701, USA"</c>,
    /// or null. The last part is the country and the first the street; walking back from the part
    /// before the country, each loses its postcode and region-code words (any word with a digit,
    /// all-caps words of up to three letters), and the first with anything left is the city.
    /// </summary>
    internal static string? CityFromAddress(string? address)
    {
        var parts = (address ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        for (var i = parts.Length - 2; i >= 1; i--)
        {
            var city = string.Join(' ', parts[i].Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(w => !w.Any(char.IsDigit) && !(w.Length <= 3 && w.All(c => char.IsLetter(c) && char.IsUpper(c)))));
            if (city.Length > 0)
                return city;
        }
        return null;
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString()) ? e.GetString() : null;
}
