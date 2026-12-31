using System.Globalization;
using System.Text;
using RockBot.Kernel.Store;
using RockBot.Kernel.Workspace;

namespace RockBot.Kernel;

/// <summary>
/// What the <c>runs</c> tool does with the background runs a session started: list them, send one a
/// message, stop one. Every tool method takes the calling session and may touch only its OWN direct
/// children — any other id throws the same "started no background run" message, so nothing about
/// another session's runs is revealed. <see cref="MessageAsync"/> is the user's own message to a
/// run, whoever started it.
/// </summary>
public sealed class RunCommands(KernelStore store, IModelCatalog models, Func<SessionRunner> runner, KernelOptions options)
{
    private const int Shown = 10;

    /// <summary>The calling session's runs it may act on: running and queued ones plus the most
    /// recent finished ones, 10 in all, active first; it says when there are more.</summary>
    public async Task<string> ListAsync(SessionInfo caller, CancellationToken ct = default)
    {
        var runs = await store.ListRunsAsync(caller.Id, all: true, limit: Shown + 1, ct);
        if (runs.Count == 0)
            return "This session has started no background runs.";

        var text = new StringBuilder();
        foreach (var run in runs.Take(Shown))
        {
            var started = run.Created.ToUniversalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            text.AppendLine($"- {run.Id} ({run.Status}, model {models.NameOf(run.Model)}, started {started} UTC, {run.Steps} steps):");
            text.AppendLine($"  Task: {Clip(OneLine(run.Task), 200)}");
            if (run.Latest is { Length: > 0 } latest)
                text.AppendLine($"  Latest: {Clip(OneLine(latest), 300)}");
            text.AppendLine($"  History: {HistoryMirror.PathFor(run.Id)}");
        }
        if (runs.Count > Shown)
            text.AppendLine($"(The first {Shown}; there are more.)");
        return text.ToString().TrimEnd();
    }

    /// <summary>Sends the run a message with the same kind rule <c>spawn</c> uses.</summary>
    public async Task<string> SendAsync(SessionInfo caller, IReadOnlyList<string> inputs, string id, string message, CancellationToken ct = default)
    {
        await ChildAsync(caller, id, ct);
        var what = await SendToAsync(id, KernelTools.TaskKindOf(inputs), message, ct) switch
        {
            RunState.Working => "it is working, so the message joins its current turn at the next model step",
            RunState.Queued => "it is still queued, and takes the message when it starts",
            _ => "it runs again on its history with the message",
        };
        return $"Sent to {id}: {what}. Its outcome will arrive in this session as an event.";
    }

    /// <summary>The user messages a run — any run, whoever started it — from the web UI or the CLI.
    /// The message is the user's own, as a run started from a chat takes; the run's outcome still
    /// goes to the session that started it, as an event, and nothing else is told of the message.</summary>
    public Task<RunState> MessageAsync(string id, string message, CancellationToken ct = default) =>
        SendToAsync(id, InputKinds.UserTask, message, ct);

    /// <summary>The rules both of them share: a working run takes the message at its next model
    /// step, a queued one takes it when it starts, and a finished one runs again on its history —
    /// which a slot wait may hold up, so the waiting cap applies as it does to <c>spawn</c>. A run
    /// being stopped takes nothing, and one that would make it wait when too many already do is
    /// refused.</summary>
    private async Task<RunState> SendToAsync(string id, string kind, string message, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(message))
            throw new InvalidOperationException("send needs a message.");
        if (runner().IsStopping(id))
            throw new InvalidOperationException($"{id} is still stopping. Try again in a moment.");
        var working = (await store.GetSessionAsync(id, ct))?.OpenRun is not null;
        var queued = !working && await store.HasPendingAsync(id, ct);
        if (!working && !queued && KernelTools.WaitingRefusal(runner().Slots, options) is { } refusal)
            throw new InvalidOperationException(refusal);
        await runner().SubmitAsync(id, kind, message, ct);
        return working ? RunState.Working : queued ? RunState.Queued : RunState.Restarted;
    }

    /// <summary>Stops the run. The stop is not the user's — the tool result says so — so the parent
    /// gets no event of it.</summary>
    public async Task<string> StopAsync(SessionInfo caller, string id, CancellationToken ct = default)
    {
        await ChildAsync(caller, id, ct);
        return await runner().StopRunAsync(id, byUser: false, ct)
            ? $"Stopped {id}. Its history is in {HistoryMirror.PathFor(id)}. Calls it had already made may have taken effect."
            : $"{id} is not running.";
    }

    /// <summary>The caller's own direct child run with this id; any other id — another session's
    /// run, a session that is not a run, one that does not exist — reveals nothing.</summary>
    private async Task<SessionInfo> ChildAsync(SessionInfo caller, string id, CancellationToken ct)
    {
        var session = await store.GetSessionAsync(id, ct);
        if (session is not { Kind: SessionKinds.Run } || session.ParentId != caller.Id)
            throw new InvalidOperationException($"This session started no background run '{id}'.");
        return session;
    }

    private static string OneLine(string text) => text.ReplaceLineEndings(" ").Trim();

    private static string Clip(string text, int max) => text.Length > max ? text[..max] + "…" : text;

    /// <summary>What a run was doing when a message was sent to it.</summary>
    public enum RunState
    {
        /// <summary>It is working, and the message joins its current turn at the next model step.</summary>
        Working,

        /// <summary>It is queued, and takes the message when it starts.</summary>
        Queued,

        /// <summary>It had finished, and runs again on its history with the message.</summary>
        Restarted,
    }
}
