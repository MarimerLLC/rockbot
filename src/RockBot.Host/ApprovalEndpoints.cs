using RockBot.Kernel;
using RockBot.Kernel.Store;

namespace RockBot.Host;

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
    private static readonly HashSet<string> EventKinds = [InputKinds.ApprovalResult, InputKinds.OperationResult, InputKinds.Question, InputKinds.Answer, InputKinds.WatchChange, InputKinds.A2AInput, InputKinds.A2ARequest];

    public sealed record BridgeEvent(string? Session, string? Kind, string? Text);

    public static void MapApprovals(this WebApplication app)
    {
        app.MapGet("/approvals", (HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            SignInEndpoints.ForwardAsync(configuration, clients, HttpMethod.Get, $"approvals{context.Request.QueryString}", null, context.RequestAborted, HttpClientName));
        app.MapGet("/approvals/proposals", (HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            SignInEndpoints.ForwardAsync(configuration, clients, HttpMethod.Get, "approvals/proposals", null, context.RequestAborted, HttpClientName));
        // Rules: the user accepts a proposal or removes a rule they accepted. The access token's side only; no agent tool calls these.
        app.MapPost("/approvals/proposals/{key}/{decision:regex(^(accept|dismiss)$)}", (string key, string decision, HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            SignInEndpoints.ForwardAsync(configuration, clients, HttpMethod.Post, $"approvals/proposals/{Uri.EscapeDataString(key)}/{decision}", new { }, context.RequestAborted, HttpClientName));
        app.MapGet("/approvals/rules", (HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            SignInEndpoints.ForwardAsync(configuration, clients, HttpMethod.Get, "approvals/rules", null, context.RequestAborted, HttpClientName));
        app.MapDelete("/approvals/rules/{id}", (string id, HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            SignInEndpoints.ForwardAsync(configuration, clients, HttpMethod.Delete, $"approvals/rules/{Uri.EscapeDataString(id)}", null, context.RequestAborted, HttpClientName));
        app.MapGet("/approvals/{id}", (string id, HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            SignInEndpoints.ForwardAsync(configuration, clients, HttpMethod.Get, $"approvals/{Uri.EscapeDataString(id)}", null, context.RequestAborted, HttpClientName));
        app.MapPost("/approvals/{id}/approve", (string id, ApproveBody? body, HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            SignInEndpoints.ForwardAsync(configuration, clients, HttpMethod.Post, $"approvals/{Uri.EscapeDataString(id)}/approve",
                new { repeatMinutes = body?.RepeatMinutes, arguments = body?.Arguments }, context.RequestAborted, HttpClientName));
        app.MapPost("/approvals/{id}/reject", (string id, RejectBody? body, HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            SignInEndpoints.ForwardAsync(configuration, clients, HttpMethod.Post, $"approvals/{Uri.EscapeDataString(id)}/reject",
                new { reason = body?.Reason }, context.RequestAborted, HttpClientName));

        // Operations: what runs in the background on MCP servers; the user may stop any of them.
        app.MapGet("/operations", (HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            SignInEndpoints.ForwardAsync(configuration, clients, HttpMethod.Get, $"operations{context.Request.QueryString}", null, context.RequestAborted, HttpClientName));
        app.MapGet("/operations/{id}", (string id, HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            SignInEndpoints.ForwardAsync(configuration, clients, HttpMethod.Get, $"operations/{Uri.EscapeDataString(id)}", null, context.RequestAborted, HttpClientName));
        app.MapPost("/operations/{id}/cancel", (string id, HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            SignInEndpoints.ForwardAsync(configuration, clients, HttpMethod.Post, $"operations/{Uri.EscapeDataString(id)}/cancel", new { }, context.RequestAborted, HttpClientName));

        // Only the user answers a question; this is the access-token side, which no agent tool calls.
        app.MapPost("/operations/{id}/answer", (string id, AnswerBody body, HttpContext context, IConfiguration configuration, IHttpClientFactory clients) =>
            SignInEndpoints.ForwardAsync(configuration, clients, HttpMethod.Post, $"operations/{Uri.EscapeDataString(id)}/answer",
                new { action = body.Action, content = body.Content }, context.RequestAborted, HttpClientName));

        // From the bridge: an event for a session this Host has, labelled as what it is.
        app.MapPost(EventsPath, async (BridgeEvent e, KernelStore store, SessionRunner runner, KernelOptions options, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(e.Session) || e.Kind is null || !EventKinds.Contains(e.Kind) || string.IsNullOrWhiteSpace(e.Text))
                return Results.Problem("An event needs a session, a known kind and text.", statusCode: StatusCodes.Status400BadRequest);
            var text = e.Text;
            var session = await store.GetSessionAsync(e.Session, ct);
            if (e.Kind == InputKinds.A2ARequest)
            {
                // Another agent's request: its own a2a session, never a user's conversation.
                if (!e.Session.StartsWith("a2a-", StringComparison.Ordinal) || session is { Kind: not SessionKinds.A2A })
                    return Results.Problem($"Session {e.Session} can't take A2A requests.", statusCode: StatusCodes.Status409Conflict);
                session ??= await store.GetOrCreateSessionAsync(e.Session, SessionKinds.A2A, options.DefaultModel, ct: ct);
                return Results.Ok(new { inboxId = await runner.SubmitAsync(session.Id, e.Kind, text, ct), session = session.Id });
            }
            if (session is null)
            {
                // Not if a user's own thread is called "operations": the event mustn't land in a conversation.
                if (await store.GetSessionAsync(SessionKinds.Operations, ct) is { Kind: not SessionKinds.Operations })
                    return Results.Problem($"There is no session {e.Session}.", statusCode: StatusCodes.Status404NotFound);
                // Its session is gone: the operations session takes it, and its reply reaches the user's feed.
                session = await store.GetOrCreateSessionAsync(SessionKinds.Operations, SessionKinds.Operations, options.DefaultModel, ct: ct);
                text = $"(For session {e.Session}, which no longer exists.)\n{text}";
            }
            // A background run that has finished takes no more input: its events go to the session that started it.
            while (session is { Kind: SessionKinds.Run, ParentId: { } parent, OpenRun: null } && !await store.HasPendingAsync(session.Id, ct)
                   && await store.GetSessionAsync(parent, ct) is { } started)
                session = started;
            var id = await runner.SubmitAsync(session.Id, e.Kind, text, ct);
            return Results.Ok(new { inboxId = id, session = session.Id });
        });
    }

    public sealed record RejectBody(string? Reason);

    public sealed record ApproveBody(double? RepeatMinutes, System.Text.Json.JsonElement? Arguments = null);

    public sealed record AnswerBody(string? Action, Dictionary<string, System.Text.Json.JsonElement>? Content);
}
