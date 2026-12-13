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

    public Task<Stream?> OpenReadAsync(string path, CancellationToken ct)
    {
        Check();
        var key = Normalize(path);
        var bytes = Binaries.TryGetValue(key, out var binary) ? binary
            : Files.TryGetValue(key, out var text) ? System.Text.Encoding.UTF8.GetBytes(text) : null;
        return Task.FromResult<Stream?>(bytes is null ? null : new MemoryStream(bytes));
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
        var directory = Normalize(path).TrimEnd('/');
        var prefix = directory is "" or "." ? "" : directory + "/";
        var sizes = Files.ToDictionary(f => f.Key, f => (long)System.Text.Encoding.UTF8.GetByteCount(f.Value));
        foreach (var (key, bytes) in Binaries)
            sizes[key] = bytes.Length;
        IReadOnlyList<WorkspaceEntry> entries = sizes
            .Where(k => k.Key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(k => (Name: k.Key[prefix.Length..], Size: k.Value))
            .Select(f => f.Name.Contains('/') ? new WorkspaceEntry(f.Name[..f.Name.IndexOf('/')], true) : new WorkspaceEntry(f.Name, false, f.Size))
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
