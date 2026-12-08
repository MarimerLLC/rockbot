namespace RockBot.Host;

/// <summary>
/// Per-<see cref="AgentLoopRunner.RunAsync"/> in-memory plan: the agent's committed
/// steps as structured state, so they survive context trimming. The plan is
/// rendered into a system message that <see cref="AgentLoopRunner"/> refreshes from
/// this state on each iteration, rather than living only in the chat history where
/// trimming or aging can degrade it.
/// </summary>
internal sealed class AgentPlan
{
    public const string StatusPending = "pending";
    public const string StatusInProgress = "in_progress";
    public const string StatusCompleted = "completed";

    private static readonly HashSet<string> ValidStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        StatusPending, StatusInProgress, StatusCompleted
    };

    private readonly Lock _gate = new();
    private readonly List<Step> _items = [];

    public sealed record Step(int Id, string Description, string Status);

    /// <summary>
    /// Text of the last plan note added to the conversation, or null when none is
    /// showing. Lets <see cref="ContextNotes.TakePlanUpdate"/> add a note only on change.
    /// </summary>
    public string? LastRendered { get; set; }

    /// <summary>
    /// True when this is the plan of an earlier turn that handed its work to a subagent, taken
    /// over by the run relaying the results (<see cref="PlanHandOffs"/>).
    /// </summary>
    public bool HandedOver { get; private set; }

    /// <summary>Replaces the plan with an earlier run's steps, ids and statuses kept.</summary>
    public void TakeOver(IEnumerable<Step> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        lock (_gate)
        {
            _items.Clear();
            _items.AddRange(items);
            HandedOver = true;
        }
    }

    public bool IsEmpty
    {
        get { lock (_gate) return _items.Count == 0; }
    }

    public bool HasUnfinishedItems
    {
        get
        {
            lock (_gate)
            {
                foreach (var item in _items)
                {
                    if (!string.Equals(item.Status, StatusCompleted, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }
        }
    }

    /// <summary>
    /// Replaces the current plan with the given steps. Each step gets a sequential
    /// id starting at 1 and an initial status of <see cref="StatusPending"/>. Returns
    /// the newly created steps.
    /// </summary>
    public IReadOnlyList<Step> CreateOrReplace(IEnumerable<string> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        lock (_gate)
        {
            _items.Clear();
            var id = 1;
            foreach (var description in items)
            {
                if (string.IsNullOrWhiteSpace(description))
                    continue;
                _items.Add(new Step(id++, description.Trim(), StatusPending));
            }
            return _items.ToArray();
        }
    }

    /// <summary>
    /// Updates a single step's status. Returns the updated step, or null when no
    /// step with the given id exists. Throws <see cref="ArgumentException"/> for
    /// unknown status values.
    /// </summary>
    public Step? Update(int id, string status)
    {
        ArgumentNullException.ThrowIfNull(status);

        if (!ValidStatuses.Contains(status))
            throw new ArgumentException(
                $"Invalid status '{status}'. Valid statuses: {string.Join(", ", ValidStatuses)}.",
                nameof(status));

        var normalized = status.ToLowerInvariant();

        lock (_gate)
        {
            for (var i = 0; i < _items.Count; i++)
            {
                if (_items[i].Id == id)
                {
                    var updated = _items[i] with { Status = normalized };
                    _items[i] = updated;
                    return updated;
                }
            }
            return null;
        }
    }

    public IReadOnlyList<Step> Snapshot()
    {
        lock (_gate) return _items.ToArray();
    }
}
