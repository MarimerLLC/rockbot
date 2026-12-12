using MiniRockBot.Kernel;

namespace MiniRockBot.Host;

/// <summary>Starts the session runner (resuming pending work) and stops it with the host.</summary>
public sealed class KernelService(SessionRunner runner) : IHostedService
{
    public Task StartAsync(CancellationToken ct) => runner.StartAsync(ct);

    public Task StopAsync(CancellationToken ct) => runner.StopAsync();
}
