using System.ComponentModel;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using RockBot.UserProxy;

namespace RockBot.Host;

/// <summary>
/// LLM-callable tools for the per-run plan (<see cref="AgentPlan"/>). Built
/// once per <see cref="AgentLoopRunner.RunAsync"/> invocation over a fresh state object.
///
/// The plan itself is rendered into a system message that the loop refreshes from the
/// underlying state — so even if old <c>plan_set</c>/<c>plan_update</c> tool results
/// get trimmed by <c>TrimLargeToolResults</c>, the model still sees the current plan at
/// the next iteration.
/// </summary>
internal sealed class AgentPlanTools
{
    private readonly AgentPlan _plan;
    private readonly ILogger _logger;
    private readonly IAgentEventPublisher? _eventPublisher;
    private readonly PlanHandOffs? _handOffs;

    // #893: the plan of an earlier turn this run took over, shown under that turn's id.
    private HandedOffPlan? _takenOver;

    public AgentPlanTools(
        AgentPlan plan, ILogger logger, IAgentEventPublisher? eventPublisher = null,
        PlanHandOffs? handOffs = null)
    {
        _plan = plan;
        _logger = logger;
        _eventPublisher = eventPublisher;
        _handOffs = handOffs;

        // Tool names are pinned to snake_case rather than inherited from the method
        // names: every prompt and directive in the repo refers to them that way, and
        // pointing the model at a name it cannot call is what produced issue #493.
        Tools =
        [
            AIFunctionFactory.Create(PlanSet,
                new AIFunctionFactoryOptions { Name = PlanSetName }),
            AIFunctionFactory.Create(PlanUpdate,
                new AIFunctionFactoryOptions { Name = PlanUpdateName })
        ];
    }

    /// <summary>The tool that sets (replaces) the whole plan.</summary>
    internal const string PlanSetName = "plan_set";

    /// <summary>The tool that changes one step's status.</summary>
    internal const string PlanUpdateName = "plan_update";

    public IList<AITool> Tools { get; }

    [Description(
        "Set your plan for the current request: the steps you intend to take, in order. " +
        "Use this once at the start of any non-trivial work, then call plan_update as each step " +
        "progresses or completes. The plan is re-rendered fresh each iteration so it survives " +
        "context trimming. Calling plan_set REPLACES the existing plan — to add a step you " +
        "discovered later, call plan_set again with the full updated set of steps. Returns the " +
        "assigned step ids (1, 2, 3, …) you will use with plan_update. If you hand the work to a " +
        "subagent, the plan stays on show while it works and comes back with its results, for you " +
        "to check off.")]
    public string PlanSet(
        [Description("Ordered list of short imperative step descriptions, e.g. " +
                     "[\"Read the planning doc\", \"Search emails for context\", \"Draft response\"]. " +
                     "Empty array clears the plan.")] string[] items)
    {
        _logger.LogInformation("Tool call: PlanSet({Count} steps)", items?.Length ?? 0);

        var created = _plan.CreateOrReplace(items ?? []);

        // #795: plan_set replaces the whole plan, so it goes out as a snapshot.
        PublishSnapshot(created);

        if (created.Count == 0)
            return "Plan cleared.";

        var sb = new StringBuilder();
        sb.AppendLine($"Plan set ({created.Count} steps):");
        foreach (var item in created)
            sb.AppendLine($"  {item.Id}. [{item.Status}] {item.Description}");
        return sb.ToString().TrimEnd();
    }

    [Description(
        "Update the status of a single step of your current plan. Statuses: " +
        "'pending' (not started), 'in_progress' (currently working), 'completed' (done). " +
        "Mark a step in_progress when you start it and completed when finished — keeping the " +
        "plan accurate is what makes it useful across many iterations. A call on its own costs a " +
        "full model round-trip with the whole context, so send it in the same response as your " +
        "next real tool call, not as a step of its own.")]
    public string PlanUpdate(
        [Description("The step id as returned by plan_set (1, 2, 3, …)")] int id,
        [Description("New status: 'pending', 'in_progress', or 'completed'")] string status)
    {
        _logger.LogInformation("Tool call: PlanUpdate(id={Id}, status={Status})", id, status);

        if (string.IsNullOrWhiteSpace(status))
            return "Error: status is required (use 'pending', 'in_progress', or 'completed').";

        AgentPlan.Step? updated;
        try
        {
            updated = _plan.Update(id, status);
        }
        catch (ArgumentException ex)
        {
            return $"Error: {ex.Message}";
        }

        if (updated is null)
        {
            var snapshot = _plan.Snapshot();
            if (snapshot.Count == 0)
                return $"Error: no step with id {id} — the plan is empty. Call plan_set first.";

            var ids = string.Join(", ", snapshot.Select(t => t.Id));
            return $"Error: no step with id {id}. Known ids: {ids}.";
        }

        if (PublishTarget() is { } target)
        {
            PublishEvent(target, new PlanDelta
            {
                ThreadId = target.ThreadId,
                RunId = target.RunId,
                Source = target.Source,
                Item = ToEventItem(updated),
            });
        }

        return $"Step {updated.Id} → [{updated.Status}] {updated.Description}";
    }

    /// <summary>
    /// Takes over the plan an earlier turn in this conversation handed off with its work, if
    /// there is one (#893). This run relays that work's results, so it shows the plan, under the
    /// earlier turn's id, and is the one to check it off. Returns whether there was one.
    /// </summary>
    internal bool TryTakeOver(string threadId)
    {
        if (_handOffs?.Find(threadId) is not { } plan)
            return false;

        _takenOver = plan;
        _plan.TakeOver(plan.Items);
        _logger.LogInformation(
            "Took over the {Count}-step plan turn {RunId} handed off in {ThreadId}", plan.Items.Count, plan.RunId, threadId);
        PublishSnapshot(_plan.Snapshot());
        return true;
    }

    private void PublishSnapshot(IReadOnlyList<AgentPlan.Step> items)
    {
        if (PublishTarget() is not { } target)
            return;

        PublishEvent(target, new PlanSnapshot
        {
            ThreadId = target.ThreadId,
            RunId = target.RunId,
            Source = target.Source,
            Items = [.. items.Select(ToEventItem)],
        });
    }

    private static PlanItem ToEventItem(AgentPlan.Step item) => new()
    {
        Id = item.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Description = item.Description,
        Status = item.Status,
    };

    /// <summary>Where, and as whose plan, the run's plan events go.</summary>
    private sealed record Target(ToolProgressContext Context, string ThreadId, string? RunId, ReplySource Source);

    /// <summary>
    /// The run whose plan proxies are told about, or null to keep it to the loop (#795): the
    /// user's own turn (correlated, so it reaches only that turn's proxy) and subagents (broadcast,
    /// keyed by run id). The plans of scheduled tasks, A2A handlers and other background runs stay
    /// private: a proxy would show them as the user's plan.
    ///
    /// The exception is a plan this run took over (#893): it goes out as background work, under the
    /// id of the turn that made it, for as long as no newer turn of the user's has superseded it.
    /// </summary>
    private Target? PublishTarget()
    {
        if (_eventPublisher is null || ToolProgressNotifier.Current is not { } ctx)
            return null;

        if (_takenOver is { } plan)
            return _handOffs!.IsCurrent(plan) ? new Target(ctx, plan.ThreadId, plan.RunId, ReplySource.Primary) : null;

        return ctx.CorrelationId is not null || ctx.EffectiveSource.Kind == ReplySourceKind.Subagent
            ? new Target(ctx, ctx.EffectiveThreadId, ctx.CorrelationId, ctx.EffectiveSource)
            : null;
    }

    // The tools are synchronous, so each event is published in the background; chaining them keeps
    // a snapshot ahead of the deltas that follow it.
    private readonly Lock _publishLock = new();
    private Task _publishTail = Task.CompletedTask;

    // Where the plan was last shown, or null while nothing has been published.
    private Target? _shownAs;

    private void PublishEvent<T>(Target target, T evt) where T : class
    {
        lock (_publishLock)
        {
            _shownAs = target;
            _publishTail = PublishAfterAsync(_publishTail, target.Context, evt);
        }
    }

    /// <summary>
    /// What happens to the plan as the run ends. A plan with every step done stays on show.
    /// <list type="bullet">
    ///   <item>A user's turn that handed its work to a subagent (<paramref name="handedWorkToSubagent"/>)
    ///   leaves its open plan on show and hands it off (<see cref="PlanHandOffs"/>): the run
    ///   relaying the results takes it over and checks it off.</item>
    ///   <item>Otherwise a plan with steps still open is taken off the proxies (an empty snapshot):
    ///   nothing can check those steps off once the run is over.</item>
    /// </list>
    /// </summary>
    internal void Finish(bool handedWorkToSubagent)
    {
        if (_takenOver is { } plan)
        {
            var stillShown = _handOffs!.IsCurrent(plan);
            _handOffs.Release(plan);
            // A newer turn of the user's owns the plan on show now: leave it alone.
            if (!stillShown)
                return;
        }

        if (!_plan.HasUnfinishedItems)
            return;

        Target? shown;
        lock (_publishLock) shown = _shownAs;
        if (shown is null)
            return;

        if (handedWorkToSubagent && _takenOver is null && _handOffs is not null
            && shown.RunId is { } runId && shown.Source.Kind == ReplySourceKind.Primary)
        {
            _handOffs.HandOff(new HandedOffPlan(shown.ThreadId, runId, _plan.Snapshot()));
            _logger.LogInformation(
                "Handed off the open plan of turn {RunId} in {ThreadId} with its subagent work", runId, shown.ThreadId);
            return;
        }

        PublishEvent(shown, new PlanSnapshot
        {
            ThreadId = shown.ThreadId,
            RunId = shown.RunId,
            Source = shown.Source,
            Items = [],
        });
    }

    private async Task PublishAfterAsync<T>(Task previous, ToolProgressContext ctx, T evt) where T : class
    {
        await previous;
        try
        {
            await _eventPublisher!.PublishForRunAsync(evt, ctx);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to publish plan event {Type}", typeof(T).Name);
        }
    }

    /// <summary>Completes once every plan event published so far has gone out.</summary>
    internal Task WhenPublishedAsync()
    {
        lock (_publishLock) return _publishTail;
    }

    /// <summary>The longest a run waits, as it ends, for its plan events to go out.</summary>
    internal static readonly TimeSpan PublishFlushTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// On dispose, settles the plan (<see cref="Finish"/>, asking <paramref name="handedWorkToSubagent"/>
    /// whether the run handed its work to a subagent), then waits (up to <paramref name="timeout"/>)
    /// for every plan event published so far to go out. <see cref="AgentLoopRunner.RunAsync"/>
    /// holds one for the whole run, so its caller's final reply, published on the same queue, can't
    /// overtake the last snapshot or delta; a proxy drops events for a turn that has already ended (#797).
    /// </summary>
    internal IAsyncDisposable FlushOnDispose(TimeSpan timeout, Func<bool>? handedWorkToSubagent = null) =>
        new PublishFlush(this, timeout, handedWorkToSubagent);

    private sealed class PublishFlush(AgentPlanTools tools, TimeSpan timeout, Func<bool>? handedWorkToSubagent)
        : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            tools.Finish(handedWorkToSubagent?.Invoke() == true);
            try
            {
                await tools.WhenPublishedAsync().WaitAsync(timeout);
            }
            catch (TimeoutException)
            {
                // Never hold up the reply for long: the plan is a progress aid, not the answer.
                tools._logger.LogWarning("Plan events still unpublished after {Timeout}; the run ends without them", timeout);
            }
        }
    }
}
