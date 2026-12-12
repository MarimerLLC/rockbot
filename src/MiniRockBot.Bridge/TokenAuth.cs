using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace MiniRockBot.Bridge;

/// <summary>
/// The bridge's callers present tokens, never keys. The Host's model clients send theirs where a
/// provider key would go (<c>x-api-key</c> for Anthropic, a bearer token for OpenAI-compatible),
/// so they need no change to talk to the bridge.
/// </summary>
public static class TokenAuth
{
    public static TBuilder RequireHostToken<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (context, next) =>
        {
            var expected = context.HttpContext.RequestServices.GetRequiredService<IOptionsMonitor<BridgeOptions>>().CurrentValue.HostToken;
            return Matches(PresentedToken(context.HttpContext.Request), expected)
                ? await next(context)
                : Results.Unauthorized();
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
