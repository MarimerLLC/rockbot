using System.Collections.Immutable;
using MiniRockBot.Kernel.Store;

namespace MiniRockBot.Kernel;

/// <summary>
/// The notification channel: output no client asked for (a schedule's reply, the answer to a
/// background result). Each notification is stored first, so a client that reconnects can
/// replay what it missed, then sent to the connected listeners.
/// </summary>
public sealed class Notifier(KernelStore store)
{
    private ImmutableList<Func<Notification, ValueTask>> _listeners = [];

    public async Task<Notification> PublishAsync(string sessionId, string runId, string kind, string text, CancellationToken ct)
    {
        var notification = await store.AddNotificationAsync(sessionId, runId, kind, text, ct);
        foreach (var listener in _listeners)
        {
            try
            {
                await listener(notification);
            }
            catch (Exception)
            {
                // A listener's failure is its own; the notification is stored either way.
            }
        }
        return notification;
    }

    public IDisposable Subscribe(Func<Notification, ValueTask> listener)
    {
        ImmutableInterlocked.Update(ref _listeners, list => list.Add(listener));
        return new Unsubscriber(() => ImmutableInterlocked.Update(ref _listeners, list => list.Remove(listener)));
    }

    private sealed class Unsubscriber(Action dispose) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                dispose();
        }
    }
}
