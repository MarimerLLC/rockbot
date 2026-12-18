// Ported in part from MarimerLLC/rockbot src/RockBot.Host/UserLocationService.cs at ff6c5cc.
using Microsoft.Extensions.Logging;

namespace RockBot.Kernel;

/// <summary>The user's latest fix as the bridge gives it: never coordinates or a street address.</summary>
public sealed record LocationFix(string? Zone, string? City, string? Country, DateTimeOffset ReportedAt);

/// <summary>Where the user is; null when no fix is known. <see cref="LocationUnavailableException"/> when there is no source at all.</summary>
public interface ILocationSource
{
    Task<LocationFix?> GetLatestAsync(CancellationToken ct);
}

/// <summary>No location source is configured (yet).</summary>
public sealed class LocationUnavailableException(string message) : Exception(message);

/// <summary>
/// Follows the user's location (#973): polls the source and keeps the zone the prompt and
/// <c>local</c> schedules use. The home zone stays as configured. A fix older than
/// <see cref="KernelOptions.LocationMaxAgeHours"/>, or none, means home. A failing source keeps the
/// last fix until it is too old. With no source, the zone is always home.
/// </summary>
public sealed class UserLocation(KernelOptions options, ILogger<UserLocation> logger, ILocationSource? source = null, TimeProvider? time = null)
{
    /// <summary>A schedule's time zone that follows the user.</summary>
    public const string Local = "local";

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private volatile LocationFix? _fix;
    private volatile TimeZoneInfo? _zone;
    private bool _failing, _off;

    public TimeZoneInfo Home { get; } = TimeZoneInfo.FindSystemTimeZoneById(options.HomeTimeZone);

    /// <summary>The user's current zone: the fresh fix's, else home.</summary>
    public TimeZoneInfo Zone => Fresh() is not null ? _zone ?? Home : Home;

    /// <summary>The fresh fix, if any.</summary>
    public LocationFix? Fix => Fresh();

    /// <summary>The zone a schedule's stored zone means now.</summary>
    public TimeZoneInfo ZoneOf(string scheduleZone) =>
        scheduleZone == Local ? Zone : TimeZoneInfo.FindSystemTimeZoneById(scheduleZone);

    private LocationFix? Fresh() => _fix is { } f && _time.GetUtcNow() - f.ReportedAt <= TimeSpan.FromHours(options.LocationMaxAgeHours) ? f : null;

    public async Task RunAsync(CancellationToken ct)
    {
        if (source is null)
            return;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await PollOnceAsync(ct))
                    return;
                await Task.Delay(TimeSpan.FromMinutes(options.LocationPollMinutes), _time, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>Polls once; false when there is no source to poll again.</summary>
    public async Task<bool> PollOnceAsync(CancellationToken ct)
    {
        if (source is null)
            return false;
        LocationFix? fix;
        try
        {
            fix = await source.GetLatestAsync(ct);
        }
        catch (LocationUnavailableException ex)
        {
            // The bridge's settings reload, so a source may be configured later: keep asking.
            if (!_off)
                logger.LogInformation("User location: off ({Reason})", ex.Message);
            (_off, _fix) = (true, null);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (!_failing)
                logger.LogWarning("User location: the source failed, keeping the last fix: {Error}", ex.Message);
            _failing = true;
            return true;
        }
        if (_failing)
            logger.LogInformation("User location: the source works again");
        (_failing, _off) = (false, false);

        var before = (Zone.Id, Fresh()?.City);
        if (fix?.Zone is { } id && !TimeZoneInfo.TryFindSystemTimeZoneById(id, out _))
            logger.LogWarning("User location: unknown time zone '{Zone}' in the fix; keeping the zone", id);
        else if (fix?.Zone is { } known)
            _zone = TimeZoneInfo.FindSystemTimeZoneById(known);
        _fix = fix;
        if (before != (Zone.Id, Fresh()?.City))
            logger.LogInformation("User location: zone {Zone} ({City})", Zone.Id, Fresh()?.City ?? "no fresh fix");
        return true;
    }
}
