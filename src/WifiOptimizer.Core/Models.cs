namespace WifiOptimizer.Core;

public enum Usage { Game, Download, Video, General }

public enum Grade { Good, Fair, Bad, Unknown }

/// <summary>One radio of one access point. The 2.4 and 5 GHz radios of the same box are separate entries.</summary>
public sealed record AccessPoint(
    string Ssid, string Bssid, int Signal, int Rssi, int FreqMhz, int Phy,
    int? Stations, int? ChannelUse, IReadOnlyList<string> Profiles)
{
    public string Band => Radio.BandAndChannel(FreqMhz).Band;
    public int Channel => Radio.BandAndChannel(FreqMhz).Channel;
    public string Name => $"{Ssid} {Band}".Trim();
    public bool Saved => Profiles.Count > 0;
}

public sealed record PingStats(double Median, double P95, double LossPct, int Samples)
{
    public double Jitter => P95 - Median;
    /// <summary>False when every packet was lost: then there is no latency to speak of.</summary>
    public bool Answered => LossPct < 100;

    /// <summary>null entries are lost packets. No samples at all gives null.</summary>
    public static PingStats? From(IReadOnlyList<int?> samples)
    {
        if (samples.Count == 0) return null;
        var ok = samples.Where(s => s.HasValue).Select(s => (double)s!.Value).Order().ToList();
        if (ok.Count == 0) return new PingStats(0, 0, 100, samples.Count);
        return new PingStats(
            Percentile(ok, 0.5), Percentile(ok, 0.95),
            100.0 * (samples.Count - ok.Count) / samples.Count, samples.Count);
    }

    private static double Percentile(List<double> sorted, double p)
    {
        var pos = p * (sorted.Count - 1);
        var low = (int)pos;
        var high = Math.Min(low + 1, sorted.Count - 1);
        return sorted[low] + (sorted[high] - sorted[low]) * (pos - low);
    }
}

public sealed record Speed(double Average, double WorstSecond);

public sealed record Measurement
{
    public required string Bssid { get; init; }
    public required string Name { get; init; }
    public DateTime At { get; init; }
    public PingStats? Internet { get; init; }
    /// <summary>Ping to the real modem, also when a repeater sits in between.</summary>
    public PingStats? Gateway { get; init; }
    /// <summary>Ping to a box that runs its own network before the modem: a repeater or a second router. null when there is none.</summary>
    public PingStats? Repeater { get; init; }
    /// <summary>Median ping while the download is running.</summary>
    public double? LoadedPing { get; init; }
    public Speed? Down { get; init; }
    public Speed? Up { get; init; }
    public int Signal { get; init; }
    public int Rssi { get; init; }
    public double LinkDown { get; init; }
    public double LinkUp { get; init; }
    public string? Error { get; init; }
    /// <summary>What this computer was downloading by itself while the line should have been quiet.</summary>
    public double BackgroundMbps { get; init; }

    public const double BusyMbps = 2;
    public bool Busy => BackgroundMbps >= BusyMbps;

    public double? LoadIncrease =>
        LoadedPing is { } loaded && Internet is { Answered: true } idle ? Math.Max(0, loaded - idle.Median) : null;

    /// <summary>Average of two runs of the same network, used when the first two are too close to call.</summary>
    public static Measurement Merge(Measurement a, Measurement b)
    {
        if (a.Error != null) return b;
        if (b.Error != null) return a;
        return b with
        {
            Internet = Avg(a.Internet, b.Internet),
            Gateway = Avg(a.Gateway, b.Gateway),
            Repeater = Avg(a.Repeater, b.Repeater),
            LoadedPing = Avg(a.LoadedPing, b.LoadedPing),
            BackgroundMbps = Math.Max(a.BackgroundMbps, b.BackgroundMbps), // one dirty half spoils the average
            Down = Avg(a.Down, b.Down),
            Up = Avg(a.Up, b.Up),
        };
    }

    private static double? Avg(double? a, double? b) => a is null ? b : b is null ? a : (a + b) / 2;

    private static Speed? Avg(Speed? a, Speed? b) =>
        a is null ? b : b is null ? a
        : new Speed((a.Average + b.Average) / 2, Math.Min(a.WorstSecond, b.WorstSecond));

    private static PingStats? Avg(PingStats? a, PingStats? b) =>
        a is null ? b : b is null ? a
        : !a.Answered ? b with { LossPct = (a.LossPct + b.LossPct) / 2 }
        : !b.Answered ? a with { LossPct = (a.LossPct + b.LossPct) / 2 }
        : new PingStats((a.Median + b.Median) / 2, (a.P95 + b.P95) / 2, (a.LossPct + b.LossPct) / 2, a.Samples + b.Samples);
}
