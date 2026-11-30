using System.ComponentModel;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using RockBot.UserProxy;

namespace RockBot.Host;

/// <summary>
/// LLM-callable tools for the per-run task list (<see cref="AgentTaskList"/>). Built
/// once per <see cref="AgentLoopRunner.RunAsync"/> invocation over a fresh state object.
///
/// The list itself is rendered into a system message that the loop refreshes from the
/// underlying state — so even if old <c>task_create</c>/<c>task_update</c> tool results
/// get trimmed by <c>TrimLargeToolResults</c>, the model still sees the current list at
/// the next iteration.
/// </summary>
internal sealed class AgentTaskListTools
{
    private readonly AgentTaskList _taskList;
    private readonly ILogger _logger;
    private readonly IAgentEventPublisher? _eventPublisher;
    private readonly TaskListHandOffs? _handOffs;

    // #893: the plan of an earlier turn this run took over, shown under that turn's id.
    private HandedOffTaskList? _takenOver;

    public AgentTaskListTools(
        AgentTaskList taskList, ILogger logger, IAgentEventPublisher? eventPublisher = null,
        TaskListHandOffs? handOffs = null)
    {
        _taskList = taskList;
        _logger = logger;
        _eventPublisher = eventPublisher;
        _handOffs = handOffs;

        // Tool names are pinned to snake_case rather than inherited from the method
        // names: every prompt and directive in the repo refers to them that way, and
        // pointing the model at a name it cannot call is what produced issue #493.
        Tools =
        [
            AIFunctionFactory.Create(TaskCreate,
                new AIFunctionFactoryOptions { Name = "task_create" }),
            AIFunctionFactory.Create(TaskUpdate,
                new AIFunctionFactoryOptions { Name = "task_update" })
        ];
    }

    public IList<AITool> Tools { get; }

    [Description(
        "Record a multi-step plan for the current request as a structured task list. " +
        "Use this once at the start of any non-trivial work to lay out the steps you intend " +
        "to take, then call task_update as each step progresses or completes. The list is " +
        "re-rendered fresh each iteration so it survives context trimming. " +
        "Calling task_create REPLACES the existing list — to add a step you discovered later, " +
        "call task_create again with the full updated set of items. Returns the assigned ids " +
        "(1, 2, 3, …) you will use with task_update. If you hand the work to a subagent, the plan " +
        "stays on show while it works and comes back with its results, for you to check off.")]
    public string TaskCreate(
        [Description("Ordered list of short imperative task descriptions, e.g. " +
                     "[\"Read the planning doc\", \"Search emails for context\", \"Draft response\"]. " +
                     "Empty array clears the list.")] string[] items)
    {
        _logger.LogInformation("Tool call: TaskCreate({Count} items)", items?.Length ?? 0);

        var created = _taskList.CreateOrReplace(items ?? []);

        // #795: create replaces the whole list, so it goes out as a snapshot.
        PublishSnapshot(created);

        if (created.Count == 0)
            return "Task list cleared.";

        var sb = new StringBuilder();
        sb.AppendLine($"Task list set ({created.Count} items):");
        foreach (var item in created)
            sb.AppendLine($"  {item.Id}. [{item.Status}] {item.Description}");
        return sb.ToString().TrimEnd();
    }

    [Description(
        "Update the status of a single task in the current task list. Statuses: " +
        "'pending' (not started), 'in_progress' (currently working), 'completed' (done). " +
        "Mark a task in_progress when you start it and completed when finished — keeping the " +
        "list accurate is what makes it useful across many iterations. A call on its own costs a " +
        "full model round-trip with the whole context, so send it in the same response as your " +
        "next real tool call, not as a step of its own.")]
    public string TaskUpdate(
        [Description("The task id as returned by task_create (1, 2, 3, …)")] int id,
        [Description("New status: 'pending', 'in_progress', or 'completed'")] string status)
    {
        _logger.LogInformation("Tool call: TaskUpdate(id={Id}, status={Status})", id, status);

        if (string.IsNullOrWhiteSpace(status))
            return "Error: status is required (use 'pending', 'in_progress', or 'completed').";

        AgentTaskList.TaskItem? updated;
        try
        {
            updated = _taskList.Update(id, status);
        }
        catch (ArgumentException ex)
        {
            return $"Error: {ex.Message}";
        }

        if (updated is null)
        {
            var snapshot = _taskList.Snapshot();
            if (snapshot.Count == 0)
                return $"Error: no task with id {id} — the task list is empty. Call task_create first.";

            var ids = string.Join(", ", snapshot.Select(t => t.Id));
            return $"Error: no task with id {id}. Known ids: {ids}.";
        }

        if (PublishTarget() is { } target)
        {
            PublishEvent(target, new TaskListDelta
            {
                ThreadId = target.ThreadId,
                RunId = target.RunId,
                Source = target.Source,
                Item = ToEventItem(updated),
            });
        }

        return $"Task {updated.Id} → [{updated.Status}] {updated.Description}";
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
        _taskList.TakeOver(plan.Items);
        _logger.LogInformation(
            "Took over the {Count}-step plan turn {RunId} handed off in {ThreadId}", plan.Items.Count, plan.RunId, threadId);
        PublishSnapshot(_taskList.Snapshot());
        return true;
    }

    private void PublishSnapshot(IReadOnlyList<AgentTaskList.TaskItem> items)
    {
        if (PublishTarget() is not { } target)
            return;

        PublishEvent(target, new TaskListSnapshot
        {
            ThreadId = target.ThreadId,
            RunId = target.RunId,
            Source = target.Source,
            Items = [.. items.Select(ToEventItem)],
        });
    }

    private static TaskListItem ToEventItem(AgentTaskList.TaskItem item) => new()
    {
        Id = item.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Description = item.Description,
        Status = item.Status,
    };

    /// <summary>Where, and as whose plan, the run's task-list events go.</summary>
    private sealed record Target(ToolProgressContext Context, string ThreadId, string? RunId, ReplySource Source);

    /// <summary>
    /// The run whose task list proxies are told about, or null to keep it to the loop (#795): the
    /// user's own turn (correlated, so it reaches only that turn's proxy) and subagents (broadcast,
    /// keyed by task id). The lists of scheduled tasks, A2A handlers and other background runs stay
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

    // Where the list was last shown, or null while nothing has been published.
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
    /// What happens to the list as the run ends. A list with every step done stays on show.
    /// <list type="bullet">
    ///   <item>A user's turn that handed its work to a subagent (<paramref name="handedWorkToSubagent"/>)
    ///   leaves its open plan on show and hands it off (<see cref="TaskListHandOffs"/>): the run
    ///   relaying the results takes it over and checks it off.</item>
    ///   <item>Otherwise a list with steps still open is taken off the proxies (an empty snapshot):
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

        if (!_taskList.HasUnfinishedItems)
            return;

        Target? shown;
        lock (_publishLock) shown = _shownAs;
        if (shown is null)
            return;

        if (handedWorkToSubagent && _takenOver is null && _handOffs is not null
            && shown.RunId is { } runId && shown.Source.Kind == ReplySourceKind.Primary)
        {
            _handOffs.HandOff(new HandedOffTaskList(shown.ThreadId, runId, _taskList.Snapshot()));
            _logger.LogInformation(
                "Handed off the open plan of turn {RunId} in {ThreadId} with its subagent work", runId, shown.ThreadId);
            return;
        }

        PublishEvent(shown, new TaskListSnapshot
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
            _logger.LogDebug(ex, "Failed to publish task list event {Type}", typeof(T).Name);
        }
    }

    /// <summary>Completes once every task-list event published so far has gone out.</summary>
    internal Task WhenPublishedAsync()
    {
        lock (_publishLock) return _publishTail;
    }

    /// <summary>The longest a run waits, as it ends, for its task-list events to go out.</summary>
    internal static readonly TimeSpan PublishFlushTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// On dispose, settles the list (<see cref="Finish"/>, asking <paramref name="handedWorkToSubagent"/>
    /// whether the run handed its work to a subagent), then waits (up to <paramref name="timeout"/>)
    /// for every task-list event published so far to go out. <see cref="AgentLoopRunner.RunAsync"/>
    /// holds one for the whole run, so its caller's final reply, published on the same queue, can't
    /// overtake the last snapshot or delta; a proxy drops events for a turn that has already ended (#797).
    /// </summary>
    internal IAsyncDisposable FlushOnDispose(TimeSpan timeout, Func<bool>? handedWorkToSubagent = null) =>
        new PublishFlush(this, timeout, handedWorkToSubagent);

    private sealed class PublishFlush(AgentTaskListTools tools, TimeSpan timeout, Func<bool>? handedWorkToSubagent)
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
                // Never hold up the reply for long: the list is a progress aid, not the answer.
                tools._logger.LogWarning("Task list events still unpublished after {Timeout}; the run ends without them", timeout);
            }
        }
    }
}
