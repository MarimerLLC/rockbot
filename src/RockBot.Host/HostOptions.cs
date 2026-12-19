namespace RockBot.Host;

/// <summary>The Host's own settings, bound from the <c>Host</c> configuration section (beside <c>Host:AccessToken</c>).</summary>
public sealed class HostOptions
{
    /// <summary>
    /// The most bytes one file may have in <c>POST /workspace/uploads</c>; a file over it is refused.
    /// The whole request body is allowed up to ten times this, so several files fit in one upload.
    /// </summary>
    public long MaxUploadBytes { get; set; } = 52_428_800; // 50 MiB
}
