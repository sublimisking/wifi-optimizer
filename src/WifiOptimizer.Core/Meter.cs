using System.Diagnostics;
using System.Net;

namespace WifiOptimizer.Core;

public interface IPinger
{
    /// <summary>Round trip in ms, or null when lost.</summary>
    Task<int?> PingAsync(IPAddress target, int timeoutMs);
    /// <summary>Who answers after this many steps on the way to the target.</summary>
    Task<IPAddress?> HopAsync(IPAddress target, byte steps, int timeoutMs);
}

public sealed record Route(IPAddress Local, IPAddress Gateway);

public interface ILinkInfo
{
    /// <summary>Waits until the Wi-Fi card has an address and a gateway on the network it just joined.</summary>
    Task<Route?> WaitForRouteAsync(TimeSpan limit, CancellationToken ct);
    Link? Current();
    /// <summary>Everything the Wi-Fi card has received so far, for all programs.</summary>
    long ReceivedBytes();
    AccessPoint? Refresh(string bssid);
}

/// <summary>Measures the network the computer is on right now. Takes about 20 seconds.</summary>
public sealed class Meter(ILinkInfo link, Func<Route, IPinger> pinger, Func<Route, HttpClient> http) : IMeter
{
    public static readonly IPAddress InternetTarget = IPAddress.Parse("1.1.1.1");
    public Uri DownUrl { get; init; } = new("https://speed.cloudflare.com/__down?bytes=25000000");
    public Uri UpUrl { get; init; } = new("https://speed.cloudflare.com/__up");
    public TimeSpan PingTime { get; init; } = TimeSpan.FromSeconds(7);
    public TimeSpan DownTime { get; init; } = TimeSpan.FromSeconds(8);
    public TimeSpan UpTime { get; init; } = TimeSpan.FromSeconds(4);

    public async Task<Measurement> MeasureAsync(AccessPoint ap, IProgress<string> step, CancellationToken ct)
    {
        step.Report($"{ap.Name}: bağlantının oturması bekleniyor");
        var route = await link.WaitForRouteAsync(TimeSpan.FromSeconds(15), ct)
            ?? throw new InvalidOperationException("Ağ adres vermedi.");
        var ping = pinger(route);

        step.Report($"{ap.Name}: ping ölçülüyor");
        var modem = await FindModemAsync(ping, route.Gateway);
        var quiet = link.ReceivedBytes();
        var internet = SampleAsync(ping, InternetTarget, PingTime, ct);
        var gateway = SampleAsync(ping, modem, PingTime, ct);
        var repeater = modem.Equals(route.Gateway)
            ? Task.FromResult<IReadOnlyList<int?>>([]) : SampleAsync(ping, route.Gateway, PingTime, ct);
        await Task.WhenAll(internet, gateway, repeater);
        var background = Math.Max(0, link.ReceivedBytes() - quiet) * 8 / 1e6 / PingTime.TotalSeconds;

        using var client = http(route);
        await WarmUpAsync(client, ct);
        step.Report($"{ap.Name}: indirme ölçülüyor");
        var loaded = SampleAsync(ping, InternetTarget, DownTime, ct);
        var down = await SpeedTest.DownloadAsync(client, DownUrl, DownTime, 4, ct);
        var loadedStats = PingStats.From(await loaded);

        step.Report($"{ap.Name}: yükleme ölçülüyor");
        var up = await SpeedTest.UploadAsync(client, UpUrl, UpTime, 3, ct);

        var now = link.Current();
        // Windows may roam by itself. Numbers from another radio must not be filed under this one.
        if (now?.Bssid != ap.Bssid) throw new InvalidOperationException("Ölçüm sırasında bağlantı koptu.");
        var fresh = link.Refresh(ap.Bssid) ?? ap;
        return new Measurement
        {
            Bssid = ap.Bssid, Name = ap.Name, At = DateTime.Now,
            Internet = PingStats.From(await internet), Gateway = PingStats.From(await gateway),
            LoadedPing = loadedStats is { Answered: true } ? loadedStats.Median : null, Down = down, Up = up,
            Repeater = PingStats.From(await repeater), BackgroundMbps = background,
            Signal = fresh.Signal, Rssi = fresh.Rssi, LinkDown = now.LinkDown, LinkUp = now.LinkUp,
        };
    }

    /// <summary>
    /// A repeater can run its own network and call itself the gateway. Pinging it says nothing about the way to
    /// the real modem, so follow the path while the addresses still look like a home.
    /// Only 192.168.x.x counts: providers use the other private ranges inside their own networks.
    /// </summary>
    public static async Task<IPAddress> FindModemAsync(IPinger ping, IPAddress gateway)
    {
        var modem = gateway;
        for (byte step = 2; step <= 4; step++)
        {
            var hop = await ping.HopAsync(InternetTarget, step, 1000) ?? await ping.HopAsync(InternetTarget, step, 1000);
            if (hop is null) continue; // a busy line loses these too, the next step may still answer
            if (!IsHome(hop)) break;
            modem = hop;
        }
        return modem;
    }

    private static bool IsHome(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return b.Length == 4 && b[0] == 192 && b[1] == 168;
    }

    /// <summary>Name lookup would otherwise eat into the measured seconds.</summary>
    private async Task WarmUpAsync(HttpClient client, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(6));
        try { using var _ = await client.GetAsync(DownUrl, HttpCompletionOption.ResponseHeadersRead, limit.Token); }
        catch (Exception) when (!ct.IsCancellationRequested) { } // the real test will show the problem
    }

    /// <summary>One ping every 120 ms without waiting for the previous one, so slow lines get as many samples as fast ones.</summary>
    public static async Task<IReadOnlyList<int?>> SampleAsync(IPinger pinger, IPAddress target, TimeSpan time, CancellationToken ct)
    {
        var running = new List<Task<int?>>();
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < time)
        {
            running.Add(pinger.PingAsync(target, 1000));
            await Task.Delay(120, ct);
        }
        return await Task.WhenAll(running);
    }
}
