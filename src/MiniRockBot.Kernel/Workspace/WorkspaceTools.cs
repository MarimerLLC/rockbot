using System.ComponentModel;
using System.Text;
using Microsoft.Extensions.AI;

namespace MiniRockBot.Kernel.Workspace;

/// <summary>The <c>shell</c>, <c>read</c>, <c>write</c> and <c>edit</c> tools, all through the sandbox.</summary>
public static class WorkspaceTools
{
    public const int DefaultReadLines = 2000;
    public const int MaxLineLength = 2000;

    /// <summary>Most characters in one read result, so one read cannot fill the context.</summary>
    public const int MaxReadChars = 50_000;

    /// <summary>Who runs a command, for <c>rb</c>: the bridge attributes its calls to this session and run.</summary>
    internal static IReadOnlyDictionary<string, string>? Caller(AIFunctionArguments context)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (context.Context?.TryGetValue(ToolSet.SessionKey, out var value) == true && value is Store.SessionInfo session)
            values["MINIROCKBOT_SESSION"] = session.Id;
        if (ToolSet.RunOf(context) is { } run)
            values["MINIROCKBOT_RUN"] = run;
        return values.Count == 0 ? null : values;
    }

    public static IEnumerable<AIFunction> Create(ISandbox sandbox)
    {
        // A step's tool calls run in parallel; one writer at a time keeps an edit's read-replace-write whole.
        var writes = new SemaphoreSlim(1, 1);
        return
    [
        AIFunctionFactory.Create(
            async (
                AIFunctionArguments context,
                [Description("The bash command to run.")] string command,
                [Description("Working directory, relative to /work. Default: /work.")] string? cwd = null,
                [Description("Seconds before the command is killed. Default 120, most 600.")] int timeout_seconds = 120,
                CancellationToken ct = default) =>
            {
                var timeout = Math.Clamp(timeout_seconds, 1, 600);
                return Shell(await sandbox.ExecAsync(command, cwd, timeout, Caller(context), ct), timeout);
            },
            "shell",
            "Run a bash command in the sandbox, a Linux container whose workspace is /work. Returns the exit code, stdout and stderr."),

        AIFunctionFactory.Create(
            async (
                [Description("File path, relative to /work.")] string path,
                [Description("First line to read, from 1. Default 1.")] int offset = 1,
                [Description("Most lines to read. Default 2000.")] int limit = DefaultReadLines,
                CancellationToken ct = default) =>
                Read(path, await sandbox.ReadFileAsync(path, ct) ?? throw new SandboxException($"'{path}' does not exist."), offset, limit),
            "read",
            "Read a text file in the workspace. Returns numbered lines."),

        AIFunctionFactory.Create(
            async (
                [Description("File path, relative to /work.")] string path,
                [Description("The whole new content of the file.")] string content,
                CancellationToken ct = default) =>
            {
                await writes.WaitAsync(ct);
                try
                {
                    await sandbox.WriteFileAsync(path, content, ct);
                }
                finally
                {
                    writes.Release();
                }
                return $"Wrote {content.Length:N0} characters to {path}.";
            },
            "write",
            "Create or replace a file in the workspace, creating its directories."),

        AIFunctionFactory.Create(
            async (
                [Description("File path, relative to /work.")] string path,
                [Description("Exact text to replace; must occur exactly once in the file.")] string old_text,
                [Description("Replacement text.")] string new_text,
                CancellationToken ct = default) =>
            {
                await writes.WaitAsync(ct);
                try
                {
                    var text = await sandbox.ReadFileAsync(path, ct) ?? throw new SandboxException($"'{path}' does not exist.");
                    await sandbox.WriteFileAsync(path, Edit(path, text, old_text, new_text), ct);
                }
                finally
                {
                    writes.Release();
                }
                return $"Edited {path}.";
            },
            "edit",
            "Replace one exact piece of text in a workspace file."),
    ];
    }

    internal static string Shell(ExecResult result, int timeoutSeconds)
    {
        var text = new StringBuilder();
        text.AppendLine(result.TimedOut
            ? $"timed out after {timeoutSeconds} seconds; the command was killed"
            : $"exit code: {result.ExitCode}");
        if (result.Stdout.Length > 0)
            text.AppendLine("stdout:").AppendLine(result.Stdout.TrimEnd('\n'));
        if (result.Stderr.Length > 0)
            text.AppendLine("stderr:").AppendLine(result.Stderr.TrimEnd('\n'));
        return text.ToString().TrimEnd();
    }

    internal static string Read(string path, string text, int offset, int limit)
    {
        if (text.Length == 0)
            return $"({path} is empty)";

        var lines = text.Split('\n');
        if (lines[^1].Length == 0)
            lines = lines[..^1];
        var first = Math.Max(1, offset);
        if (first > lines.Length)
            throw new SandboxException($"offset {offset} is past the end of {path}, which has {lines.Length} lines.");
        var last = Math.Min(lines.Length, first - 1 + Math.Max(1, limit));

        var result = new StringBuilder();
        for (var n = first; n <= last; n++)
        {
            var line = lines[n - 1].TrimEnd('\r');
            if (line.Length > MaxLineLength)
                line = line[..MaxLineLength] + " [line cut]";
            if (n > first && result.Length + line.Length > MaxReadChars)
            {
                last = n - 1;
                break;
            }
            result.Append(n.ToString().PadLeft(6)).Append('\t').AppendLine(line);
        }
        if (first > 1 || last < lines.Length)
            result.AppendLine($"(lines {first}-{last} of {lines.Length})");
        return result.ToString().TrimEnd();
    }

    internal static string Edit(string path, string text, string oldText, string newText)
    {
        if (oldText.Length == 0)
            throw new SandboxException("old_text is empty.");
        var first = text.IndexOf(oldText, StringComparison.Ordinal);
        if (first < 0)
            throw new SandboxException($"old_text was not found in {path}.");
        if (text.IndexOf(oldText, first + 1, StringComparison.Ordinal) >= 0)
            throw new SandboxException($"old_text occurs more than once in {path}; include more of the surrounding text.");
        return string.Concat(text.AsSpan(0, first), newText, text.AsSpan(first + oldText.Length));
    }
}
