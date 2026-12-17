using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MiniRockBot.Web.Fetch;

namespace MiniRockBot.Web.Browser;

/// <summary>
/// A SOCKS5 proxy on loopback that Chromium makes every connection through: pages, redirect hops,
/// WebSockets, all of it. It resolves the name itself and connects only to addresses the
/// <see cref="NetworkGuard"/> allows, so a redirect, a script or a DNS answer that changes between
/// a check and the connection (rebinding) can't reach a private address. CONNECT only, no auth;
/// it listens on 127.0.0.1 for this process's browser.
/// </summary>
internal sealed class GuardProxy(NetworkGuard guard, ILogger<GuardProxy> logger) : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private TcpListener? _listener;

    /// <summary>Starts listening (once) and returns the proxy address for Chromium.</summary>
    public string Start()
    {
        if (_listener is null)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            _ = AcceptLoopAsync(_listener);
        }
        return $"socks5://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
    }

    private async Task AcceptLoopAsync(TcpListener listener)
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                return;
            }
            _ = ServeAsync(client);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        string? host = null;
        try
        {
            // Greeting: VER, NMETHODS, METHODS. Answer: no authentication.
            var head = await ReadAsync(stream, 2, timeout.Token);
            await ReadAsync(stream, head[1], timeout.Token);
            await stream.WriteAsync(new byte[] { 5, 0 }, timeout.Token);

            // Request: VER, CMD (1 = CONNECT), RSV, ATYP, address, port.
            var request = await ReadAsync(stream, 4, timeout.Token);
            if (request[1] != 1)
            {
                await ReplyAsync(stream, 7, timeout.Token); // command not supported
                return;
            }
            host = request[3] switch
            {
                1 => new IPAddress(await ReadAsync(stream, 4, timeout.Token)).ToString(),
                4 => new IPAddress(await ReadAsync(stream, 16, timeout.Token)).ToString(),
                3 => Encoding.ASCII.GetString(await ReadAsync(stream, (await ReadAsync(stream, 1, timeout.Token))[0], timeout.Token)),
                _ => null,
            };
            var port = BinaryPrimitives.ReadUInt16BigEndian(await ReadAsync(stream, 2, timeout.Token));
            if (host is null)
            {
                await ReplyAsync(stream, 8, timeout.Token); // address type not supported
                return;
            }

            Socket upstream;
            try
            {
                upstream = await guard.ConnectSocketAsync(host, port, timeout.Token);
            }
            catch (Exception ex) when (!_stop.IsCancellationRequested)
            {
                logger.LogWarning("Browser connection to {Host}:{Port} refused: {Message}", host, port, ex.Message);
                await ReplyAsync(stream, 2, timeout.Token); // not allowed by ruleset
                return;
            }

            using var remote = new NetworkStream(upstream, ownsSocket: true);
            await ReplyAsync(stream, 0, timeout.Token);
            // Both directions until either side closes.
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            var up = stream.CopyToAsync(remote, linked.Token);
            var down = remote.CopyToAsync(stream, linked.Token);
            await Task.WhenAny(up, down);
            linked.Cancel();
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or EndOfStreamException)
        {
            logger.LogDebug("Proxy connection to {Host} ended: {Message}", host, ex.Message);
        }
    }

    private static async Task<byte[]> ReadAsync(NetworkStream stream, int count, CancellationToken ct)
    {
        var buffer = new byte[count];
        await stream.ReadExactlyAsync(buffer, ct);
        return buffer;
    }

    // VER, REP, RSV, ATYP = IPv4, BND.ADDR 0.0.0.0, BND.PORT 0.
    private static async Task ReplyAsync(NetworkStream stream, byte code, CancellationToken ct) =>
        await stream.WriteAsync(new byte[] { 5, code, 0, 1, 0, 0, 0, 0, 0, 0 }, ct);

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener?.Stop();
        _stop.Dispose();
        return ValueTask.CompletedTask;
    }
}
