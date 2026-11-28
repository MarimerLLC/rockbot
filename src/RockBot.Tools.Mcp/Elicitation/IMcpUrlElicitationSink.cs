namespace RockBot.Tools.Mcp.Elicitation;

/// <summary>
/// A URL-mode elicitation (#872): the server wants a person to finish a step in their own browser
/// — sign in, solve a captcha, enter a 2FA code — at <see cref="Url"/>. The client shows the person
/// the link and never opens it itself.
/// </summary>
/// <param name="ServerName">The MCP server that asked.</param>
/// <param name="ElicitationId">The server's id for this elicitation; its <c>notifications/elicitation/complete</c> names it.</param>
/// <param name="Url">The link to show the person. Never put in model context, records or logs.</param>
/// <param name="Host">The link's host, safe to log and show the model.</param>
/// <param name="Message">What the server says the step is for (UNTRUSTED — server-authored text).</param>
/// <param name="SessionId">The session of the call that asked, when the caller said; null otherwise.</param>
public sealed record McpUrlElicitation(
    string ServerName,
    string ElicitationId,
    string Url,
    string Host,
    string Message,
    string? SessionId);

/// <summary>
/// Shows the user a URL-mode elicitation's link (#872). The bridge implements it; a coordinator
/// without one declines URL mode as before.
/// </summary>
public interface IMcpUrlElicitationSink
{
    /// <summary>
    /// Delivers the link to the person behind <see cref="McpUrlElicitation.SessionId"/>, or to the
    /// background-tasks session when there is no conversation to reach. True when it was sent; the
    /// coordinator then answers <c>accept</c> (the user has been shown the link), otherwise
    /// <c>decline</c>.
    /// </summary>
    ValueTask<bool> DeliverAsync(McpUrlElicitation elicitation, CancellationToken ct);
}
