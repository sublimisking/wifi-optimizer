namespace HangiAg.Core;

public sealed record Link(string Profile, string Ssid, string Bssid, int Signal, double LinkDown, double LinkUp);

public interface IWifi
{
    /// <summary>null when not connected. Throws when Windows cannot tell: without an origin there is no way back.</summary>
    Link? Current();
    /// <summary>bssid null means "any radio of this profile". False when it did not connect in time.</summary>
    Task<bool> ConnectAsync(string profile, string? bssid, CancellationToken ct);
}

public interface IMeter
{
    Task<Measurement> MeasureAsync(AccessPoint ap, IProgress<string> step, CancellationToken ct);
}

public sealed record RunResult(IReadOnlyList<Measurement> All, Measurement? Best, bool Connected);

/// <summary>Visits every network, measures it, ends on the best one. If anything goes wrong it returns to where it started.</summary>
public sealed class TestRunner(IWifi wifi, IMeter meter)
{
    public event Action<AccessPoint, int, int>? Started;
    public event Action<Measurement>? Measured;

    public async Task<RunResult> RunAsync(
        IReadOnlyList<AccessPoint> candidates, Usage usage, IProgress<string> step, CancellationToken ct)
    {
        var origin = wifi.Current();
        var settled = false;
        try
        {
            // Start with the current network: it saves one switch.
            var order = candidates.OrderByDescending(a => a.Bssid == origin?.Bssid).ToList();
            var results = new Dictionary<string, Measurement>();
            for (var i = 0; i < order.Count; i++)
            {
                Started?.Invoke(order[i], i + 1, order.Count);
                results[order[i].Bssid] = await VisitAsync(order[i], step, ct);
                Measured?.Invoke(results[order[i].Bssid]);
            }

            var close = TooClose(usage, results.Values);
            for (var i = 0; i < close.Count; i++)
            {
                var ap = order.First(a => a.Bssid == close[i].Bssid);
                step.Report($"İlk iki ağ çok yakın, bir daha ölçülüyor: {ap.Name}");
                results[ap.Bssid] = Measurement.Merge(close[i], await VisitAsync(ap, step, ct));
                Measured?.Invoke(results[ap.Bssid]);
            }

            var best = Scoring.Best(usage, results.Values);
            if (best != null)
            {
                step.Report($"En iyisine bağlanılıyor: {best.Name}");
                var there = await ConnectAsync(order.First(a => a.Bssid == best.Bssid), ct);
                ct.ThrowIfCancellationRequested(); // stopped at the last moment still means: go back
                settled = there;
            }
            return new RunResult([.. results.Values], best, settled);
        }
        finally
        {
            if (!settled && origin != null) await ReturnAsync(origin, step);
        }
    }

    public async Task<Measurement> VisitAsync(AccessPoint ap, IProgress<string> step, CancellationToken ct)
    {
        try
        {
            step.Report($"{ap.Name} ağına bağlanılıyor");
            if (!await ConnectAsync(ap, ct))
                return Failed(ap, wifi.Current()?.Ssid == ap.Ssid
                    ? "Windows aynı ağın öteki yayınını seçti, bu yayın ayrıca ölçülemedi. Bu bir arıza değil."
                    : "Bu ağa bağlanılamadı. Sinyal çok zayıf ya da kayıtlı şifre eski olabilir.");
            return await meter.MeasureAsync(ap, step, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return Failed(ap, $"Ölçüm yarıda kaldı: {e.Message}");
        }
    }

    private static Measurement Failed(AccessPoint ap, string why) =>
        new() { Bssid = ap.Bssid, Name = ap.Name, At = DateTime.Now, Signal = ap.Signal, Rssi = ap.Rssi, Error = why };

    public async Task<bool> ConnectAsync(AccessPoint ap, CancellationToken ct)
    {
        // The same network can be saved twice, once with an old password. Try each.
        foreach (var profile in ap.Profiles)
            if (await wifi.ConnectAsync(profile, ap.Bssid, ct)) return true;
        return false;
    }

    /// <summary>True only when the computer really is back on that network.</summary>
    public async Task<bool> ReturnAsync(Link origin, IProgress<string> step)
    {
        step.Report($"Eski ağa dönülüyor: {origin.Ssid}");
        foreach (var bssid in new[] { origin.Bssid, null, null })
        {
            try { if (await wifi.ConnectAsync(origin.Profile, bssid, CancellationToken.None)) return true; }
            catch (Exception) { await Task.Delay(500); } // the card may be busy for a moment, try the next way
        }
        return false;
    }

    /// <summary>The first two when they are within 10 percent, otherwise nothing. Two bad ones are not worth the wait.</summary>
    public static IReadOnlyList<Measurement> TooClose(Usage usage, IEnumerable<Measurement> all)
    {
        var top = all.Select(m => (m, v: Scoring.For(usage, m))).Where(x => x.v.Grade is Grade.Good or Grade.Fair)
            .OrderByDescending(x => x.v.Score).Take(2).ToList();
        return top.Count == 2 && top[0].v.Score - top[1].v.Score < top[0].v.Score * 0.1 ? [top[0].m, top[1].m] : [];
    }
}
