using System.Text.Json;

namespace RockBot.Ui.Services;

/// <summary>What answering a question asked for: the operation's id, "accept" or "decline", and
/// the form's content — null for a decline and for a URL-mode question's Done (app.js sends no
/// content with either).</summary>
public sealed record QuestionAnswerRequest(string Id, string Action, IReadOnlyDictionary<string, JsonElement>? Content);

/// <summary>
/// One question card's state across the page's refreshes, like <see cref="ApprovalCardState"/>: an
/// answer being sent, one that went through (the reason the card shows until the question leaves
/// the list), or one that failed (the error, with the buttons back). The page keeps one per
/// question it has answers for.
/// </summary>
public sealed class QuestionCardState
{
    public bool Busy { get; set; }

    /// <summary>The reason the question ended with, shown once an answer went through.</summary>
    public string? Answered { get; set; }

    public string? Error { get; set; }
}

/// <summary>
/// The pure helpers behind the question cards and the Operations panel: what an operation is
/// called and how its line reads, whether a link is safe to open, and the sign-in wording — all
/// as the plain client (src/RockBot.Host/ui/app.js at 3d02433, since retired) writes them.
/// </summary>
public static class QuestionText
{
    /// <summary>The card's line while an answer is being sent (v1's card, as the buttons wait).</summary>
    public const string BusyText = "Sending…";

    /// <summary>What a question the Host answered shows when it gave no reason (app.js's send()).</summary>
    public const string AnsweredText = "Answered.";

    /// <summary>The note a server's question carries before its message (app.js's questionForm).</summary>
    public const string ServerTextNote = "What follows is the server's text:";

    /// <summary>The cancel confirm (app.js's cancelOp), shown inline on the card, not by the
    /// browser.</summary>
    public const string CancelConfirm = "Stop it? Its session is told.";

    /// <summary>What a sign-in that gave no link means (app.js's signIn).</summary>
    public const string NoSignInNeeded = "The server let the bridge in without a sign-in.";

    /// <summary>The Operations panel's empty line (app.js's loadOperations).</summary>
    public const string NothingRunning = "Nothing is running in the background, and nothing is watched.";

    /// <summary>The Servers section's empty line (app.js's loadServers).</summary>
    public const string NoServers = "No server needs a sign-in.";

    /// <summary>What an operation is called on its card (app.js's loadOperations): a question says
    /// where it is from — the agent's own ask_user question carries no server.</summary>
    public static string Describe(Operation op) => op.Kind switch
    {
        "question" => op.Server.Length > 0 ? $"Question from {op.Server}/{op.Tool}" : "Question from the agent",
        "watch" => $"Watch on {op.Server} {op.Tool}" + (op.Arguments.ValueKind == System.Text.Json.JsonValueKind.Object
            && op.Arguments.TryGetProperty("Condition", out var condition) && condition.ValueKind == System.Text.Json.JsonValueKind.String
                ? $", only when \"{condition.GetString()}\" ({(op.Arguments.TryGetProperty("Skipped", out var skipped) ? skipped.ToString() : "0")} changes skipped)"
                : ""),
        "a2a" => $"Message to agent {op.Server}",
        _ => $"{op.Server}/{op.Tool}",
    };

    /// <summary>The button that stops a running operation (app.js's loadOperations): a watch is
    /// stopped watching, anything else is cancelled.</summary>
    public static string CancelLabel(Operation op) => op.Kind == "watch" ? "Stop watching" : "Cancel";

    /// <summary>The card's meta line up to the session (app.js's loadOperations): the status, when
    /// it started, the deadline while it runs, and why it ended or was stopped.</summary>
    public static string MetaPrefix(Operation op, Func<DateTimeOffset, string> when)
    {
        var meta = $"{op.Status} · started {when(op.Created)}";
        if (op.Status == "running" && op.Deadline is { } deadline)
            meta += $" · deadline {when(deadline)}";
        if (op.Reason is { Length: > 0 } reason)
            meta += $" · {reason}";
        return meta;
    }

    /// <summary>The whole meta line (app.js's loadOperations): the prefix, the session, the id. A
    /// session-less operation leaves the session out — app.js would print "null" for it.</summary>
    public static string Meta(Operation op, Func<DateTimeOffset, string> when) =>
        op.Session is { Length: > 0 } session
            ? $"{MetaPrefix(op, when)} · session {session} · {op.Id}"
            : $"{MetaPrefix(op, when)} · {op.Id}";

    /// <summary>Whether a link may be opened or linked to: an absolute http or https URL, as
    /// app.js's <c>/^https?:\/\//i</c> test reads it. Anything else is shown as text, never as a
    /// link (v1's McpUrlPromptCard).</summary>
    public static bool IsWebLink(string? url) =>
        url is { Length: > 0 } text
        && (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    /// <summary>A sign-in server's state line (app.js's loadServers): the state, whether it is
    /// connected, and why if it has a message.</summary>
    public static string SignInStateLine(McpSignInServer server)
    {
        var line = server.State + (server.Connected ? ", connected" : "");
        return server.Message is { Length: > 0 } message ? line + " — " + message : line;
    }

    /// <summary>Whether a sign-in error is what the server's own message already says: the bridge
    /// answers a failed start with the reason and keeps it as the server's message too, so both
    /// arrive, and showing both says it twice.</summary>
    public static bool IsServerMessage(McpSignInServer server, string error) =>
        string.Equals(error, server.Message, StringComparison.Ordinal);

    /// <summary>The sign-out confirm (app.js's signOut), shown inline on the server's card.</summary>
    public static string SignOutConfirm(string name) =>
        $"Delete the bridge's tokens for {name}? You'll have to sign in again to use it.";

    /// <summary>The servers the sign-in banner names: those that need a sign-in or are being
    /// signed in to. A signed-in server needs nothing, whatever its connection says.</summary>
    public static IReadOnlyList<McpSignInServer> NeedingSignIn(IReadOnlyList<McpSignInServer> servers) =>
        [.. servers.Where(s => s.State is "sign-in-required" or "pending")];
}
