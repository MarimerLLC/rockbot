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
    private readonly ConcurrentDictionary<string, ImmutableList<Func<TurnEvent, ValueTask>>> _listeners = new();
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>The slots the runner's background turns take, or null when there are no limits.</summary>
    public BackgroundSlots? Slots => slots;

    /// <summary>Wakes every session with pending inputs or a run that a restart cut short.</summary>
    public async Task StartAsync(CancellationToken ct)
    {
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

    private async Task WorkAsync(string sessionId)
    {
        var ct = _stopping.Token;
        try
        {
            while (true)
            {
                lock (_gate)
                    _workers[sessionId] = _workers[sessionId] with { WokenAgain = false };

                var session = await store.GetSessionAsync(sessionId, ct);
                if (session is not null && (session.OpenRun is not null || await store.HasPendingAsync(sessionId, ct)))
                {
                    // A background turn holds a slot while it runs, waiting for one when the caps are
                    // full — it is never dropped, and a stop cancels the wait. Other sessions never
                    // wait. The session's next turn takes a slot again.
                    var background = slots is not null && BackgroundSlots.Counts(session.Kind) ? slots : null;
                    if (background is not null)
                        await background.AcquireAsync(session.Model, ct);
                    // Each turn runs on its own source, linked to the shutdown's, so CancelTurnAsync
                    // stops this turn alone. A stop closes the run and notes it; the worker goes on
                    // either way. The turn's events name its run, so the note can still end it when
                    // the stop lands after the turn's work.
                    var turn = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    lock (_gate)
                        _turns[sessionId] = turn;
                    var runId = "";
                    // Beside the turn, on the shutdown's token: neither waits for, nor stops, the other.
                    titler?.Start(session, ct);
                    try
                    {
                        await loop.RunTurnAsync(sessionId, e => { runId = e.RunId; return BroadcastAsync(sessionId, e); }, turn.Token, r => HandOnAsync(session, r), ct);
                    }
                    catch (OperationCanceledException) when (turn.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        await StoppedAsync(sessionId, runId);
                    }
                    finally
                    {
                        lock (_gate)
                        {
                            _turns.Remove(sessionId);
                            turn.Dispose();
                        }
                        background?.Release(session.Model);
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
    /// Sends a run's outcome where it is wanted: a background run's to the session that started
    /// it; a schedule's, or that of a run no user message started, to the notification channel.
    /// A user's own run needs neither: the client that sent the message streams it.
    /// </summary>
    /// <remarks>Not cancellable: the run is still open, and a hand-on half done is worse than a slow stop.</remarks>
    private async Task HandOnAsync(SessionInfo session, TurnResult result)
    {
        // A background run's operations outlive it: their endings go to the session that started it.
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
        // A peer agent's request: the reply goes back to it. If it no longer waits, the user sees it instead.
        if (session.Kind == SessionKinds.A2A && inbound is not null && await inbound.ReplyAsync(session, result, CancellationToken.None))
            return;
        if (result.Outcome is not { } outcome)
            return;
        if (session.Kind == SessionKinds.Run && session.ParentId is not null)
            await SubmitAsync(session.ParentId, InputKinds.RunResult, $"Background run {session.Id} finished.\n\n{outcome}", CancellationToken.None);
        else if (session.Kind == SessionKinds.Schedule || !result.InputKinds.Contains(InputKinds.User))
            await notifier.PublishAsync(session.Id, result.RunId, session.Kind, outcome, CancellationToken.None);
    }

    private void Remove(string sessionId)
    {
        lock (_gate)
            _workers.Remove(sessionId);
    }

    private async ValueTask BroadcastAsync(string sessionId, TurnEvent e)
    {
        if (!_listeners.TryGetValue(sessionId, out var listeners))
            return;
        foreach (var listener in listeners)
        {
            try
            {
                await listener(e);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "A listener for session {SessionId} failed", sessionId);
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
