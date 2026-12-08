namespace RockBot.Host;

/// <summary>
/// One consequential tool call as a dispatch site sees it (#871): the name, the argument summary the
/// gate classifies, and — where the site has it — the exact JSON a later approval replays.
/// </summary>
/// <param name="ToolName">The tool name as called.</param>
/// <param name="Arguments">A <c>key=value</c> summary or JSON of the arguments, for classification; may be null.</param>
/// <param name="ArgumentsJson">The exact JSON arguments the tool's executor would receive. Null when
/// the site can't provide them; such a call can't be queued for approval and is refused as before.</param>
/// <param name="ArgumentsJsonFactory">Builds <paramref name="ArgumentsJson"/> on demand, for sites
/// that would otherwise serialize every call's arguments: only a held call needs them.</param>
public sealed record GateCall(string ToolName, string? Arguments, string? ArgumentsJson = null,
    Func<string>? ArgumentsJsonFactory = null)
{
    /// <summary>
    /// The exact JSON arguments, building them if needed. Null when the site gave none or they
    /// can't be serialized; the call is then refused rather than queued.
    /// </summary>
    public string? ResolveArgumentsJson()
    {
        if (ArgumentsJson is not null || ArgumentsJsonFactory is null)
            return ArgumentsJson;
        try
        {
            return ArgumentsJsonFactory();
        }
        catch (Exception ex) when (ex is NotSupportedException or System.Text.Json.JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>Why the gate held a call back for approval (#871).</summary>
public enum PendingActionReason
{
    /// <summary>The originating user message didn't ask for the change (#685's refusal case).</summary>
    NotAsked,
    /// <summary>An <c>ask</c> rule (or <c>if-asked</c> on a run with no user message) requires approval.</summary>
    Rule,
}

/// <summary>A call the gate wants queued for the user's approval (#871).</summary>
public sealed record PendingActionRequest
{
    /// <summary>The tool name as called (<c>mcp_invoke_tool</c>, a typed <c>{server}__{tool}</c> wrapper, <c>create_schedule</c>…).</summary>
    public required string ToolName { get; init; }

    /// <summary>The effective tool (the generic proxy's target).</summary>
    public required string EffectiveToolName { get; init; }

    /// <summary>The name shown to the user (<see cref="ConsequentialActions.DisplayName"/>).</summary>
    public required string DisplayName { get; init; }

    /// <summary>The system the call would change (<see cref="ConsequentialActions.DescribeTarget"/>).</summary>
    public required string Target { get; init; }

    /// <summary>The exact JSON arguments, replayed verbatim on approval.</summary>
    public required string ArgumentsJson { get; init; }

    /// <summary>What started the run.</summary>
    public required RunOrigin Origin { get; init; }

    /// <summary>For user-turn origins, how the originating message was classified.</summary>
    public UserRequestKind? UserAskedFor { get; init; }

    /// <summary>The conversation the run serves (<see cref="ActionGateScope.SessionId"/>); for a patrol, its own session id.</summary>
    public string? SessionId { get; init; }

    /// <summary>The session id of the run that made the call (a subagent's or patrol's own id).</summary>
    public string? RunSessionId { get; init; }

    /// <summary>Why approval is needed.</summary>
    public required PendingActionReason Reason { get; init; }

    /// <summary>The rule that required approval, when one did.</summary>
    public string? RuleId { get; init; }
}

/// <summary>A queued approval (#871).</summary>
/// <param name="Id">The approval id the user approves or rejects.</param>
/// <param name="ExpiresAt">When it expires undecided.</param>
/// <param name="Reused">True when an identical call was already waiting and this returned it.</param>
public sealed record PendingActionTicket(string Id, DateTimeOffset ExpiresAt, bool Reused);

/// <summary>
/// Where the consequential-action gate queues calls for the user's approval (#871). Implemented by
/// the agent, which can replay a stored call; hosts without one keep #685's refusal.
/// </summary>
public interface IPendingActionQueue
{
    /// <summary>
    /// Queues <paramref name="request"/>. Null when the call can't be replayed later (no executor
    /// for the tool), in which case the gate refuses it instead.
    /// </summary>
    ValueTask<PendingActionTicket?> EnqueueAsync(PendingActionRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks the call before it is queued. Null when it can be queued; otherwise the tool result
    /// to return instead (for example, required arguments left out), so the model fixes the call
    /// now rather than the user approving one that can't succeed.
    /// </summary>
    ValueTask<string?> ValidateAsync(PendingActionRequest request, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<string?>(null);
}
