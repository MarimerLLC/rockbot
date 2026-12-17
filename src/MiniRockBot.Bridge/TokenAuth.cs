using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace MiniRockBot.Bridge;

/// <summary>
/// The bridge's callers present tokens, never keys. The Host's model clients send theirs where a
/// provider key would go (<c>x-api-key</c> for Anthropic, a bearer token for OpenAI-compatible),
/// so they need no change to talk to the bridge. <c>rb</c> in the sandbox has its own token, good
/// for MCP search, call, read and prompt only.
/// </summary>
public static class TokenAuth
{
    public const string Host = "host";
    public const string Sandbox = "sandbox";

    private const string CallerKey = "minirockbot.caller";

    /// <summary>Only the Host's token.</summary>
    public static TBuilder RequireHostToken<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.RequireToken(allowSandbox: false);

    /// <summary>The Host's token or the sandbox's; <see cref="Caller"/> says which.</summary>
    public static TBuilder RequireCallerToken<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.RequireToken(allowSandbox: true);

    /// <summary>Who called: <see cref="Host"/> or <see cref="Sandbox"/>.</summary>
    public static string Caller(HttpContext context) => context.Items[CallerKey] as string ?? Host;

    private static TBuilder RequireToken<TBuilder>(this TBuilder builder, bool allowSandbox) where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (context, next) =>
        {
            var options = context.HttpContext.RequestServices.GetRequiredService<IOptionsMonitor<BridgeOptions>>().CurrentValue;
            var presented = PresentedToken(context.HttpContext.Request);
            // Equal tokens can't be told apart, so the sandbox would pass as the Host. Settings
            // reload, so startup's check isn't enough: refuse everyone until it is fixed.
            if (!string.IsNullOrEmpty(options.SandboxToken) && options.SandboxToken == options.HostToken)
            {
                context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("TokenAuth")
                    .LogError("Bridge:SandboxToken equals Bridge:HostToken; every request is refused until they differ");
                return Results.Problem("The bridge is misconfigured: its sandbox token equals its Host token.", statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            string? caller = Matches(presented, options.HostToken) ? Host
                : allowSandbox && Matches(presented, options.SandboxToken) ? Sandbox
                : null;
            if (caller is null)
                return Results.Unauthorized();
            context.HttpContext.Items[CallerKey] = caller;
            return await next(context);
        });

    internal static string? PresentedToken(HttpRequest request)
    {
        if (request.Headers.TryGetValue("x-api-key", out var key) && !string.IsNullOrEmpty(key))
            return key.ToString();
        var authorization = request.Headers.Authorization.ToString();
        return authorization.StartsWith("Bearer ", StringComparison.Ordinal) ? authorization["Bearer ".Length..] : null;
    }

    internal static bool Matches(string? presented, string? expected) =>
        !string.IsNullOrEmpty(presented) && !string.IsNullOrEmpty(expected)
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), Encoding.UTF8.GetBytes(expected));
}
