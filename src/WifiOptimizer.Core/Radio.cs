namespace WifiOptimizer.Core;

/// <summary>Facts read from the beacon, plus the estimate shown before a network is really measured.</summary>
public static class Radio
{
    public static (string Band, int Channel) BandAndChannel(int mhz) => mhz switch
    {
        5935 => ("6 GHz", 2),
        >= 5925 => ("6 GHz", (mhz - 5950) / 5),
        >= 4900 => ("5 GHz", (mhz - 5000) / 5),
        2484 => ("2,4 GHz", 14),
        >= 2400 => ("2,4 GHz", (mhz - 2407) / 5),
        _ => ("", 0),
    };

    /// <summary>Anyone nearby can name a network anything. Line breaks and text direction tricks do not reach the screen.</summary>
    public static string DisplayName(string raw) => string.Concat(raw.Select(c =>
        char.IsControl(c) || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format
            or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator ? '\uFFFD' : c));

    public static string Generation(int phy) => phy switch
    {
        7 => "Wi-Fi 4",
        8 => "Wi-Fi 5",
        10 => "Wi-Fi 6",
        11 => "Wi-Fi 7",
        _ => "Eski Wi-Fi",
    };

    /// <summary>Connected devices and channel use from the BSS Load element (id 11). Many repeaters do not send it.</summary>
    public static (int? Stations, int? ChannelUse) BssLoad(ReadOnlySpan<byte> ies)
    {
        while (ies.Length >= 2)
        {
            int id = ies[0], length = ies[1];
            if (ies.Length < 2 + length) break;
            var body = ies.Slice(2, length);
            if (id == 11 && length >= 3) return (body[0] | body[1] << 8, body[2] * 100 / 255);
            ies = ies[(2 + length)..];
        }
        return (null, null);
    }

    /// <summary>
    /// 1-100 from signal, band, Wi-Fi generation and crowding. Same weights as my GSB Pulse scan.
    /// It is only a guess: it cannot see how well a repeater reaches the modem.
    /// </summary>
    public static int Estimate(AccessPoint ap)
    {
        var score = ap.Signal * 0.72;
        if (ap.FreqMhz >= 4900) score += ap.Signal >= 45 ? 22 : 8;
        score += ap.Phy switch { >= 10 => 9, 8 => 6, 7 => 3, _ => 0 };
        if (ap.Stations is { } stations)
        {
            if (stations <= 3) score += 8;
            else if (stations >= 12) score -= Math.Min(22, (stations - 8) * 1.6);
        }
        if (ap.ChannelUse is { } use)
        {
            if (use <= 15) score += 6;
            else if (use >= 45) score -= Math.Min(24, (use - 30) * 0.5);
        }
        return (int)Math.Clamp(Math.Round(score), 1, 100);
    }

    /// <summary>Other networks whose channel overlaps this one. 2.4 GHz channels overlap up to 4 apart.</summary>
    public static int Overlapping(AccessPoint ap, IEnumerable<AccessPoint> all) =>
        all.Count(o => o.Bssid != ap.Bssid && o.Band == ap.Band && Math.Abs(o.Channel - ap.Channel) <= (ap.FreqMhz < 4900 ? 4 : 0));

    /// <summary>The calmest of 1, 6 and 11, weighing every network by how strongly it is heard.</summary>
    public static int CalmestChannel(IEnumerable<AccessPoint> all)
    {
        var list = all.Where(a => a.FreqMhz is >= 2400 and < 2500).ToList();
        return new[] { 1, 6, 11 }.MinBy(c => list.Where(a => Math.Abs(a.Channel - c) <= 4).Sum(a => a.Signal));
    }
}
