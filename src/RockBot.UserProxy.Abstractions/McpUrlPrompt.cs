namespace RockBot.UserProxy;

/// <summary>
/// An MCP server's request that the user finish a step in their own browser (#872): a URL-mode
/// elicitation, such as Foragent asking the user to sign in, solve a captcha or enter a 2FA code
/// in its remote browser. It travels in <see cref="AgentReply.StructuredData"/> (JSON) with
/// <see cref="AgentReply.ContentType"/> set to <see cref="ContentType"/>. The reply's
/// <see cref="AgentReply.Content"/> always carries a plain-text line with the link, so a client
/// that doesn't know the content type still shows it.
/// </summary>
/// <remarks>
/// <see cref="Message"/> and <see cref="Url"/> come from the MCP server and are untrusted: render
/// them as text, open the link only when the user clicks it, in a new browsing context without an
/// opener. The agent never opens the link and the model never sees it. When the server reports the
/// step done, an <see cref="McpUrlPromptStatus"/> follows.
/// </remarks>
public sealed record McpUrlPrompt
{
    /// <summary><see cref="AgentReply.ContentType"/> of a reply that carries this prompt.</summary>
    public const string ContentType = "application/vnd.rockbot.mcp-url+json";

    /// <summary>The server's id for the step; an <see cref="McpUrlPromptStatus"/> names it.</summary>
    public required string ElicitationId { get; init; }

    /// <summary>The MCP server that asked.</summary>
    public required string Server { get; init; }

    /// <summary>The link to open (UNTRUSTED).</summary>
    public required string Url { get; init; }

    /// <summary>What the step is for (UNTRUSTED — server-authored text).</summary>
    public required string Message { get; init; }

    /// <summary>The link's host, to show next to the button so the user knows where it goes.</summary>
    public required string Host { get; init; }

    /// <summary>
    /// When the card stops offering the link, even if no <see cref="McpUrlPromptStatus"/> arrived
    /// (the server's hold timed out, or the agent restarted and forgot it). Null from an older agent.
    /// </summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>True when the link may still be offered at <paramref name="now"/>.</summary>
    public bool IsOpenAt(DateTimeOffset now) => ExpiresAt is not { } expires || now < expires;
}

/// <summary>
/// A change in the state of an <see cref="McpUrlPrompt"/> (#872), published to
/// <see cref="UserProxyTopics.UserResponse"/> as its own message type. A frontend ignores an
/// <see cref="ElicitationId"/> it doesn't know. Elicitation ids are the server's, so a card is
/// identified by <see cref="Server"/> and <see cref="ElicitationId"/> together.
/// </summary>
public sealed record McpUrlPromptStatus
{
    public required string SessionId { get; init; }
    public required string ElicitationId { get; init; }

    /// <summary>The server whose link this is (<see cref="McpUrlPrompt.Server"/>). Null from an older agent.</summary>
    public string? Server { get; init; }

    /// <summary>One of <see cref="McpUrlPromptState"/>.</summary>
    public required string State { get; init; }
}

/// <summary>States an <see cref="McpUrlPromptStatus"/> reports.</summary>
public static class McpUrlPromptState
{
    /// <summary>The server says the step is done (<c>notifications/elicitation/complete</c>).</summary>
    public const string Completed = "completed";
}
