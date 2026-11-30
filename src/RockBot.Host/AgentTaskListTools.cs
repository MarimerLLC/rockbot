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

    public AgentTaskListTools(AgentTaskList taskList, ILogger logger, IAgentEventPublisher? eventPublisher = null)
    {
        _taskList = taskList;
        _logger = logger;
        _eventPublisher = eventPublisher;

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
        "(1, 2, 3, …) you will use with task_update. Skip it when you are about to hand the " +
        "whole request to a subagent: the subagent keeps its own plan, and yours would end unfinished.")]
    public string TaskCreate(
        [Description("Ordered list of short imperative task descriptions, e.g. " +
                     "[\"Read the planning doc\", \"Search emails for context\", \"Draft response\"]. " +
                     "Empty array clears the list.")] string[] items)
    {
        _logger.LogInformation("Tool call: TaskCreate({Count} items)", items?.Length ?? 0);

        var created = _taskList.CreateOrReplace(items ?? []);

        // #795: create replaces the whole list, so it goes out as a snapshot.
        if (PublishTarget() is { } ctx)
        {
            PublishEvent(ctx, new TaskListSnapshot
            {
                ThreadId = ctx.EffectiveThreadId,
                RunId = ctx.CorrelationId,
                Source = ctx.EffectiveSource,
                Items = [.. created.Select(ToEventItem)],
            });
        }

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

        if (PublishTarget() is { } ctx)
        {
            PublishEvent(ctx, new TaskListDelta
            {
                ThreadId = ctx.EffectiveThreadId,
                RunId = ctx.CorrelationId,
                Source = ctx.EffectiveSource,
                Item = ToEventItem(updated),
            });
        }

        return $"Task {updated.Id} → [{updated.Status}] {updated.Description}";
    }

    private static TaskListItem ToEventItem(AgentTaskList.TaskItem item) => new()
    {
        Id = item.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Description = item.Description,
        Status = item.Status,
    };

    /// <summary>
    /// The run whose task list proxies are told about, or null to keep it to the loop (#795): the
    /// user's own turn (correlated, so it reaches only that turn's proxy) and subagents (broadcast,
    /// keyed by task id). The lists of scheduled tasks, A2A handlers and other background runs stay
    /// private: a proxy would show them as the user's plan.
    /// </summary>
    private ToolProgressContext? PublishTarget() =>
        _eventPublisher is not null
        && ToolProgressNotifier.Current is { } ctx
        && (ctx.CorrelationId is not null || ctx.EffectiveSource.Kind == ReplySourceKind.Subagent)
            ? ctx
            : null;

    // The tools are synchronous, so each event is published in the background; chaining them keeps
    // a snapshot ahead of the deltas that follow it.
    private readonly Lock _publishLock = new();
    private Task _publishTail = Task.CompletedTask;

    // The run the list was last shown for, or null while nothing has been published.
    private ToolProgressContext? _shownFor;

    private void PublishEvent<T>(ToolProgressContext ctx, T evt) where T : class
    {
        lock (_publishLock)
        {
            _shownFor = ctx;
            _publishTail = PublishAfterAsync(_publishTail, ctx, evt);
        }
    }

    /// <summary>
    /// When a run ends with steps still open, takes its list off the proxies: an empty snapshot.
    /// Nothing else can check those steps off once the run is over. A turn that hands the work to
    /// a subagent ends with its plan untouched, and the synthesis run that delivers the answer
    /// later has a list of its own that is never shown; the plan would otherwise sit unchecked
    /// under the answer until the next turn. A list with every step done stays on show.
    /// </summary>
    internal void ClearIfUnfinished()
    {
        if (!_taskList.HasUnfinishedItems)
            return;

        ToolProgressContext? ctx;
        lock (_publishLock) ctx = _shownFor;
        if (ctx is null)
            return;

        PublishEvent(ctx, new TaskListSnapshot
        {
            ThreadId = ctx.EffectiveThreadId,
            RunId = ctx.CorrelationId,
            Source = ctx.EffectiveSource,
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
    /// On dispose, clears a list the run left unfinished (<see cref="ClearIfUnfinished"/>), then
    /// waits (up to <paramref name="timeout"/>) for every task-list event published so far to go
    /// out. <see cref="AgentLoopRunner.RunAsync"/> holds one for the whole run, so its caller's
    /// final reply, published on the same queue, can't overtake the last snapshot or delta; a
    /// proxy drops events for a turn that has already ended (#797).
    /// </summary>
    internal IAsyncDisposable FlushOnDispose(TimeSpan timeout) => new PublishFlush(this, timeout);

    private sealed class PublishFlush(AgentTaskListTools tools, TimeSpan timeout) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            tools.ClearIfUnfinished();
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