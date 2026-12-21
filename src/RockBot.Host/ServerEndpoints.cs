using System.Text.Json.Nodes;

namespace RockBot.Host;

/// <summary>
/// The user's MCP servers and A2A agents, managed in the web UI's Servers tab: the Host passes
/// the UI's calls on to the bridge exactly as it passes sign-ins on (<see cref="SignInEndpoints"/>),
/// with the bridge's token and the UI's auth in front of them (the middleware in Program.cs).
/// The Host stores nothing, never logs a body, and gives the model no tool for these.
/// </summary>
public static class ServerEndpoints
{
    public static void MapServers(this WebApplication app)
    {
        app.MapGet("/servers", (HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            SignInEndpoints.ForwardAsync(configuration, clients, HttpMethod.Get, "servers", null, context.RequestAborted));

        app.MapPut("/servers/mcp/{name}", (string name, HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            ForwardPutAsync("servers/mcp", name, context, configuration, clients));
        app.MapDelete("/servers/mcp/{name}", (string name, HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            SignInEndpoints.ForwardAsync(configuration, clients, HttpMethod.Delete, $"servers/mcp/{Uri.EscapeDataString(name)}", null, context.RequestAborted));

        app.MapPut("/servers/a2a/{name}", (string name, HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            ForwardPutAsync("servers/a2a", name, context, configuration, clients));
        app.MapDelete("/servers/a2a/{name}", (string name, HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            SignInEndpoints.ForwardAsync(configuration, clients, HttpMethod.Delete, $"servers/a2a/{Uri.EscapeDataString(name)}", null, context.RequestAborted));
    }

    /// <summary>Forwards a PUT's body as it came: read into a JSON node, never through a typed
    /// model, so no field is lost or renamed on the way to the bridge.</summary>
    private static async Task<IResult> ForwardPutAsync(
        string section, string name, HttpContext context, IConfiguration configuration, IHttpClientFactory clients)
    {
        JsonNode? body;
        try
        {
            body = await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
        }
        catch (System.Text.Json.JsonException)
        {
            return Results.Problem("The request body is not valid JSON.", statusCode: StatusCodes.Status400BadRequest);
        }
        return body is null
            ? Results.Problem("The request carries no body.", statusCode: StatusCodes.Status400BadRequest)
            : await SignInEndpoints.ForwardAsync(configuration, clients, HttpMethod.Put,
                $"{section}/{Uri.EscapeDataString(name)}", body, context.RequestAborted);
    }
}