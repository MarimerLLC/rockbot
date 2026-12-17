namespace MiniRockBot.Host;

/// <summary>
/// The sandbox as the Host sees it, bound from the <c>Sandbox</c> configuration section. The Host
/// only connects: it does not start containers and has no Docker access, so it cannot reach into
/// the bridge's container. Compose (or whatever runs the stack) starts the sandbox.
/// </summary>
public sealed class SandboxSettings
{
    public string? Url { get; set; }

    public string? Token { get; set; }
}
