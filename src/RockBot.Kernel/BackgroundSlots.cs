namespace RockBot.Kernel;

/// <summary>
/// The slots a background turn holds while it runs: at most
/// <see cref="KernelOptions.MaxConcurrentBackgroundRuns"/> turns at once, and at most
/// <see cref="KernelOptions.MaxConcurrentRunsPerModel"/> for one model alias. A turn that finds no
/// slot free waits for one — a schedule's fire is never refused, it just waits — and a session's
/// next turn takes a slot again. `spawn` checks <see cref="KernelOptions.MaxWaitingBackgroundRuns"/>
/// against <see cref="Waiting"/> before it starts another run.
/// </summary>
public sealed class BackgroundSlots(KernelOptions options)
{
    private readonly SemaphoreSlim? _global = options.MaxConcurrentBackgroundRuns > 0 ? new SemaphoreSlim(options.MaxConcurrentBackgroundRuns) : null;
    private readonly Dictionary<string, int> _caps = CapsOf(options.MaxConcurrentRunsPerModel);
    private readonly Dictionary<string, SemaphoreSlim> _taken = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private int _running;
    private int _waiting;

    /// <summary>Whether a session of this kind takes a slot for its turn: a run's or a schedule's does.</summary>
    public static bool Counts(string kind) => kind is SessionKinds.Run or SessionKinds.Schedule;

    /// <summary>The background turns holding a slot now.</summary>
    public int Running
    {
        get { lock (_gate) return _running; }
    }

    /// <summary>The background turns waiting for a slot.</summary>
    public int Waiting
    {
        get { lock (_gate) return _waiting; }
    }

    /// <summary>
    /// Takes the slot a turn on <paramref name="model"/> holds, waiting while the caps are full;
    /// <see cref="Release"/> gives it back after the turn. Cancelling <paramref name="ct"/> ends
    /// the wait having taken nothing, so a stop never hangs on a waiting worker.
    /// </summary>
    public async Task AcquireAsync(string model, CancellationToken ct)
    {
        var perModel = Semaphore(model);
        if (_global is null && perModel is null)
            return;
        lock (_gate)
            _waiting++;
        // The model's own slot first: a turn waiting on a full model holds no global slot, so it
        // never keeps a turn on another model from running.
        var tookModel = false;
        try
        {
            if (perModel is not null)
            {
                await perModel.WaitAsync(ct);
                tookModel = true;
            }
            if (_global is not null)
                await _global.WaitAsync(ct);
        }
        catch
        {
            if (tookModel)
                perModel!.Release();
            lock (_gate)
                _waiting--;
            throw;
        }
        lock (_gate)
        {
            _waiting--;
            _running++;
        }
    }

    /// <summary>Gives back the slot <see cref="AcquireAsync"/> took for a turn on this model.</summary>
    public void Release(string model)
    {
        var perModel = Semaphore(model);
        if (_global is null && perModel is null)
            return;
        lock (_gate)
            _running--;
        perModel?.Release();
        _global?.Release();
    }

    /// <summary>
    /// The cap that is full for a turn on <paramref name="model"/> right now — the global one, or
    /// the model's own — or null when a slot would be free. `spawn` uses it to say a run is queued.
    /// </summary>
    public (int Cap, bool PerModel)? Busy(string model)
    {
        if (_global is { CurrentCount: 0 })
            return (options.MaxConcurrentBackgroundRuns, false);
        var perModel = Semaphore(model);
        return perModel is { CurrentCount: 0 } ? (_caps[model], true) : null;
    }

    /// <summary>The semaphore of a capped model alias, created the first time one is asked for.</summary>
    private SemaphoreSlim? Semaphore(string model)
    {
        if (!_caps.ContainsKey(model))
            return null;
        lock (_gate)
            return _taken.TryGetValue(model, out var sem) ? sem : _taken[model] = new SemaphoreSlim(_caps[model]);
    }

    private static Dictionary<string, int> CapsOf(Dictionary<string, int> perModel)
    {
        var caps = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (alias, cap) in perModel)
            if (cap > 0)
                caps[alias] = cap;
        return caps;
    }
}