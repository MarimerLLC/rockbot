using MiniRockBot.Kernel;

namespace MiniRockBot.Host;

/// <summary>Starts the session runner (resuming pending work) and the scheduler, and stops them with the host.</summary>
public sealed class KernelService(SessionRunner runner, Scheduler scheduler) : IHostedService
{
    private readonly CancellationTokenSource _stopping = new();
    private Task _scheduling = Task.CompletedTask;

    public async Task StartAsync(CancellationToken ct)
    {
        await runner.StartAsync(ct);
        _scheduling = scheduler.RunAsync(_stopping.Token);
    }

    public async Task StopAsync(CancellationToken ct)
    {
        await _stopping.CancelAsync();
        await _scheduling;
        await runner.StopAsync();
    }
}
