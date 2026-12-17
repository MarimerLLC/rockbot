// IsPublic ported from MarimerLLC/rockbot src/RockBot.Browser/UrlGuard.cs at ff6c5cc.
using System.Net;
using System.Net.Sockets;

namespace MiniRockBot.Web.Fetch;

/// <summary>
/// Keeps fetches and rendered pages on the public internet, so a URL (or a redirect, or a script
/// on a page) can't be used to reach the cluster, this pod's own endpoints or a metadata service.
/// The plain HTTP client checks the address it actually connects to; the browser checks every
/// request it routes.
/// </summary>
internal sealed class NetworkGuard(WebOptions options)
{
    /// <summary>
    /// Whether a request to <paramref name="uri"/> may proceed. Non-network schemes the browser
    /// handles itself (data:, blob:, about:) are allowed; other non-http(s) schemes are not.
    /// <paramref name="dnsCache"/> is per page, so many requests to one host cost one lookup.
    /// </summary>
    public async Task<bool> IsAllowedAsync(Uri uri, IDictionary<string, bool> dnsCache, CancellationToken ct)
    {
        if (uri.Scheme is "data" or "blob" or "about")
            return true;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return false;
        if (options.AllowPrivateNetworks)
            return true;

        var host = uri.IdnHost;
        if (dnsCache.TryGetValue(host, out var cached))
            return cached;
        bool allowed;
        try
        {
            allowed = (await ResolveAsync(host, ct)).All(IsPublic);
        }
        catch (SocketException)
        {
            // Unresolvable: let the browser fail the request with its own error.
            allowed = true;
        }
        dnsCache[host] = allowed;
        return allowed;
    }

    /// <summary>
    /// Connects the plain HTTP client, refusing hosts that resolve to a private or local address.
    /// Checking here, at connect time, covers redirects and leaves no gap between check and use.
    /// </summary>
    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct) =>
        new NetworkStream(await ConnectSocketAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, ct), ownsSocket: true);

    /// <summary>
    /// Resolves <paramref name="host"/> and connects to it, unless any of its addresses is private
    /// or local. The browser's proxy connects through this too, so both paths check what they use.
    /// </summary>
    public async Task<Socket> ConnectSocketAsync(string host, int port, CancellationToken ct)
    {
        var addresses = await ResolveAsync(host, ct);
        if (!options.AllowPrivateNetworks && !addresses.All(IsPublic))
            throw new HttpRequestException($"{host} is a private or local network address; only public sites can be fetched.");

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, port, ct);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host.Trim('[', ']'), out var literal))
            return [literal];
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            return [IPAddress.Loopback];
        var addresses = await Dns.GetHostAddressesAsync(host, ct);
        // Every address must be public: a name with one public and one private address could be steered.
        return addresses.Length > 0 ? addresses : throw new SocketException((int)SocketError.HostNotFound);
    }

    /// <summary>
    /// The IPv4 address an IPv6 address carries and leads to, when it carries one: IPv4-mapped
    /// (::ffff:a.b.c.d), IPv4-compatible (::a.b.c.d), NAT64 (64:ff9b::a.b.c.d) and 6to4 (2002:a.b.c.d::).
    /// </summary>
    internal static IPAddress Embedded(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
            return address;
        if (address.IsIPv4MappedToIPv6)
            return address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (b.Take(12).All(x => x == 0) && !(b[12] == 0 && b[13] == 0 && b[14] == 0 && b[15] <= 1))
            return new IPAddress(b[12..16]);                       // ::a.b.c.d (not :: or ::1)
        if (b[0] == 0 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && b[4..12].All(x => x == 0))
            return new IPAddress(b[12..16]);                       // 64:ff9b::/96
        if (b[0] == 0x20 && b[1] == 0x02)
            return new IPAddress(b[2..6]);                         // 2002::/16
        return address;
    }

    /// <summary>True for addresses on the public internet.</summary>
    internal static bool IsPublic(IPAddress address)
    {
        address = Embedded(address);
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            return false;

        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return !(b[0] == 0 ||                                   // 0.0.0.0/8
                     b[0] == 10 ||                                  // 10.0.0.0/8
                     (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||  // 100.64.0.0/10 (CGNAT, tailnets)
                     b[0] == 127 ||                                 // loopback
                     (b[0] == 169 && b[1] == 254) ||                // link-local, cloud metadata
                     (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||   // 172.16.0.0/12
                     (b[0] == 192 && b[1] == 168) ||                // 192.168.0.0/16
                     b[0] >= 224);                                  // multicast and reserved
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return !(address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast ||
                     (b[0] & 0xFE) == 0xFC ||                       // fc00::/7 unique local
                     (b[0] == 0x01 && b[1] == 0 && b.Skip(2).Take(6).All(x => x == 0))); // 100::/64 discard
        }
        return false;
    }
}
