using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;

namespace MiniRockBot.Host;

/// <summary>
/// MCP OAuth sign-in, which the bridge runs: the Host passes the user's requests on, and receives
/// the browser's redirect at <see cref="CallbackPath"/>, the one path that takes no access token
/// (a browser has none). The redirect carries only a code and a state; the bridge drops any whose
/// state matches no sign-in it started, and holds the PKCE verifier that makes a code worth anything.
/// </summary>
public static class SignInEndpoints
{
    public const string CallbackPath = "/mcp-oauth/callback";

    public const string HttpClientName = "bridge-signin";

    public static void MapSignIn(this WebApplication app)
    {
        app.MapPost("/mcp/signin/{server}", async (string server, HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
        {
            // Where the browser comes back to: this Host, as the client reached it, unless set.
            var redirect = configuration["Host:OAuthRedirectUri"] is { Length: > 0 } configured
                ? configured
                : $"{context.Request.Scheme}://{context.Request.Host}{CallbackPath}";
            return await ForwardAsync(configuration, clients, HttpMethod.Post, "mcp/signin/start",
                new { server, redirectUri = redirect }, context.RequestAborted);
        });
        app.MapGet("/mcp/signin", (HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            ForwardAsync(configuration, clients, HttpMethod.Get, "mcp/signin", null, context.RequestAborted));
        app.MapPost("/mcp/signout/{server}", (string server, HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            ForwardAsync(configuration, clients, HttpMethod.Post, "mcp/signout", new { server }, context.RequestAborted));

        app.MapGet(CallbackPath, async (HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
        {
            // Absent stays null: an empty iss would be checked against the issuer and fail.
            string? Q(string key) => context.Request.Query[key].ToString() is { Length: > 0 } value ? value : null;
            var callback = new
            {
                state = Q("state"),
                code = Q("code"),
                iss = Q("iss"),
                error = Q("error"),
                errorDescription = Q("error_description"),
            };
            string message;
            try
            {
                using var response = await SendAsync(configuration, clients, HttpMethod.Post, "mcp/signin/callback", callback, context.RequestAborted);
                var outcome = await response.Content.ReadFromJsonAsync<JsonObject>(context.RequestAborted);
                message = response.IsSuccessStatusCode
                    ? (string?)outcome?["message"] ?? "The sign-in ended without a message."
                    : $"The bridge answered HTTP {(int)response.StatusCode}.";
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException
                                       || (ex is TaskCanceledException && !context.RequestAborted.IsCancellationRequested))
            {
                message = "The bridge could not be reached; start the sign-in again.";
            }
            var text = HtmlEncoder.Default.Encode(message);
            return Results.Content(
                $"<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>mini-rockbot sign-in</title></head>" +
                $"<body style=\"font-family:sans-serif;margin:3em\"><p>{text}</p></body></html>",
                "text/html");
        });
    }

    /// <summary>Sends a request to the bridge with the Host's token and returns its answer as it is.</summary>
    internal static async Task<IResult> ForwardAsync(
        IConfiguration configuration, IHttpClientFactory clients, HttpMethod method, string path, object? body, CancellationToken ct,
        string clientName = HttpClientName)
    {
        try
        {
            using var response = await SendAsync(configuration, clients, method, path, body, ct, clientName);
            return Results.Content(await response.Content.ReadAsStringAsync(ct), "application/json", statusCode: (int)response.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            return Results.Problem($"The bridge could not be reached: {ex.Message}", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Results.Problem("The bridge did not answer in time.", statusCode: StatusCodes.Status504GatewayTimeout);
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(
        IConfiguration configuration, IHttpClientFactory clients, HttpMethod method, string path, object? body, CancellationToken ct,
        string clientName = HttpClientName)
    {
        var bridge = configuration.GetSection("Bridge").Get<BridgeSettings>();
        if (string.IsNullOrWhiteSpace(bridge?.Url) || string.IsNullOrWhiteSpace(bridge.Token))
            throw new HttpRequestException("no bridge is configured (Bridge:Url and Bridge:Token)");
        using var request = new HttpRequestMessage(method, new Uri(new Uri(bridge.Url.EndsWith('/') ? bridge.Url : bridge.Url + "/"), path))
        {
            Content = body is null ? null : JsonContent.Create(body),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bridge.Token);
        return await clients.CreateClient(clientName).SendAsync(request, ct);
    }
}
