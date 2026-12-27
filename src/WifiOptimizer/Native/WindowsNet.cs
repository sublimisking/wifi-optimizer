using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using WifiOptimizer.Core;

namespace WifiOptimizer.Native;

/// <summary>Joins networks and finds the address the Wi-Fi card got there.</summary>
public sealed class WindowsWifi(Wlan wlan) : IWifi, ILinkInfo
{
    public Link? Current() => wlan.Current();

    public long ReceivedBytes() => Traffic.ReceivedBytes(wlan.Card);

    /// <summary>What Windows already knows, without a new scan.</summary>
    public IReadOnlyList<AccessPoint> Known() => wlan.List();

    /// <summary>Changing a setting restarts the card. It is back once Windows can list networks again.</summary>
    public async Task WaitForCardAsync(TimeSpan limit)
    {
        var clock = Stopwatch.StartNew();
        await Task.Delay(1500);
        while (clock.Elapsed < limit)
        {
            try { if (wlan.List().Count > 0) return; }
            catch (WlanException) { }
            await Task.Delay(500);
        }
        throw new InvalidOperationException("Wi-Fi kartı geri gelmedi.");
    }

    public AccessPoint? Refresh(string bssid) => wlan.List().FirstOrDefault(a => a.Bssid == bssid);

    public async Task<IReadOnlyList<AccessPoint>> ScanAsync()
    {
        wlan.RequestScan();
        await Task.Delay(4000); // Windows finishes a scan within 4 seconds
        return await Task.Run(wlan.List);
    }

    public async Task<bool> ConnectAsync(string profile, string? bssid, CancellationToken ct)
    {
        Link? Now()
        {
            try { return wlan.Current(); }
            catch (WlanException e) when (!e.LocationDenied) { return null; } // happens while the card switches
        }
        bool There() => Now() is { } l && (bssid is null ? l.Profile == profile : l.Bssid == bssid);
        ct.ThrowIfCancellationRequested();
        if (There()) return true;
        wlan.Connect(profile, bssid);
        var clock = Stopwatch.StartNew();
        var again = false;
        while (clock.Elapsed < TimeSpan.FromSeconds(14))
        {
            await Task.Delay(250, ct);
            if (There()) return true;
            // Settled on the other radio of the same network, twice: Windows has made up its mind.
            if (again && clock.Elapsed > TimeSpan.FromSeconds(11) && Now() != null) return false;
            if (again || clock.Elapsed < TimeSpan.FromSeconds(6)) continue;
            // Windows sometimes calls a network it has just listed "not available". A fresh scan can bring it back.
            again = true;
            wlan.RequestScan();
            await Task.Delay(2000, ct);
            wlan.Connect(profile, bssid);
        }
        return false;
    }

    public async Task<Route?> WaitForRouteAsync(TimeSpan limit, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < limit)
        {
            // The old address can linger for a moment after a switch, so an answer is required too.
            if (FindRoute() is { } route)
            {
                var ping = new WindowsPinger(route);
                var answers = await Task.WhenAll(ping.PingAsync(route.Gateway, 1000), ping.PingAsync(Meter.InternetTarget, 1000));
                if (answers.Any(a => a != null)) return route;
            }
            await Task.Delay(300, ct);
        }
        return FindRoute(); // joined but silent: let the measurement show it as lost packets
    }

    private Route? FindRoute()
    {
        var card = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => Guid.TryParse(n.Id, out var id) && id == wlan.Card);
        if (card is null) return null;
        var ip = card.GetIPProperties();
        var local = ip.UnicastAddresses.Select(a => a.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.ToString().StartsWith("169.254."));
        var gateway = ip.GatewayAddresses.Select(a => a.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
        return local is null || gateway is null ? null : new Route(local, gateway);
    }
}

/// <summary>Ping sent from the Wi-Fi address. .NET's own Ping cannot choose the card, so a cable or VPN would distort it.</summary>
public sealed partial class WindowsPinger(Route route) : IPinger
{
    public Task<int?> PingAsync(IPAddress target, int timeoutMs) => Task.Run(() =>
        Send(target, timeoutMs, 128) is { Status: 0 } r ? r.Ms : (int?)null);

    /// <summary>The address that answers after this many steps on the way to the target.</summary>
    public Task<IPAddress?> HopAsync(IPAddress target, byte steps, int timeoutMs) => Task.Run(() =>
        Send(target, timeoutMs, steps) is { Status: 0 or 11013 } r ? r.From : null);

    private (int Status, int Ms, IPAddress From)? Send(IPAddress target, int timeoutMs, byte ttl)
    {
        const int dataSize = 32, replySize = 40 + dataSize + 8 + 64, optionSize = 16;
        var handle = IcmpCreateFile();
        if (handle == -1) return null;
        var buffer = Marshal.AllocHGlobal(dataSize + replySize + optionSize);
        try
        {
            Marshal.Copy(new byte[dataSize], 0, buffer, dataSize);
            var reply = buffer + dataSize;
            var options = reply + replySize; // IP_OPTION_INFORMATION, only the TTL is set
            Marshal.Copy(new byte[optionSize], 0, options, optionSize);
            Marshal.WriteByte(options, ttl);
            var n = IcmpSendEcho2Ex(handle, 0, 0, 0, Raw(route.Local), Raw(target), buffer, dataSize, options, reply, replySize, timeoutMs);
            return n > 0 ? (Marshal.ReadInt32(reply, 4), Marshal.ReadInt32(reply, 8), new IPAddress((uint)Marshal.ReadInt32(reply))) : null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            IcmpCloseHandle(handle);
        }
    }

    private static uint Raw(IPAddress a) => BitConverter.ToUInt32(a.GetAddressBytes());

    [LibraryImport("iphlpapi.dll")] private static partial nint IcmpCreateFile();
    [LibraryImport("iphlpapi.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IcmpCloseHandle(nint handle);
    [LibraryImport("iphlpapi.dll")]
    private static partial int IcmpSendEcho2Ex(nint handle, nint evt, nint apc, nint ctx, uint source, uint target,
        nint data, short dataSize, nint options, nint reply, int replySize, int timeout);
}

public static class WifiHttp
{
    private static readonly Dictionary<string, IPAddress[]> Known = [];

    /// <summary>A client whose connections leave through the Wi-Fi card.</summary>
    public static HttpClient Create(Route route)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = async (context, ct) =>
            {
                var addresses = await ResolveAsync(context.DnsEndPoint.Host, ct);
                // Dual mode with mapped addresses, as .NET itself does. On my Windows build an IPv4-only socket
                // connects but then fails with WSAEFAULT when HttpClient asks who is on the other end.
                // A small send buffer keeps the upload counter honest: bytes count when they really leave.
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true, SendBufferSize = 65536 };
                try
                {
                    socket.Bind(new IPEndPoint(route.Local.MapToIPv6(), 0));
                    await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };
        var client = new HttpClient(handler);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("WifiOptimizer/0.1");
        return client;
    }

    private static async Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
    {
        lock (Known) if (Known.TryGetValue(host, out var cached)) return cached;
        var found = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct);
        lock (Known) return Known[host] = [.. found.Select(a => a.MapToIPv6())];
    }
}
