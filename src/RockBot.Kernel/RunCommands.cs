using System.Globalization;
using System.Text;
using RockBot.Kernel.Store;
using RockBot.Kernel.Workspace;

namespace RockBot.Kernel;

/// <summary>
/// What the <c>runs</c> tool does with the background runs a session started: list them, send one a
/// message, stop one. Every method takes the calling session and may touch only its OWN direct
/// children — any other id throws the same "started no background run" message, so nothing about
/// another session's runs is revealed.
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

    /// <summary>Sends the run a message with the same kind rule <c>spawn</c> uses. A working run
    /// takes it at its next model step; a finished run starts again on its history, which a slot
    /// wait may hold up, so the waiting cap applies as it does to <c>spawn</c>.</summary>
    public async Task<string> SendAsync(SessionInfo caller, IReadOnlyList<string> inputs, string id, string message, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(message))
            throw new InvalidOperationException("send needs a message.");
        var session = await ChildAsync(caller, id, ct);
        if (runner().IsStopping(id))
            throw new InvalidOperationException($"{id} is still stopping. Try again in a moment.");
        var working = session.OpenRun is not null;
        var queued = !working && await store.HasPendingAsync(id, ct);
        if (!working && !queued && KernelTools.WaitingRefusal(runner().Slots, options) is { } refusal)
            throw new InvalidOperationException(refusal);
        await runner().SubmitAsync(id, KernelTools.TaskKindOf(inputs), message, ct);
        var what = working ? "it is working, so the message joins its current turn at the next model step"
            : queued ? "it is still queued, and takes the message when it starts"
            : "it runs again on its history with the message";
        return $"Sent to {id}: {what}. Its outcome will arrive in this session as an event.";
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
}
