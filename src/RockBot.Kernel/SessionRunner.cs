using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using RockBot.Kernel.Store;

namespace RockBot.Kernel;

/// <summary>
/// The serializer: every input goes into the session's inbox, and one worker per session runs
/// turns on it, one at a time. An input for an idle session starts a turn; one for a busy session
/// joins the running turn at its next model step. Listeners see a session's events, whoever
/// started the turn.
/// </summary>
public sealed class SessionRunner(
    KernelStore store, AgentLoop loop, Notifier notifier, ILogger<SessionRunner> logger, Mcp.IOperationOwners? operations = null,
    Mcp.A2AInbound? inbound = null, BackgroundSlots? slots = null, Workspace.HistoryMirror? mirror = null,
    Titler? titler = null)
{
    private readonly object _gate = new();
    // Running workers, and whether each was woken again while it ran.
    private readonly Dictionary<string, (Task Task, bool WokenAgain)> _workers = [];
    // Each running turn's own source, so CancelTurnAsync can stop one turn without stopping the others.
    private readonly Dictionary<string, CancellationTokenSource> _turns = [];
    // The background runs being stopped. While one is here it starts no turn and hands no outcome on;
    // its own worker ends the stop (EndStopAsync), once its turn is over.
    private readonly Dictionary<string, RunStop> _stops = [];
    private readonly ConcurrentDictionary<string, ImmutableList<Func<TurnEvent, ValueTask>>> _listeners = new();
    // Listeners of every session's events, whoever the session is (the Host's thread news).
    private ImmutableList<Func<TurnEvent, ValueTask>> _allListeners = [];
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>The slots the runner's background turns take, or null when there are no limits.</summary>
    public BackgroundSlots? Slots => slots;

    /// <summary>Takes up the stops a restart cut short, then wakes every session with pending inputs or a run left open.</summary>
    public async Task StartAsync(CancellationToken ct)
    {
        foreach (var (sessionId, byUser) in await store.GetStopsAsync(ct))
            RequestStop(sessionId, byUser, await store.GetActiveRunsBelowAsync(sessionId, ct));
        foreach (var sessionId in await store.GetSessionsWithWorkAsync(ct))
            Wake(sessionId);
    }

    /// <summary>Cancels the running turns (they stay open, to resume) and waits for the workers to end.</summary>
    public async Task StopAsync()
    {
        Task[] running;
        lock (_gate)
        {
            _stopping.Cancel();
            running = _workers.Values.Select(w => w.Task).ToArray();
        }
        await Task.WhenAll(running);
        if (titler is not null)
            await titler.IdleAsync();
    }

    /// <summary>Adds an input to the session's inbox and makes sure a worker will take it.</summary>
    public async Task<long> SubmitAsync(string sessionId, string kind, string payload, CancellationToken ct)
    {
        var id = await store.EnqueueAsync(sessionId, kind, payload, ct);
        Wake(sessionId);
        return id;
    }

    /// <summary>Sends the session's events to <paramref name="listener"/> until the result is disposed.</summary>
    public IDisposable Subscribe(string sessionId, Func<TurnEvent, ValueTask> listener)
    {
        _listeners.AddOrUpdate(sessionId, _ => [listener], (_, list) => list.Add(listener));
        return new Subscription(() => _listeners.AddOrUpdate(sessionId, _ => [], (_, list) => list.Remove(listener)));
    }

    /// <summary>Sends every session's events to <paramref name="listener"/> until the result is disposed.
    /// It hears of a turn's end once its run is closed, so what it then reads shows the session at rest.</summary>
    public IDisposable SubscribeAll(Func<TurnEvent, ValueTask> listener)
    {
        ImmutableInterlocked.Update(ref _allListeners, list => list.Add(listener));
        return new Subscription(() => ImmutableInterlocked.Update(ref _allListeners, list => list.Remove(listener)));
    }

    /// <summary>Completes when the session has no worker running (for tests and shutdown).</summary>
    public Task IdleAsync(string sessionId)
    {
        lock (_gate)
            return _workers.TryGetValue(sessionId, out var worker) ? worker.Task : Task.CompletedTask;
    }

    /// <summary>Makes sure a worker looks at the session (after inputs were queued some other way).</summary>
    public void Wake(string sessionId)
    {
        lock (_gate)
        {
            if (_workers.TryGetValue(sessionId, out var worker))
                _workers[sessionId] = worker with { WokenAgain = true };
            else if (!_stopping.IsCancellationRequested)
                _workers[sessionId] = (Task.Run(() => WorkAsync(sessionId)), false);
        }
    }

    /// <summary>
    /// Stops the session's running turn (the user's Stop, #988): cancels just that turn's source,
    /// so the run is closed and the stop noted while the worker goes on with any pending inputs.
    /// True only when a turn is running and the store says the session has an open run: an early
    /// stop — before the turn opened its run — would claim a run that was not going, and only a
    /// user thread's run is stopped at all (schedules, A2A, background runs and operations
    /// sessions hand their outcome on). Shutdown is untouched.
    /// </summary>
    public async Task<bool> CancelTurnAsync(string sessionId, CancellationToken ct = default)
    {
        if (await store.GetSessionAsync(sessionId, ct) is not { Kind: SessionKinds.User, OpenRun: not null })
            return false;
        CancellationTokenSource? turn;
        lock (_gate)
        {
            if (!_turns.TryGetValue(sessionId, out turn))
                return false;
        }
        try
        {
            turn.Cancel(); // outside the gate: the turn's callbacks must not run under the lock
        }
        catch (Exception ex) when (ex is AggregateException or ObjectDisposedException)
        {
            // A callback that failed, or a turn that ended and disposed its source meanwhile: the
            // stop asked for is over either way, and the endpoint must not fail because of it.
            logger.LogWarning("Stopping the turn of session {SessionId} hit a failed callback: {Error}", sessionId, ex.Message);
        }
        return true;
    }

    /// <summary>A stop asked for: who asked, the stops of the runs below, and whether there was anything to stop.</summary>
    private sealed record RunStop(bool ByUser, IReadOnlyList<(string Id, RunStop Stop)> Below, TaskCompletionSource<bool> Done)
    {
        /// <summary>The turn the stop cut short (empty when it had opened no run), or null when it cut none.</summary>
        public string? CutRun { get; set; }

        /// <summary>Whether that turn already handed the run's operations over.</summary>
        public bool HandedOver { get; set; }
    }

    /// <summary>How long a stop waits for the turn or the run below it to let go; it goes on after that.</summary>
    private static readonly TimeSpan StopPatience = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Stops a background run (the <c>runs</c> tool and the Host's stop endpoint), and every run below
    /// it, which would otherwise wake it. False for any session but a run's, an unknown id, or a run
    /// that has finished with nothing below it still active. This only marks the run and cancels its
    /// turn, or its wait for a slot; the run's worker does the rest, so a stop never races the turn.
    /// When <paramref name="byUser"/> is set, one RunResult event tells the session that started the
    /// run; a stop that session made itself is told by the tool result instead. The stop is stored until
    /// it has ended, so a restart in between ends it rather than resuming the run.
    /// </summary>
    public async Task<bool> StopRunAsync(string sessionId, bool byUser, CancellationToken ct = default)
    {
        if (await store.GetSessionAsync(sessionId, ct) is not { Kind: SessionKinds.Run })
            return false;
        await store.AddStopAsync(sessionId, byUser, ct);
        var stop = RequestStop(sessionId, byUser, await store.GetActiveRunsBelowAsync(sessionId, CancellationToken.None));
        try
        {
            return await stop.Done.Task.WaitAsync(StopPatience, CancellationToken.None);
        }
        catch (TimeoutException)
        {
            return true; // a tool or a run below is slow to let go; the stop holds and ends without us
        }
    }

    /// <summary>Whether the run was told to stop and has not let go yet.</summary>
    public bool IsStopping(string sessionId)
    {
        lock (_gate)
            return _stops.ContainsKey(sessionId);
    }

    /// <summary>Marks the run and those below it as stopping, in one step, then cancels their turns and wakes their workers.</summary>
    private RunStop RequestStop(string sessionId, bool byUser, IReadOnlyList<string> below)
    {
        RunStop stop;
        List<(string Id, CancellationTokenSource? Turn)> marked;
        lock (_gate)
        {
            RunStop Mark(string id, bool user, IReadOnlyList<(string, RunStop)> stops) => _stops.TryGetValue(id, out var asked)
                ? asked
                : _stops[id] = new RunStop(user, stops, new(TaskCreationOptions.RunContinuationsAsynchronously));
            stop = Mark(sessionId, byUser, [.. below.Select(id => (id, Mark(id, false, [])))]);
            marked = [.. below.Append(sessionId).Select(id => (id, _turns.GetValueOrDefault(id)))];
        }
        foreach (var (id, turn) in marked)
        {
            try
            {
                turn?.Cancel(); // outside the gate: the turn's callbacks must not run under the lock
            }
            catch (Exception ex) when (ex is AggregateException or ObjectDisposedException)
            {
                logger.LogWarning("Stopping run {SessionId} hit a failed callback: {Error}", id, ex.Message);
            }
            Wake(id);
        }
        return stop;
    }

    /// <summary>
    /// Ends a stop, on the run's own worker with no turn running, so nothing here can start more work.
    /// The runs below end first, with any started or woken since the stop was asked for. Inputs the run
    /// never took are kept in its history, unanswered, and results among them also go to the session
    /// that started it; then the stop is noted.
    /// </summary>
    /// <remarks>Only a shutdown cancels it, while it waits for the runs below; the restart takes it up again.</remarks>
    private async Task EndStopAsync(string sessionId, RunStop stop)
    {
        var stopped = false;
        try
        {
            var session = (await store.GetSessionAsync(sessionId, CancellationToken.None))!;
            stopped = stop.CutRun is not null || session.OpenRun is not null || await store.HasPendingAsync(sessionId, CancellationToken.None);

            var below = stop.Below;
            for (var pass = 0; pass < 10; pass++)
            {
                foreach (var (id, asked) in below)
                {
                    try
                    {
                        stopped |= await asked.Done.Task.WaitAsync(StopPatience, _stopping.Token);
                        await IdleAsync(id).WaitAsync(StopPatience, _stopping.Token); // so whatever it was handing on is here by now
                    }
                    catch (TimeoutException)
                    {
                        stopped = true; // its mark stays until its worker is done, so it hands nothing on
                    }
                }
                var active = await store.GetActiveRunsBelowAsync(sessionId, CancellationToken.None);
                if (active.Count == 0)
                    break;
                below = [.. active.Select(id => (id, RequestStop(id, false, [])))];
            }
            if (!stopped)
                return; // it had finished, and so had everything below it

            var runId = stop.CutRun is { Length: > 0 } cut ? cut : session.OpenRun ?? Guid.NewGuid().ToString("N");
            await store.SetOpenRunAsync(sessionId, null, CancellationToken.None);
            foreach (var item in await store.DeliverPendingAsync(sessionId, AgentLoop.Render, ct: CancellationToken.None))
            {
                await BroadcastAsync(sessionId, new InputDelivered(sessionId, runId, item.Id)); // whoever sent it gets the run's end too
                if (session.ParentId is { } starter && item.Kind is (InputKinds.OperationResult or InputKinds.ApprovalResult)
                    && await store.GetSessionAsync(starter, CancellationToken.None) is { } above)
                    await SubmitAsync((await store.GetEventSessionAsync(above, CancellationToken.None)).Id, item.Kind, item.Payload, CancellationToken.None);
            }
            await store.AppendMessagesAsync(sessionId,
                [new ChatMessage(ChatRole.Assistant, "Stopped: this run was stopped before it finished.")], CancellationToken.None);
            await BroadcastAsync(sessionId, new RunFinished(sessionId, runId, "The run was stopped."));
            if (stop.ByUser && session.ParentId is { } parent)
                await SubmitAsync(parent, InputKinds.RunResult,
                    $"Background run {sessionId} was stopped by the user before it finished. Don't start it again unless they ask. "
                    + $"Its history is in {Workspace.HistoryMirror.PathFor(sessionId)}. Calls it had already made may have taken effect.",
                    CancellationToken.None);
            // Last, as they reach other services: whoever waits for the stop has heard of it by now.
            if (!stop.HandedOver)
                await HandOverOperationsAsync(session);
            if (mirror is not null)
                await mirror.SyncAsync(sessionId, CancellationToken.None);
        }
        finally
        {
            lock (_gate)
                _stops.Remove(sessionId);
            stop.Done.TrySetResult(stopped);
            try
            {
                if (!_stopping.IsCancellationRequested)
                    await store.ClearStopAsync(sessionId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning("The stop of run {SessionId} has ended but is still stored: {Error}", sessionId, ex.Message);
            }
        }
    }

    private async Task WorkAsync(string sessionId)
    {
        var ct = _stopping.Token;
        var cuttable = false; // a turn is running whose outcome is not handed on: a stop cuts it short
        try
        {
            while (true)
            {
                RunStop? stop;
                lock (_gate)
                {
                    _workers[sessionId] = _workers[sessionId] with { WokenAgain = false };
                    _stops.TryGetValue(sessionId, out stop);
                }
                if (stop is not null)
                {
                    cuttable = false;
                    await EndStopAsync(sessionId, stop);
                    continue;
                }

                var session = await store.GetSessionAsync(sessionId, ct);
                if (session is not null && (session.OpenRun is not null || await store.HasPendingAsync(sessionId, ct)))
                {
                    // A background turn holds a slot while it runs, waiting for one when the caps are
                    // full — it is never dropped, and a stop cancels the wait. Other sessions never
                    // wait. The session's next turn takes a slot again.
                    var background = slots is not null && BackgroundSlots.Counts(session.Kind) ? slots : null;
                    // The turn's source is created and registered before waiting for the slot, so a
                    // stop during the wait cancels the wait itself (AcquireAsync takes this token) and
                    // no model call is made. Each turn runs on its own source, linked to the
                    // shutdown's, so a stop stops this turn alone; the worker goes on either way.
                    var turn = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    lock (_gate)
                    {
                        if (_stops.ContainsKey(sessionId))
                        {
                            turn.Dispose();
                            continue; // stopped before the turn began: the loop's top ends the stop
                        }
                        _turns[sessionId] = turn;
                    }
                    cuttable = true;
                    var runId = "";
                    TurnEvent? end = null;
                    var tookSlot = false;
                    try
                    {
                        if (background is not null)
                        {
                            await background.AcquireAsync(session.Model, turn.Token);
                            tookSlot = true;
                        }
                        // Beside the turn, on the shutdown's token: neither waits for, nor stops, the other.
                        titler?.Start(session, ct);
                        await loop.RunTurnAsync(sessionId, e =>
                            {
                                runId = e.RunId;
                                if (e is not (RunFinished or RunFailed))
                                    return BroadcastAsync(sessionId, e);
                                end = e;
                                return SendAsync(_listeners.GetValueOrDefault(sessionId) ?? [], e);
                            }, turn.Token,
                            async r =>
                            {
                                if (!await HandOnAsync(session, r))
                                    Cut(sessionId, r.RunId, handedOver: true);
                                cuttable = false;
                            }, ct);
                    }
                    catch (OperationCanceledException) when (turn.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        if (session.Kind == SessionKinds.Run)
                            Cut(sessionId, runId, handedOver: false);
                        else
                            await StoppedAsync(sessionId, runId);
                    }
                    finally
                    {
                        lock (_gate)
                        {
                            _turns.Remove(sessionId);
                            turn.Dispose();
                        }
                        if (tookSlot)
                            background!.Release(session.Model);
                        if (end is not null)
                            await SendAsync(_allListeners, end);
                    }
                    continue;
                }

                lock (_gate)
                {
                    if (!_workers[sessionId].WokenAgain)
                    {
                        _workers.Remove(sessionId);
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Remove(sessionId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The worker for session {SessionId} failed; its pending inputs wait for the next one", sessionId);
            Remove(sessionId);
            if (IsStopping(sessionId))
            {
                if (cuttable)
                    Cut(sessionId, "", handedOver: false);
                Wake(sessionId); // the stop still has to be ended
            }
            // A failure outside any run (an empty run id), so listeners waiting for their input stop waiting.
            await BroadcastAsync(sessionId, new RunFailed(sessionId, "", $"The session could not run: {ex.Message}"));
        }
    }

    /// <summary>
    /// What CancelTurnAsync left behind: the loop's finally has closed the run the turn had opened;
    /// the stop is noted in the history so the model sees it on its next turn — interrupted tool
    /// calls are closed by <see cref="PromptBuilder"/> when the prompt is built — the history is
    /// mirrored, and the listeners see the run's end, so a client following it sees
    /// <c>rockbot.stopped</c> and its stream ends. The worker goes on: pending inputs still run in
    /// the next turn.
    /// </summary>
    private async Task StoppedAsync(string sessionId, string runId)
    {
        if (runId.Length == 0)
            return; // the turn was cancelled before it opened a run: its inputs wait for the next turn
        await store.AppendMessagesAsync(sessionId, [new ChatMessage(ChatRole.Assistant, "Stopped: the user stopped this run.")], CancellationToken.None);
        if (mirror is not null)
            await mirror.SyncAsync(sessionId, CancellationToken.None); // after the note, so the JSONL carries it too
        await BroadcastAsync(sessionId, new RunFinished(sessionId, runId, "The user stopped the run."));
    }

    /// <summary>
    /// A background run's operations outlive it: their endings go to the session that started it.
    /// Used when the run ends on its own and when it is stopped, so the operations pass on either way.
    /// </summary>
    private async Task HandOverOperationsAsync(SessionInfo session)
    {
        if (session.Kind == SessionKinds.Run && session.ParentId is not null && operations is not null)
        {
            try
            {
                await operations.HandOverAsync(session.Id, session.ParentId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning("The operations of run {Run} were not handed to {Parent}: {Error}", session.Id, session.ParentId, ex.Message);
            }
        }
    }

    /// <summary>
    /// Sends a run's outcome where it is wanted: a background run's to the session that started
    /// it; a schedule's, or that of a run no user message started, to the notification channel.
    /// A user's own run needs neither: the client that sent the message streams it.
    /// </summary>
    /// <returns>False when a stop came first: the outcome is not handed on, and the stop says what happened.</returns>
    /// <remarks>Not cancellable: the run is still open, and a hand-on half done is worse than a slow stop.</remarks>
    private async Task<bool> HandOnAsync(SessionInfo session, TurnResult result)
    {
        await HandOverOperationsAsync(session);
        lock (_gate)
        {
            if (_stops.ContainsKey(session.Id))
                return false;
        }
        // A peer agent's request: the reply goes back to it. If it no longer waits, the user sees it instead.
        if (session.Kind == SessionKinds.A2A && inbound is not null && await inbound.ReplyAsync(session, result, CancellationToken.None))
            return true;
        if (result.Outcome is not { } outcome)
            return true;
        if (session.Kind == SessionKinds.Run && session.ParentId is not null)
            await SubmitAsync(session.ParentId, InputKinds.RunResult, $"Background run {session.Id} finished.\n\n{outcome}", CancellationToken.None);
        else if (session.Kind == SessionKinds.Schedule || !result.InputKinds.Contains(InputKinds.User))
            await notifier.PublishAsync(session.Id, result.RunId, session.Kind, outcome, CancellationToken.None);
        return true;
    }

    /// <summary>Records on the run's stop that it cut a turn short; nothing when it is not being stopped.</summary>
    private void Cut(string sessionId, string runId, bool handedOver)
    {
        lock (_gate)
        {
            if (_stops.TryGetValue(sessionId, out var stop))
                (stop.CutRun, stop.HandedOver) = (runId, handedOver);
        }
    }

    private void Remove(string sessionId)
    {
        lock (_gate)
            _workers.Remove(sessionId);
    }

    private ValueTask BroadcastAsync(string sessionId, TurnEvent e) =>
        SendAsync(_allListeners.Concat(_listeners.GetValueOrDefault(sessionId) ?? []), e);

    private async ValueTask SendAsync(IEnumerable<Func<TurnEvent, ValueTask>> listeners, TurnEvent e)
    {
        foreach (var listener in listeners)
        {
            try
            {
                await listener(e);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "A listener for session {SessionId} failed", e.SessionId);
            }
        }
    }

    private sealed class Subscription(Action dispose) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                dispose();
        }
    }
}
