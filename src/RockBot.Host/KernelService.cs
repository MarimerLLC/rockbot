using RockBot.Kernel;

namespace RockBot.Host;

/// <summary>Starts the session runner (resuming pending work) the scheduler and the location poll, and stops them with the host.</summary>
public sealed class KernelService(SessionRunner runner, Scheduler scheduler, UserLocation location) : IHostedService
{
    private readonly CancellationTokenSource _stopping = new();
    private Task _scheduling = Task.CompletedTask, _locating = Task.CompletedTask;

    public async Task StartAsync(CancellationToken ct)
    {
        await runner.StartAsync(ct);
        _locating = location.RunAsync(_stopping.Token);
        _scheduling = scheduler.RunAsync(_stopping.Token);
    }

    public async Task StopAsync(CancellationToken ct)
    {
        await _stopping.CancelAsync();
        await Task.WhenAll(_scheduling, _locating);
        await runner.StopAsync();
    }
}
