// Ported from MarimerLLC/rockbot src/RockBot.Agent/McpBridge/McpBridgeService.OAuth.cs at dee954a
// (the sign-in state and PendingSignIn), without the message bus: the Host calls the bridge.
using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Authentication;

namespace MiniRockBot.Bridge.Mcp;

/// <summary>
/// OAuth for servers with <c>Auth: "oauth"</c>. The SDK's OAuth client does discovery, client
/// registration, PKCE, the code exchange and refresh, with tokens in <see cref="McpOAuthTokenStore"/>.
/// The one step the bridge can't do is the user's browser, so the authorization callback has two modes:
/// <list type="bullet">
///   <item><b>Background</b>: every normal connect and call. It never waits for a person: it marks the
///   server "sign-in required" and fails with <see cref="McpSignInRequiredException"/>.</item>
///   <item><b>Sign-in</b>: a connect the user started (<see cref="McpSignInFlow"/>). Its callback hands the
///   authorization URL to the user and waits for the browser's redirect. The PKCE verifier never
///   leaves the SDK, so the code is all the Host ever sees.</item>
/// </list>
/// </summary>
internal sealed class McpOAuth(IOptionsMonitor<BridgeOptions> options, ILogger<McpOAuth> logger)
{
    /// <summary>Stands in for a redirect URI on connections that never send anyone to a browser.</summary>
    private static readonly Uri BackgroundRedirectUri = new("http://127.0.0.1/mcp-oauth/callback");

    private McpOAuthTokenStore? _tokens;

    /// <summary>Servers that refuse the bridge until the user signs in, with when they were last tried.</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _required = new(StringComparer.OrdinalIgnoreCase);


    /// <summary>How each server's last sign-in ended, when it didn't connect.</summary>
    private readonly ConcurrentDictionary<string, string> _outcomes = new(StringComparer.OrdinalIgnoreCase);

    internal readonly ConcurrentDictionary<string, PendingSignIn> SignInsByServer = new(StringComparer.OrdinalIgnoreCase);
    internal readonly ConcurrentDictionary<string, PendingSignIn> SignInsByState = new(StringComparer.Ordinal);

    public McpOAuthTokenStore Tokens => LazyInitializer.EnsureInitialized(ref _tokens, () =>
        new McpOAuthTokenStore(Path.Combine(Path.GetFullPath(options.CurrentValue.DataDirectory), "oauth"), logger));

    public static string SignInRequiredMessage(string name) =>
        $"MCP server '{name}' needs the user to sign in before its tools can be used. Ask the user to run " +
        $"`minirockbot signin {name}` on the computer that runs mini-rockbot, then try again. Retrying before that fails the same way.";

    public bool IsRequired(string name) => _required.ContainsKey(name);

    /// <summary>Whether to try a server that needs the user once more; true at most every <c>SignedOutRetryMinutes</c>.</summary>
    public bool TakeRetry(string name)
    {
        var now = DateTimeOffset.UtcNow;
        return _required.TryGetValue(name, out var since) && now - since >= TimeSpan.FromMinutes(Math.Max(0.05, options.CurrentValue.SignedOutRetryMinutes))
            && _required.TryUpdate(name, now, since);
    }

    public string? Outcome(string name) => _outcomes.GetValueOrDefault(name);

    public void SetOutcome(string name, string? outcome)
    {
        if (outcome is null)
            _outcomes.TryRemove(name, out _);
        else
            _outcomes[name] = outcome;
    }

    public void MarkRequired(string name)
    {
        if (_required.TryAdd(name, DateTimeOffset.UtcNow))
            logger.LogWarning("MCP server {Name} needs the user to sign in (OAuth); it stays unavailable until they do", name);
    }

    /// <summary>The server connected: whatever sign-in it needed is done.</summary>
    public void Clear(string name)
    {
        _required.TryRemove(name, out _);
        _outcomes.TryRemove(name, out _);
    }

    /// <summary>The server no longer uses OAuth, or is gone: its sign-in state goes, and any sign-in under way ends.</summary>
    public void Forget(string name)
    {
        Clear(name);
        if (SignInsByServer.TryRemove(name, out var pending))
            pending.Cancel();
    }

    /// <summary>The SDK's OAuth options: <paramref name="signIn"/> for a sign-in's connect, null for every other.</summary>
    public ClientOAuthOptions OptionsFor(string name, McpServerSettings settings, PendingSignIn? signIn)
    {
        var oauth = settings.OAuth;
        var result = new ClientOAuthOptions
        {
            RedirectUri = signIn?.RedirectUri ?? BackgroundRedirectUri,
            ClientId = Blank(oauth.ClientId),
            ClientSecret = Blank(oauth.ClientSecret),
            ClientMetadataDocumentUri = Blank(oauth.ClientMetadataUrl) is { } cimd ? new Uri(cimd) : null,
            DynamicClientRegistration = new DynamicClientRegistrationOptions { ClientName = "mini-rockbot" },
            TokenCache = signIn is null ? Tokens.CacheFor(settings) : signIn.TokenCache = Tokens.FreshCacheFor(settings),
            AuthorizationCallbackHandler = signIn is null
                ? (_, _) =>
                {
                    // Lesson 12: a background connection never registers or asks; it waits for the user.
                    MarkRequired(name);
                    return Task.FromException<AuthorizationResult?>(new McpSignInRequiredException(SignInRequiredMessage(name)));
                }
                : signIn.WaitForUserAsync,
        };
        // Fallbacks only: the server's 401 and its resource metadata name scopes first.
        if (oauth.Scopes.Count > 0)
            result.Scopes = [.. oauth.Scopes];
        return result;
    }

    /// <summary>Whether a failure was the server wanting the user to sign in.</summary>
    public static bool IsSignInRequired(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
            if (e is McpSignInRequiredException)
                return true;
        return false;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>A server wants the user to sign in, and nobody is at a browser.</summary>
internal sealed class McpSignInRequiredException(string message) : Exception(message);

/// <summary>The user or the authorization server refused a sign-in.</summary>
internal sealed class McpSignInRefusedException(string message) : Exception(message);

/// <summary>A sign-in the user started, from its authorization URL to the redirect's code.</summary>
internal sealed class PendingSignIn(string serverName, Uri redirectUri, DateTimeOffset expiresAt, McpOAuth oauth)
{
    private readonly TaskCompletionSource<Uri> _challenge = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<AuthorizationResult> _callback = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<string?> _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _cancel = new();
    private readonly CancellationTokenSource _expiry = new(TimeSpan.FromTicks(Math.Max(1, (expiresAt - DateTimeOffset.UtcNow).Ticks)));
    private string? _state;

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string ServerName => serverName;
    public Uri RedirectUri => redirectUri;
    public DateTimeOffset ExpiresAt => expiresAt;

    /// <summary>The authorization URL, once the SDK has reached that step.</summary>
    public Task<Uri> Challenge => _challenge.Task;

    /// <summary>Null when the sign-in ended connected; otherwise why not.</summary>
    public Task<string?> Finished => _finished.Task;

    /// <summary>Cancelled when a newer sign-in replaces this one, or the server's entry changes.</summary>
    public CancellationToken Cancellation => _cancel.Token;

    /// <summary>Cancelled when the user's time is up.</summary>
    public CancellationToken Expiry => _expiry.Token;

    /// <summary>The cache this sign-in stores into; empty until it succeeds.</summary>
    public ITokenCache? TokenCache { get; set; }

    public async Task<bool> HasTokensAsync() =>
        TokenCache is not null && await TokenCache.GetTokensAsync(CancellationToken.None) is not null;

    /// <summary>The callback the SDK calls with the authorization URL.</summary>
    public async Task<AuthorizationResult?> WaitForUserAsync(AuthorizationCallbackContext context, CancellationToken ct)
    {
        // One authorization per sign-in (lesson 14): the user was handed one URL to open.
        if (_challenge.Task.IsCompleted)
            throw new McpSignInRefusedException(
                $"MCP server '{serverName}' asked for a second authorization during one sign-in; start the sign-in again.");

        var state = QueryParameter(context.AuthorizationUri, "state")
            ?? throw new McpSignInRefusedException(
                $"The authorization URL for '{serverName}' carries no state, so its redirect couldn't be matched.");

        _state = state;
        oauth.SignInsByState[state] = this;
        _challenge.TrySetResult(context.AuthorizationUri);
        // The SDK's token is its own, not the sign-in's: the wait also ends when this sign-in does.
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, _cancel.Token, _expiry.Token);
        return await _callback.Task.WaitAsync(wait.Token);
    }

    public void Complete(AuthorizationResult result) => _callback.TrySetResult(result);

    public void Fail(Exception ex) => _callback.TrySetException(ex);

    public void Cancel()
    {
        try { _cancel.Cancel(); } catch (ObjectDisposedException) { /* Already settled. */ }
    }

    /// <summary>The sign-in ended: its redirect no longer goes anywhere.</summary>
    public void Settle(string? failure)
    {
        if (_state is not null)
            oauth.SignInsByState.TryRemove(new KeyValuePair<string, PendingSignIn>(_state, this));
        _challenge.TrySetCanceled();
        _finished.TrySetResult(failure);
        _expiry.Dispose();
        _cancel.Dispose();
    }

    private static string? QueryParameter(Uri uri, string name)
    {
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            var key = separator < 0 ? pair : pair[..separator];
            if (string.Equals(Uri.UnescapeDataString(key), name, StringComparison.Ordinal))
                return separator < 0 ? "" : Uri.UnescapeDataString(pair[(separator + 1)..].Replace('+', ' '));
        }
        return null;
    }
}
