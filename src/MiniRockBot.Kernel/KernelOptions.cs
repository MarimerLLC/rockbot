namespace MiniRockBot.Kernel;

/// <summary>Kernel settings, bound from the <c>Kernel</c> configuration section.</summary>
public sealed class KernelOptions
{
    /// <summary>Directory for the kernel's own state (the SQLite database).</summary>
    public string DataDirectory { get; set; } = "data";

    /// <summary>The user's home time zone (IANA id), used to stamp messages and in the prompt.</summary>
    public string HomeTimeZone { get; set; } = "UTC";

    /// <summary>Most model calls in one run before the kernel ends it.</summary>
    public int MaxIterationsPerRun { get; set; } = 50;

    /// <summary>Model alias for new sessions that don't name one.</summary>
    public string DefaultModel { get; set; } = "strong";
}
