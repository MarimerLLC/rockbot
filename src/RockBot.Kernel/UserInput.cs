namespace RockBot.Kernel;

/// <summary>The user payload for a message that carries files, so the model knows what was attached.</summary>
public static class UserInput
{
    /// <summary>
    /// The message text with the attached files listed under it. With no paths the text is returned
    /// unchanged. With paths, the text (trimmed; it may be empty) is followed by a blank line and one
    /// <c>attached: &lt;path&gt;</c> line per file; with no text, just those lines. The model reads the
    /// files itself with its normal tools, so this only tells it what is there and where.
    /// </summary>
    public static string WithAttachments(string? text, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
            return text ?? "";

        var trimmed = (text ?? "").Trim();
        var lines = string.Join("\n", paths.Select(path => $"attached: {path}"));
        return trimmed.Length == 0 ? lines : trimmed + "\n\n" + lines;
    }
}
