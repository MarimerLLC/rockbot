using RockBot.Tools;

namespace RockBot.Agent.McpBridge.Attachments;

/// <summary>
/// Default <see cref="IAttachmentStorage"/> backed by the shared filesystem volume mounted at
/// <c>${ROCKBOT_SHARED_PATH}/attachments</c>, falling back to <c>/rockbot/shared/attachments</c>
/// when the env var is unset (e.g. local dev outside Docker). The directory is created on
/// construction so callers can write into it without bootstrapping.
/// </summary>
public sealed class AttachmentStorage : IAttachmentStorage
{
    public string BasePath { get; }

    public AttachmentStorage()
        : this(ResolveDefaultBasePath())
    {
    }

    /// <summary>
    /// Constructs an instance pointing at an explicit directory — primarily for tests.
    /// </summary>
    public AttachmentStorage(string basePath)
    {
        BasePath = basePath ?? throw new ArgumentNullException(nameof(basePath));
        Directory.CreateDirectory(BasePath);
    }

    private static string ResolveDefaultBasePath()
    {
        var sharedRoot = Environment.GetEnvironmentVariable("ROCKBOT_SHARED_PATH");
        if (string.IsNullOrWhiteSpace(sharedRoot))
            sharedRoot = "/rockbot/shared";
        return Path.Combine(sharedRoot, "attachments");
    }

    public Task<byte[]> ReadAsync(string path, CancellationToken ct)
    {
        var resolved = ResolveReadPath(path);
        return File.ReadAllBytesAsync(resolved, ct);
    }

    private string ResolveReadPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Attachment path must not be empty.", nameof(path));

        // The path comes from model-controlled tool arguments, and the bridge sends the file it
        // names to an MCP server, so it must stay inside the base directory (#956). Relative paths
        // resolve under the base; absolute paths must point inside it. SharedVolumePath refuses
        // `..` escapes, sibling directories that merely share the base's name as a prefix, and
        // anything reached through a symbolic link: script pods run model-written code against
        // the same volume, so a link planted there could point at the agent's own files.
        //
        // The shared-volume convention is to refer to files via `<subdir>/<file>` from the volume
        // root. Scripts and the file tools speak that form, so the model naturally writes
        // `attachments/foo.pdf` even though BasePath already ends in `/attachments`. Strip the
        // redundant leaf so the path resolves to a single layer instead of
        // `<base>/attachments/foo.pdf`.
        var normalized = Path.IsPathRooted(path) ? path : StripRedundantBaseLeaf(path);
        return SharedVolumePath.Resolve(BasePath, normalized)
            ?? throw new UnauthorizedAccessException(
                $"Attachment path '{path}' is outside the shared attachments directory '{BasePath}', " +
                "or is reached through a symbolic link.");
    }

    private string StripRedundantBaseLeaf(string relativePath)
    {
        var leaf = Path.GetFileName(BasePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(leaf)) return relativePath;

        ReadOnlySpan<char> span = relativePath;
        if (span.StartsWith(leaf, StringComparison.OrdinalIgnoreCase)
            && span.Length > leaf.Length
            && (span[leaf.Length] == '/' || span[leaf.Length] == '\\'))
        {
            return relativePath[(leaf.Length + 1)..];
        }
        return relativePath;
    }

    public async Task<string> WriteAsync(string preferredFileName, byte[] data, CancellationToken ct)
    {
        Directory.CreateDirectory(BasePath);
        var sanitized = SanitizeFileName(preferredFileName);
        var finalName = ResolveCollision(sanitized);
        var fullPath = Path.Combine(BasePath, finalName);
        await File.WriteAllBytesAsync(fullPath, data, ct);
        return fullPath;
    }

    private string ResolveCollision(string name)
    {
        var fullPath = Path.Combine(BasePath, name);
        if (!File.Exists(fullPath))
            return name;

        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (var i = 2; i < int.MaxValue; i++)
        {
            var candidate = $"{stem}-{i}{ext}";
            if (!File.Exists(Path.Combine(BasePath, candidate)))
                return candidate;
        }
        throw new IOException($"Could not resolve filename collision for '{name}'.");
    }

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "attachment";

        // Always keep just the leaf so server responses can't write into arbitrary directories.
        var leaf = Path.GetFileName(name);
        if (string.IsNullOrEmpty(leaf))
            leaf = name;

        var invalid = Path.GetInvalidFileNameChars();
        var buffer = leaf.ToCharArray();
        for (var i = 0; i < buffer.Length; i++)
        {
            if (Array.IndexOf(invalid, buffer[i]) >= 0)
                buffer[i] = '_';
        }
        var sanitized = new string(buffer);
        return string.IsNullOrWhiteSpace(sanitized) ? "attachment" : sanitized;
    }
}
