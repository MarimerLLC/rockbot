using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RockBot.Host;
using RockBot.Messaging;
using RockBot.Tools;
using RockBot.UserProxy;

namespace RockBot.Agent.ActionGate;

/// <summary>
/// Finds the executor that replays a stored call (#871): the registry's for registry tools
/// (<c>mcp_invoke_tool</c>, <c>schedule_task</c>…), the wrapper catalog's for typed
/// <c>{server}__{tool}</c> wrappers. Native AIFunction tools have none and can't be queued.
/// Resolved lazily so the gate's queue doesn't pull the tool graph in at construction.
/// </summary>
internal sealed class PendingActionExecutors(IServiceProvider services)
{
    public IToolExecutor? Resolve(string toolName)
    {
        if (services.GetService<IToolRegistry>()?.GetExecutor(toolName) is { } executor)
            return executor;
        var directory = services.GetService<IMcpToolDirectory>();
        return directory?.Resolve(null, toolName) is { Wrapper: not null } ? directory.WrapperExecutor : null;
    }
}

/// <summary>
/// The agent's <see cref="IPendingActionQueue"/> (#871): stores a held call, audits it, counts it,
/// and tells every connected frontend. Also expires undecided actions and, at startup, reports
/// approved calls a restart interrupted.
/// </summary>
internal sealed class PendingActionService(
    PendingActionStore store,
    PendingActionAuditLog audit,
    PendingActionExecutors executors,
    IMessagePublisher publisher,
    AgentIdentity agent,
    IOptions<AgentHostOptions> options,
    ILogger<PendingActionService> logger) : BackgroundService, IPendingActionQueue
{
    internal static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    public async ValueTask<PendingActionTicket?> EnqueueAsync(PendingActionRequest request, CancellationToken cancellationToken = default)
    {
        if (executors.Resolve(request.ToolName) is null)
        {
            logger.LogInformation("Not queuing {Tool} for approval: no executor can replay it", request.DisplayName);
            return null;
        }

        var now = store.Time.GetUtcNow();
        var ttlHours = options.Value.ConsequentialActionGate.PendingTtlHours;
        var userOrigin = request.Origin is RunOrigin.UserTurn or RunOrigin.SubagentOfUserTurn;
        var candidate = new PendingAction
        {
            Id = NewId(),
            ToolName = request.ToolName,
            EffectiveToolName = request.EffectiveToolName,
            DisplayName = request.DisplayName,
            Target = request.Target,
            ArgumentsJson = request.ArgumentsJson,
            Summary = PendingActionSummary.Build(request.EffectiveToolName, request.Target, request.ArgumentsJson),
            Origin = ActionGateScope.LogName(request.Origin),
            UserAskedFor = request.UserAskedFor is { } kind ? CompletionEvalTriggers.LogName(kind) : null,
            // Only a user conversation is a thread to report back to; patrol and scheduled
            // sessions aren't, so those approvals report where the user decides them.
            SessionId = userOrigin ? request.SessionId : null,
            RunSessionId = request.RunSessionId ?? request.SessionId,
            Reason = request.Reason == PendingActionReason.Rule ? "rule" : "not-asked",
            RuleId = request.RuleId,
            CreatedAt = now,
            ExpiresAt = now + TimeSpan.FromHours(ttlHours > 0 ? ttlHours : 24),
        };

        var (action, added) = await store.AddOrReuseAsync(candidate, cancellationToken);
        await audit.AppendAsync(PendingActionAuditEntry.From(action, added ? "pending" : "reused", now), cancellationToken);
        if (added)
        {
            HostDiagnostics.ActionGatePending.Add(1, Tags(action));
            logger.LogInformation("Queued {Tool} for the user's approval as {ActionId} (origin={Origin}, reason={Reason})",
                action.DisplayName, action.Id, action.Origin, action.Reason);
            await PublishAsync(action.ToNotice(), cancellationToken);
        }

        return new PendingActionTicket(action.Id, action.ExpiresAt, Reused: !added);
    }

    /// <summary>Tells every frontend about a change in <paramref name="notice"/>'s action.</summary>
    public Task PublishAsync(PendingActionNotice notice, CancellationToken ct) =>
        publisher.PublishAsync($"{UserProxyTopics.UserResponse}.{agent.Name}",
            notice.ToEnvelope<PendingActionNotice>(source: agent.Name), ct);

    /// <summary>Expires due actions: each is audited, counted and announced.</summary>
    internal async Task SweepAsync(CancellationToken ct)
    {
        foreach (var action in await store.ExpireDueAsync(ct))
        {
            HostDiagnostics.ActionGateExpired.Add(1, Tags(action));
            logger.LogInformation("Pending action {ActionId} ({Tool}) expired undecided", action.Id, action.DisplayName);
            await audit.AppendAsync(PendingActionAuditEntry.From(action, "expired", store.Time.GetUtcNow()), ct);
            await PublishAsync(action.ToNotice(message: "Nobody approved it before it expired, so it did not run."), ct);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            foreach (var action in await store.FailInterruptedAsync(stoppingToken))
            {
                await audit.AppendAsync(PendingActionAuditEntry.From(action, "failed", store.Time.GetUtcNow(), action.Message), stoppingToken);
                await PublishAsync(action.ToNotice(), stoppingToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not reconcile approved actions interrupted by a restart");
        }

        using var timer = new PeriodicTimer(SweepInterval, store.Time);
        do
        {
            try
            {
                await SweepAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Pending-action expiry sweep failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal static KeyValuePair<string, object?>[] Tags(PendingAction action) =>
    [
        new("rockbot.tool.name", action.EffectiveToolName),
        new("rockbot.action_gate.origin", action.Origin),
    ];

    /// <summary>A short id the user can type in the CLI.</summary>
    private static string NewId() => "act-" + Guid.NewGuid().ToString("N")[..10];
}
