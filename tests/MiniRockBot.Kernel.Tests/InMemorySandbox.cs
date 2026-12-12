using System.Collections.Concurrent;
using MiniRockBot.Kernel.Workspace;

namespace MiniRockBot.Kernel.Tests;

/// <summary>A workspace held in memory. Commands answer through <see cref="OnExec"/>.</summary>
internal class InMemorySandbox : ISandbox
{
    public ConcurrentDictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

    public Func<string, Task<ExecResult>> OnExec { get; set; } = command => Task.FromResult(new ExecResult(0, false, "", "", null, null));

    public List<string> Commands { get; } = [];

    /// <summary>The environment each command was given, in order.</summary>
    public List<IReadOnlyDictionary<string, string>?> Environments { get; } = [];

    /// <summary>When set, every call fails with this message, as an unreachable sandbox would.</summary>
    public string? Unreachable { get; set; }

    public Task<ExecResult> ExecAsync(string command, string? cwd, int timeoutSeconds, IReadOnlyDictionary<string, string>? environment, CancellationToken ct)
    {
        Check();
        lock (Commands)
        {
            Commands.Add(command);
            Environments.Add(environment);
        }
        return OnExec(command);
    }

    public virtual Task<string?> ReadFileAsync(string path, CancellationToken ct)
    {
        Check();
        return Task.FromResult(Files.GetValueOrDefault(Normalize(path)));
    }

    public Task WriteFileAsync(string path, string content, CancellationToken ct)
    {
        Check();
        Files[Normalize(path)] = content;
        return Task.CompletedTask;
    }

    public ConcurrentDictionary<string, byte[]> Binaries { get; } = new(StringComparer.Ordinal);

    public Task WriteBytesAsync(string path, byte[] content, CancellationToken ct)
    {
        Check();
        Binaries[Normalize(path)] = content;
        return Task.CompletedTask;
    }

    public virtual Task AppendFileAsync(string path, string content, CancellationToken ct)
    {
        Check();
        Files.AddOrUpdate(Normalize(path), content, (_, old) => old + content);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<WorkspaceEntry>> ListAsync(string path, CancellationToken ct)
    {
        Check();
        var prefix = Normalize(path).TrimEnd('/') + "/";
        IReadOnlyList<WorkspaceEntry> entries = Files.Keys
            .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
            .Select(k => k[prefix.Length..])
            .Select(rest => rest.Contains('/') ? new WorkspaceEntry(rest[..rest.IndexOf('/')], true) : new WorkspaceEntry(rest, false))
            .Distinct()
            .OrderBy(e => e.Name, StringComparer.Ordinal)
            .ToList();
        return Task.FromResult(entries);
    }

    private void Check()
    {
        if (Unreachable is not null)
            throw new SandboxException(Unreachable);
    }

    private static string Normalize(string path)
    {
        path = path.Replace('\\', '/');
        if (path.StartsWith("/work/", StringComparison.Ordinal))
            path = path["/work/".Length..];
        return path.StartsWith("./", StringComparison.Ordinal) ? path[2..] : path;
    }
}
