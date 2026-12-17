// Ported from MarimerLLC/rockbot src/RockBot.Tools.Abstractions/SharedVolumePath.cs at dee954a.

namespace MiniRockBot.Sandbox;

/// <summary>
/// Resolves a model-supplied path against the workspace and refuses anything that would leave it:
/// a path outside the root, or one where the file or any directory between it and the root is a
/// symbolic link (a planted link could otherwise carry other files out through the file API).
/// </summary>
internal static class WorkspacePath
{
    /// <summary>
    /// Resolves <paramref name="path"/> (relative to <paramref name="root"/>, or absolute) to a full
    /// path inside <paramref name="root"/>, or the root itself for <c>.</c> or an empty path when
    /// <paramref name="allowRoot"/> is set. Returns null when the path is malformed, escapes the
    /// root or passes through a link. The file need not exist.
    /// </summary>
    public static string? Resolve(string root, string? path, bool allowRoot = false)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(path))
            return allowRoot ? fullRoot : null;

        string full;
        try
        {
            // Combine lets a rooted path replace the root; the containment check below decides.
            full = Path.GetFullPath(Path.Combine(fullRoot, path.Trim()))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        if (string.Equals(full, fullRoot, StringComparison.Ordinal))
            return allowRoot ? fullRoot : null;
        if (!IsUnder(fullRoot, full))
            return null;
        return PassesThroughLink(fullRoot, full) ? null : full;
    }

    /// <summary>The path of <paramref name="fullPath"/> relative to the root, with forward slashes.</summary>
    public static string Relative(string root, string fullPath) =>
        Path.GetRelativePath(Path.GetFullPath(root), fullPath).Replace('\\', '/');

    private static bool IsUnder(string fullRoot, string fullPath) =>
        fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static bool PassesThroughLink(string fullRoot, string fullPath)
    {
        var current = fullPath;
        while (current.Length > fullRoot.Length && IsUnder(fullRoot, current))
        {
            try
            {
                // FileInfo reads the link itself, for a file or a directory, existing or dangling.
                if (new FileInfo(current).LinkTarget is not null)
                    return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return true; // cannot tell, so do not trust it
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent))
                break;
            current = parent;
        }

        return false;
    }
}
