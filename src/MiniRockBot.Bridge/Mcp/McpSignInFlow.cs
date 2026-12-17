// Ported from MarimerLLC/rockbot src/RockBot.Agent/McpBridge/McpBridgeService.OAuth.cs at dee954a
// (StartSignInAsync, RunSignInAsync, AuthorizeAsync, AcceptSignInCallback), over HTTP instead of the bus.
using Microsoft.Extensions.Options;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace MiniRockBot.Bridge.Mcp;

/// <summary>Body of <c>POST /mcp/signin/start</c>: the Host names where the browser comes back to.</summary>
public sealed record McpSignInStartRequest(string? Server, string? RedirectUri);

/// <summary>The link for the user to open, or why there is none.</summary>
public sealed record McpSignInStart(string Server, string? SignInId, string? AuthorizationUrl, DateTimeOffset? ExpiresAt, string? Error);

/// <summary>Body of <c>POST /mcp/signin/callback</c>: the browser's redirect, as the Host received it.</summary>
public sealed record McpSignInCallback(string? State, string? Code, string? Iss, string? Error, string? ErrorDescription);

/// <summary>How a sign-in ended, for the page the browser lands on.</summary>
public sealed record McpSignInOutcome(string? Server, bool SignedIn, string Message);

/// <summary>One OAuth server: <c>signed-in</c>, <c>sign-in-required</c> or <c>pending</c>.</summary>
public sealed record McpSignInServer(string Name, string State, bool Connected, string? Message);

public sealed record McpSignOutRequest(string? Server);

/// <summary>
/// Sign-ins the user starts: the bridge connects with a sign-in's own token cache and callback,
/// hands the authorization URL back, and waits for the browser's redirect, which the Host relays.
/// </summary>
internal sealed class McpSignInFlow(
    McpConnector connector,
    McpServerConnections connections,
    McpOAuth oauth,
    IOptionsMonitor<BridgeOptions> options,
    IHostApplicationLifetime lifetime,
    ILogger<McpSignInFlow> logger)
{
    /// <summary>How long a start waits for the SDK to reach the authorization step.</summary>
    private static readonly TimeSpan ChallengeWait = TimeSpan.FromSeconds(60);

    /// <summary>How long a callback waits for the sign-in to connect, so the browser page can say how it went.</summary>
    private static readonly TimeSpan OutcomeWait = TimeSpan.FromSeconds(60);

    public async Task<McpSignInStart> StartAsync(McpSignInStartRequest request, CancellationToken ct)
    {
        var name = request.Server?.Trim() ?? "";
        McpSignInStart Refuse(string error) => new(name, null, null, null, error);

        if (!options.CurrentValue.Servers.TryGetValue(name, out var settings))
            return Refuse($"There is no MCP server '{name}'.");
        if (!settings.UsesOAuth)
            return Refuse($"MCP server '{name}' doesn't use OAuth sign-in.");
        if (settings.Problem() is { } problem)
            return Refuse($"MCP server '{name}' can't be used: {problem}.");
        if (!Uri.TryCreate(request.RedirectUri, UriKind.Absolute, out var redirectUri) || redirectUri.Scheme is not ("http" or "https"))
            return Refuse($"The redirect URI '{request.RedirectUri}' is not an absolute http or https URL.");

        var timeout = TimeSpan.FromMinutes(Math.Max(0.05, options.CurrentValue.SignInMinutes));
        var signIn = new PendingSignIn(name, redirectUri, DateTimeOffset.UtcNow + timeout, oauth);

        // One sign-in per server (lesson 14): the user may start over, and the old tab then goes nowhere.
        if (oauth.SignInsByServer.TryGetValue(name, out var previous))
            previous.Cancel();
        oauth.SignInsByServer[name] = signIn;
        oauth.SetOutcome(name, null);

        logger.LogInformation("Starting OAuth sign-in {SignInId} to MCP server {Name}", signIn.Id, name);
        var run = Task.Run(() => RunAsync(signIn, settings, timeout), CancellationToken.None);

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(ChallengeWait);
        try
        {
            await Task.WhenAny(signIn.Challenge, run).WaitAsync(wait.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            signIn.Cancel();
            return Refuse($"MCP server '{name}' didn't lead to a sign-in page within {ChallengeWait.TotalSeconds:0} seconds.");
        }

        if (signIn.Challenge.IsCompletedSuccessfully)
            return new McpSignInStart(name, signIn.Id, signIn.Challenge.Result.AbsoluteUri, signIn.ExpiresAt, null);

        // It ended before any authorization step: it failed, or the server let the bridge in without one.
        return await run is { } failure ? Refuse(failure) : new McpSignInStart(name, signIn.Id, null, null, null);
    }

    /// <summary>Runs one sign-in to the end. Null when the server is connected, otherwise why not.</summary>
    private async Task<string?> RunAsync(PendingSignIn signIn, McpServerSettings settings, TimeSpan timeout)
    {
        var name = signIn.ServerName;
        string? failure = null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping, signIn.Cancellation, signIn.Expiry);
            try
            {
                await AuthorizeAsync(signIn, connector.CreateTransport(name, settings, signIn), cts.Token);
            }
            catch (OperationCanceledException) when (signIn.Cancellation.IsCancellationRequested)
            {
                return failure = "The sign-in was cancelled: a newer one replaced it, or the server's configuration changed.";
            }
            catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
            {
                return failure = "The sign-in ended because the bridge stopped. Start it again.";
            }
            catch (OperationCanceledException) when (signIn.Expiry.IsCancellationRequested)
            {
                return failure = $"The sign-in wasn't finished within {timeout.TotalMinutes:0.#} minutes. Start it again.";
            }
            catch (Exception ex)
            {
                logger.LogWarning("OAuth sign-in {SignInId} to MCP server {Name} failed: {Error}", signIn.Id, name, ex.Message);
                return failure = Refused(ex)?.Message ?? $"The sign-in failed: {ex.Message}";
            }

            logger.LogInformation("OAuth sign-in {SignInId} to MCP server {Name} completed; connecting", signIn.Id, name);
            oauth.Clear(name);

            // The entry may have changed while the user was signing in: connect with the one in force.
            if (options.CurrentValue.Servers.TryGetValue(name, out var current) && current.UsesOAuth && current.Problem() is null)
            {
                try
                {
                    await connector.ConnectAsync(name, current, lifetime.ApplicationStopping);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning("MCP server {Name} could not be connected after its sign-in: {Error}", name, ex.Message);
                }
            }

            if (connections.TryGet(name, out _))
                return null;

            // Signed in, not connected. If the server refused the new tokens it needs the user again;
            // otherwise the tokens are good and the sweep keeps trying.
            return failure = current is null || !current.UsesOAuth || McpOAuthTokenStore.KeyFor(current) != McpOAuthTokenStore.KeyFor(settings)
                ? $"The configuration of '{name}' changed during the sign-in, so its tokens no longer apply. Start the sign-in again."
                : oauth.IsRequired(name)
                ? $"The sign-in finished, but '{name}' didn't accept it. Sign in again."
                : $"The sign-in finished, but the bridge couldn't connect to '{name}' yet ({connector.LastError(name) ?? "unknown error"}). " +
                  "It keeps retrying; no new sign-in is needed.";
        }
        finally
        {
            if (failure is not null)
            {
                logger.LogInformation("OAuth sign-in {SignInId} to MCP server {Name} ended: {Reason}", signIn.Id, name, failure);
                // A replaced sign-in's outcome would hide the one that replaced it.
                if (!signIn.Cancellation.IsCancellationRequested)
                    oauth.SetOutcome(name, failure);
            }
            oauth.SignInsByServer.TryRemove(new KeyValuePair<string, PendingSignIn>(name, signIn));
            signIn.Settle(failure);
        }
    }

    /// <summary>
    /// Drives the SDK's OAuth client through one authorization with a single raw request (lesson 11).
    /// Not an MCP handshake: its 5-second <c>server/discover</c> probe falls back to <c>initialize</c>
    /// while a person is still at the sign-in page, which asks for a second authorization and loses the first.
    /// </summary>
    private static async Task AuthorizeAsync(PendingSignIn signIn, IClientTransport transport, CancellationToken ct)
    {
        // The transport owns its HttpClient; it lives only as long as this sign-in.
        await using var owned = transport as IAsyncDisposable;
        await using var session = await transport.ConnectAsync(ct);
        try
        {
            await session.SendMessageAsync(new JsonRpcRequest { Id = new RequestId(1), Method = RequestMethods.Ping }, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Authorized, but the server wants initialize before a ping? The tokens are stored all the same.
            if (await signIn.HasTokensAsync())
                return;
            throw;
        }

        if (!await signIn.HasTokensAsync())
            throw new McpSignInRefusedException(
                $"MCP server '{signIn.ServerName}' answered without asking for a sign-in, so there was nothing to sign in to.");
    }

    /// <summary>The browser came back: hand the code to its sign-in and wait to see how that ends.</summary>
    public async Task<McpSignInOutcome> CallbackAsync(McpSignInCallback callback, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(callback.State) || !oauth.SignInsByState.TryGetValue(callback.State, out var signIn))
        {
            // A stale tab, a sign-in that already ended, or a forgery: nothing to give it to.
            logger.LogWarning("Ignoring an OAuth sign-in callback that matches no sign-in under way");
            return new McpSignInOutcome(null, false, "This link matches no sign-in under way: it was replaced or expired. Start the sign-in again.");
        }

        if (!options.CurrentValue.Servers.TryGetValue(signIn.ServerName, out var settings) || !settings.UsesOAuth)
        {
            // Removed or changed since the sign-in started; the connector cancels it on its next pass.
            signIn.Cancel();
            return new McpSignInOutcome(signIn.ServerName, false,
                $"MCP server '{signIn.ServerName}' no longer uses OAuth sign-in in the bridge's configuration; nothing was signed in.");
        }

        if (callback.Error is { Length: > 0 } error)
        {
            var detail = string.IsNullOrWhiteSpace(callback.ErrorDescription) ? error : $"{error}: {callback.ErrorDescription}";
            signIn.Fail(new McpSignInRefusedException($"The sign-in to '{signIn.ServerName}' was refused by its authorization server ({detail})."));
        }
        else if (string.IsNullOrEmpty(callback.Code))
        {
            signIn.Fail(new McpSignInRefusedException($"The sign-in to '{signIn.ServerName}' came back without an authorization code."));
        }
        else
        {
            signIn.Complete(new AuthorizationResult { Code = callback.Code, State = callback.State, Iss = callback.Iss });
        }

        try
        {
            var failure = await signIn.Finished.WaitAsync(OutcomeWait, ct);
            return new McpSignInOutcome(signIn.ServerName, failure is null, failure ?? $"Signed in to '{signIn.ServerName}'. You can close this tab.");
        }
        catch (TimeoutException)
        {
            return new McpSignInOutcome(signIn.ServerName, false,
                $"Still connecting to '{signIn.ServerName}'. Check with `minirockbot signin` in a minute.");
        }
    }

    public async Task<IReadOnlyList<McpSignInServer>> ListAsync(CancellationToken ct)
    {
        var servers = new List<McpSignInServer>();
        foreach (var (name, settings) in options.CurrentValue.Servers.OrderBy(s => s.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!settings.UsesOAuth || settings.Problem() is not null)
                continue;
            var connected = connections.TryGet(name, out _);
            var state = oauth.SignInsByServer.ContainsKey(name) ? "pending"
                : oauth.IsRequired(name) ? "sign-in-required"
                : await oauth.Tokens.HasTokensAsync(settings, ct) ? "signed-in"
                : "sign-in-required";
            servers.Add(new McpSignInServer(name, state, connected, connected ? null : oauth.Outcome(name) ?? connector.LastError(name)));
        }
        return servers;
    }

    /// <summary>Deletes the server's tokens and takes its connection out of service (lesson 13).</summary>
    public async Task<string?> SignOutAsync(string? server, CancellationToken ct)
    {
        var name = server?.Trim() ?? "";
        if (!options.CurrentValue.Servers.TryGetValue(name, out var settings) || !settings.UsesOAuth || settings.Problem() is not null)
            return $"There is no MCP server '{name}' that uses OAuth sign-in.";

        if (oauth.SignInsByServer.TryRemove(name, out var pending))
            pending.Cancel();
        await oauth.Tokens.ForgetAsync(settings, ct);
        oauth.MarkRequired(name);
        await connector.DropAsync(name, client: null, "the user signed out");
        return null;
    }

    private static McpSignInRefusedException? Refused(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is McpSignInRefusedException refused)
                return refused;
        return null;
    }
}

public static class McpSignInEndpoints
{
    public static IEndpointRouteBuilder MapMcpSignInEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/mcp/signin/start", async (McpSignInStartRequest request, McpSignInFlow flow, CancellationToken ct) =>
            Results.Ok(await flow.StartAsync(request, ct))).RequireHostToken();
        app.MapPost("/mcp/signin/callback", async (McpSignInCallback callback, McpSignInFlow flow, CancellationToken ct) =>
            Results.Ok(await flow.CallbackAsync(callback, ct))).RequireHostToken();
        app.MapGet("/mcp/signin", async (McpSignInFlow flow, CancellationToken ct) =>
            Results.Ok(await flow.ListAsync(ct))).RequireHostToken();
        app.MapPost("/mcp/signout", async (McpSignOutRequest request, McpSignInFlow flow, CancellationToken ct) =>
            await flow.SignOutAsync(request.Server, ct) is { } error ? Results.BadRequest(new { error }) : Results.Ok()).RequireHostToken();
        return app;
    }
}
