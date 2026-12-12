using System.Diagnostics;
using System.Text;

namespace MiniRockBot.Sandbox;

/// <summary>One command. <see cref="Environment"/> may set only <see cref="CommandRunner.AllowedVariables"/>.</summary>
public sealed record ExecRequest(string Command, string? Cwd, int? TimeoutSeconds, Dictionary<string, string>? Environment = null);

/// <summary>
/// The result of a command. <see cref="ExitCode"/> is null when the command timed out and was killed.
/// When a stream was too long to return whole, its text is cut to head and tail and the full text
/// stays in the workspace at the matching <c>*Path</c>.
/// </summary>
public sealed record ExecResponse(
    int? ExitCode, bool TimedOut, string Stdout, string Stderr, string? StdoutPath, string? StderrPath);

/// <summary>Runs one shell command in the workspace, with a timeout and bounded output.</summary>
internal sealed class CommandRunner(SandboxSettings settings)
{
    /// <summary>What the kernel may set for a command: who is calling, so <c>rb</c> can say so to the bridge.</summary>
    public static readonly IReadOnlySet<string> AllowedVariables = new HashSet<string>(StringComparer.Ordinal) { "MINIROCKBOT_SESSION", "MINIROCKBOT_RUN" };

    public const int DefaultTimeoutSeconds = 120;
    public const int MaxTimeoutSeconds = 600;

    /// <summary>Characters of each stream returned whole; longer output is cut to half this at each end.</summary>
    public const int StreamLimit = 15_000;

    public async Task<ExecResponse> RunAsync(ExecRequest request, string cwd, CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(Math.Clamp(request.TimeoutSeconds ?? DefaultTimeoutSeconds, 1, MaxTimeoutSeconds));
        var outDir = Path.Combine(settings.Root, ".out");
        Directory.CreateDirectory(outDir);
        var id = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        var stdoutPath = Path.Combine(outDir, id + ".stdout.txt");
        var stderrPath = Path.Combine(outDir, id + ".stderr.txt");

        // The shell writes straight to files, so a large output never sits in memory and a
        // background process that keeps the stream open cannot hold the request.
        var start = new ProcessStartInfo(settings.Shell) { WorkingDirectory = cwd, UseShellExecute = false };
        // The wrapper's own values leave the shell before the command runs: the paths are cleared
        // with `set --`, and the command variable is unset inside the string eval runs.
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("exec >\"$1\" 2>\"$2\" </dev/null; set --; eval \"unset MINIROCKBOT_COMMAND; $MINIROCKBOT_COMMAND\"");
        start.ArgumentList.Add("bash");
        start.ArgumentList.Add(stdoutPath);
        start.ArgumentList.Add(stderrPath);
        start.Environment["MINIROCKBOT_COMMAND"] = request.Command;
        // The token guards the API from other local processes; commands have no use for it.
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("Sandbox__", StringComparison.OrdinalIgnoreCase)).ToList())
            start.Environment.Remove(key);
        foreach (var (key, value) in request.Environment ?? [])
            if (AllowedVariables.Contains(key))
                start.Environment[key] = value;

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start '{settings.Shell}'.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            timedOut = true;
        }

        var (stdout, keptOut) = await CollectAsync(stdoutPath);
        var (stderr, keptErr) = await CollectAsync(stderrPath);
        return new ExecResponse(timedOut ? null : process.ExitCode, timedOut, stdout, stderr, keptOut, keptErr);
    }

    /// <summary>Reads one stream's file: whole (and deleted) when short, else head and tail (and kept).</summary>
    private async Task<(string Text, string? KeptPath)> CollectAsync(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            return ("", null);

        if (info.Length <= StreamLimit * 4L)
        {
            var text = await File.ReadAllTextAsync(path);
            if (text.Length <= StreamLimit)
            {
                File.Delete(path);
                return (text, null);
            }
        }

        var relative = WorkspacePath.Relative(settings.Root, path);
        var half = StreamLimit / 2;
        await using var stream = File.OpenRead(path);
        var head = await ReadCharsAsync(stream, 0, half * 4);
        var tail = await ReadCharsAsync(stream, Math.Max(0, info.Length - half * 4), half * 4);
        var cut = $"\n... [cut: {info.Length:N0} bytes in all; the full output is in {relative}] ...\n";
        return (head[..Math.Min(half, head.Length)] + cut + tail[Math.Max(0, tail.Length - half)..], relative);
    }

    private static async Task<string> ReadCharsAsync(FileStream stream, long offset, int bytes)
    {
        stream.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[bytes];
        var read = await stream.ReadAtLeastAsync(buffer, bytes, throwOnEndOfStream: false);
        // A cut through a multi-byte character decodes as a replacement character; drop it.
        return Encoding.UTF8.GetString(buffer, 0, read).Trim('�');
    }
}
