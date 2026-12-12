using MiniRockBot.Kernel;
using MiniRockBot.Kernel.Store;

namespace MiniRockBot.Host;

/// <summary>
/// The approval gate, which the bridge runs: the Host passes the user's decisions on, and takes
/// the outcomes back at <see cref="EventsPath"/>, the one path that takes the bridge's token
/// instead of the access token.
/// </summary>
public static class ApprovalEndpoints
{
    public const string EventsPath = "/internal/events";

    /// <summary>No overall timeout: approving waits for the call, which the bridge bounds by the server's TimeoutSeconds.</summary>
    public const string HttpClientName = "bridge-approvals";

    /// <summary>Kinds of event the bridge may send.</summary>
    private static readonly HashSet<string> EventKinds = [InputKinds.ApprovalResult];

    public sealed record BridgeEvent(string? Session, string? Kind, string? Text);

    public static void MapApprovals(this WebApplication app)
    {
        app.MapGet("/approvals", (HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            SignInEndpoints.ForwardAsync(configuration, clients, HttpMethod.Get, $"approvals{context.Request.QueryString}", null, context.RequestAborted, HttpClientName));
        app.MapGet("/approvals/proposals", (HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            SignInEndpoints.ForwardAsync(configuration, clients, HttpMethod.Get, "approvals/proposals", null, context.RequestAborted, HttpClientName));
        app.MapGet("/approvals/{id}", (string id, HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            SignInEndpoints.ForwardAsync(configuration, clients, HttpMethod.Get, $"approvals/{Uri.EscapeDataString(id)}", null, context.RequestAborted, HttpClientName));
        app.MapPost("/approvals/{id}/approve", (string id, HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            SignInEndpoints.ForwardAsync(configuration, clients, HttpMethod.Post, $"approvals/{Uri.EscapeDataString(id)}/approve", new { }, context.RequestAborted, HttpClientName));
        app.MapPost("/approvals/{id}/reject", (string id, RejectBody? body, HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            SignInEndpoints.ForwardAsync(configuration, clients, HttpMethod.Post, $"approvals/{Uri.EscapeDataString(id)}/reject",
                new { reason = body?.Reason }, context.RequestAborted, HttpClientName));

        // From the bridge: an event for a session this Host has, labelled as what it is.
        app.MapPost(EventsPath, async (BridgeEvent e, KernelStore store, SessionRunner runner, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(e.Session) || e.Kind is null || !EventKinds.Contains(e.Kind) || string.IsNullOrWhiteSpace(e.Text))
                return Results.Problem("An event needs a session, a known kind and text.", statusCode: StatusCodes.Status400BadRequest);
            if (await store.GetSessionAsync(e.Session, ct) is null)
                return Results.Problem($"There is no session {e.Session}.", statusCode: StatusCodes.Status404NotFound);
            var id = await runner.SubmitAsync(e.Session, e.Kind, e.Text, ct);
            return Results.Ok(new { inboxId = id });
        });
    }

    public sealed record RejectBody(string? Reason);
}
