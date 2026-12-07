namespace RockBot.Host;

/// <summary>
/// Whether an <c>invoke_agent</c> call made in the current flow waits for the agent's answer and
/// returns it as the tool result, rather than returning a dispatch acknowledgement and delivering
/// the answer later as a new turn.
/// </summary>
/// <remarks>
/// A wisp sets this for its whole run: a step needs its result before the next step starts, and a
/// wisp's steps execute inside the parent's tool call, so there is no later turn of its own for an
/// answer to arrive in. The flag flows with the async context, so it also covers the tool loop of
/// a wisp's LLM steps. The MCP counterpart is <c>McpTaskContext.Suppress()</c>.
/// </remarks>
public static class A2AInlineResultContext
{
    private static readonly AsyncLocal<bool> Active = new();

    /// <summary>True when agent calls in the current flow return their result inline.</summary>
    public static bool IsActive => Active.Value;

    /// <summary>Makes agent calls in the current flow return their result inline until disposed.</summary>
    public static IDisposable Begin()
    {
        var previous = Active.Value;
        Active.Value = true;
        return new Scope(previous);
    }

    private sealed class Scope(bool previous) : IDisposable
    {
        public void Dispose() => Active.Value = previous;
    }
}
