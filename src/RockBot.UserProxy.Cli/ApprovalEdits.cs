using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace RockBot.UserProxy.Cli;

/// <summary>
/// <c>rockbot approvals approve --args/--edit</c> (#879): reading edited arguments, opening them
/// in the user's editor, and reading what the agent made of the edit.
/// </summary>
internal static class ApprovalEdits
{
    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// <paramref name="text"/> as compact JSON when it is a JSON object; otherwise null with
    /// <paramref name="error"/> saying why. The agent checks it against the tool's schema itself.
    /// </summary>
    public static string? TryNormalize(string? text, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "The arguments are empty; give a JSON object.";
            return null;
        }
        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                // An editor buffer may keep a trailing comma or a comment; tolerate both.
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "The arguments must be a JSON object: { \"name\": value, … }.";
                return null;
            }
            return JsonSerializer.Serialize(document.RootElement);
        }
        catch (JsonException ex)
        {
            error = $"That isn't valid JSON: {ex.Message}";
            return null;
        }
    }

    /// <summary>True when two JSON objects say the same thing, formatting aside.</summary>
    public static bool Same(string a, string b)
    {
        try
        {
            using var x = JsonDocument.Parse(a);
            using var y = JsonDocument.Parse(b);
            return JsonElement.DeepEquals(x.RootElement, y.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Indented JSON for the editor; the text unchanged when it isn't JSON.</summary>
    public static string Indent(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return JsonSerializer.Serialize(document.RootElement, Pretty);
        }
        catch (JsonException)
        {
            return json;
        }
    }

    /// <summary>The editor to open: <c>$VISUAL</c>, then <c>$EDITOR</c>, then notepad or vi.</summary>
    public static string EditorCommand(Func<string, string?> env, bool isWindows) =>
        new[] { env("VISUAL"), env("EDITOR") }.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e))?.Trim()
        ?? (isWindows ? "notepad" : "vi");

    /// <summary>
    /// How the editor is started. The command may carry its own arguments (<c>code --wait</c>), so
    /// it goes through the shell. On Windows the command line is given as raw text: ArgumentList
    /// would escape the path's quotes as <c>\"</c>, which <c>cmd /c</c> doesn't understand.
    /// </summary>
    internal static ProcessStartInfo EditorStartInfo(string editor, string path, bool isWindows)
    {
        var start = isWindows
            ? new ProcessStartInfo("cmd.exe") { Arguments = $"/c {editor} \"{path}\"" }
            : new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", $"{editor} \"$1\"", "sh", path } };
        start.UseShellExecute = false;
        return start;
    }

    /// <summary>
    /// Opens <paramref name="json"/> in the user's editor and returns what they saved, or an
    /// error when the editor couldn't run or failed.
    /// </summary>
    public static async Task<(string? Text, string? Error)> EditInEditorAsync(string json, CancellationToken ct)
    {
        var path = Path.Combine(Path.GetTempPath(), $"rockbot-approval-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(path, Indent(json) + Environment.NewLine, ct);
            var editor = EditorCommand(Environment.GetEnvironmentVariable, OperatingSystem.IsWindows());
            using var process = Process.Start(EditorStartInfo(editor, path, OperatingSystem.IsWindows()));
            if (process is null)
                return (null, $"Could not start the editor '{editor}'.");
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0)
                return (null, $"The editor '{editor}' exited with code {process.ExitCode}; nothing was sent.");
            return (await File.ReadAllTextAsync(path, ct), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return (null, $"Could not edit the arguments: {ex.Message}");
        }
        finally
        {
            try { File.Delete(path); } catch { /* temp file */ }
        }
    }

    /// <summary>How the agent answered an approval with edits.</summary>
    internal enum Outcome
    {
        /// <summary>Not an answer to this decision (another action, or a plain broadcast).</summary>
        None,
        /// <summary>Approved with the edits; the call is running or has run.</summary>
        Approved,
        /// <summary>The edit didn't fit the tool; the action is still pending.</summary>
        EditRefused,
        /// <summary>The action could no longer be decided.</summary>
        Unavailable,
    }

    /// <summary>What <paramref name="notice"/> says about this CLI's decision on <paramref name="actionId"/>.</summary>
    public static Outcome Classify(PendingActionNotice notice, string actionId, string sessionId, string userId)
    {
        if (!string.Equals(notice.ActionId, actionId, StringComparison.OrdinalIgnoreCase))
            return Outcome.None;
        if (notice.AnswersSession is { } answers && !string.Equals(answers, sessionId, StringComparison.Ordinal))
            return Outcome.None;
        return notice.State switch
        {
            PendingActionState.Pending when !string.IsNullOrEmpty(notice.EditError) => Outcome.EditRefused,
            // Only an approval of this edit: another client's plain approval of the same action
            // carries no EditSummary, and this decision's own "unavailable" answer is still coming.
            PendingActionState.Approved or PendingActionState.Executed or PendingActionState.Failed
                when !string.IsNullOrEmpty(notice.EditSummary) && string.Equals(notice.DecidedBy, userId, StringComparison.Ordinal)
                => Outcome.Approved,
            PendingActionState.Unavailable => Outcome.Unavailable,
            _ => Outcome.None,
        };
    }
}
