// Ported from MarimerLLC/rockbot src/RockBot.Tools.Web/WebSearchThrottle.cs at ff6c5cc.
namespace MiniRockBot.Web.Search;

/// <summary>
/// Runs searches one at a time and spaces out the request starts, so a burst of parallel
/// <c>web_search</c> calls does not overrun the provider's per-second quota. One throttle per
/// process: the quota belongs to the API key, not to any caller.
/// </summary>
/// <remarks>
/// A caller holds a <see cref="Lease"/> for the whole search, retries included, and calls
/// <see cref="Lease.WaitForSlotAsync"/> before each HTTP attempt. <see cref="Lease.DeferNextSlot"/>
/// pushes the next start out after a "slow down", for this search's retry or the next caller's search.
/// </remarks>
internal sealed class SearchThrottle(TimeSpan minInterval, TimeProvider? timeProvider = null)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeSpan _minInterval = minInterval < TimeSpan.Zero ? TimeSpan.Zero : minInterval;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    // Only read or written while _gate is held.
    private long? _lastStart;
    private long? _notBefore;

    /// <summary>Waits for exclusive use of the provider. Dispose the lease to let the next caller in.</summary>
    public async Task<Lease> AcquireAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        return new Lease(this);
    }

    private async Task WaitForSlotAsync(CancellationToken ct)
    {
        var wait = TimeSpan.Zero;
        if (_lastStart is { } last && _minInterval - _time.GetElapsedTime(last) > wait)
            wait = _minInterval - _time.GetElapsedTime(last);
        // GetElapsedTime(t) is negative while t is still in the future.
        if (_notBefore is { } notBefore && -_time.GetElapsedTime(notBefore) > wait)
            wait = -_time.GetElapsedTime(notBefore);

        if (wait > TimeSpan.Zero)
            await Task.Delay(wait, _time, ct).ConfigureAwait(false);

        _notBefore = null;
        _lastStart = _time.GetTimestamp();
    }

    private void DeferNextSlot(TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero)
            return;
        var target = _time.GetTimestamp() + (long)(delay.TotalSeconds * _time.TimestampFrequency);
        if (_notBefore is not { } existing || target > existing)
            _notBefore = target;
    }

    /// <summary>Exclusive hold on the provider; one caller uses it, then disposes it.</summary>
    public sealed class Lease : IDisposable
    {
        private SearchThrottle? _owner;

        internal Lease(SearchThrottle owner) => _owner = owner;

        /// <summary>Waits until the next request may start, then records this start.</summary>
        public Task WaitForSlotAsync(CancellationToken ct) =>
            (_owner ?? throw new ObjectDisposedException(nameof(Lease))).WaitForSlotAsync(ct);

        /// <summary>Holds the next request start back by at least <paramref name="delay"/> from now.</summary>
        public void DeferNextSlot(TimeSpan delay) =>
            (_owner ?? throw new ObjectDisposedException(nameof(Lease))).DeferNextSlot(delay);

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?._gate.Release();
    }
}
