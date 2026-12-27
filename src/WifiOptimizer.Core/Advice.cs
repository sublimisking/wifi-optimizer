namespace WifiOptimizer.Core;

/// <summary>Says where the problem probably is and what to try. Each line carries the number it rests on.</summary>
public static class Advice
{
    private const int WeakRssi = -70;

    /// <summary>
    /// null when the modem ping cannot be trusted: some modems answer ping late, and then the modem
    /// looks slower than the internet behind it.
    /// </summary>
    public static bool? LocalPathBad(Measurement m)
    {
        if (m.Gateway is not { } g || m.Internet is not { } i) return null;
        if (!g.Answered || !i.Answered || g.Median > i.Median + 5) return null;
        return g.Median > 30 || g.Jitter > 25 || g.LossPct > 2;
    }

    /// <summary>The computer reaches the repeater quickly, so its own Wi-Fi is fine and the slow part comes after.</summary>
    private static bool RepeaterLegGood(Measurement m) => m.Repeater is { Answered: true, Median: < 30, LossPct: < 2 };

    public static IReadOnlyList<string> ForNetwork(AccessPoint ap, Measurement m, IReadOnlyList<AccessPoint> all)
    {
        if (m.Error != null) return [m.Error];
        if (m.Busy)
            return [$"Bu bilgisayar ölçüm sırasında arkada {m.BackgroundMbps:0} Mbit/s indiriyordu. Sonuç ağın gerçek halini göstermez: indirmeyi durdurup yeniden ölç."];
        var tips = new List<string>();
        var weak = m.Rssi != 0 ? m.Rssi < WeakRssi : m.Signal < 55;
        var local = LocalPathBad(m);

        if (weak)
            tips.Add($"Sinyal zayıf ({m.Rssi} dBm). Bu cihaz bilgisayara uzak kalıyor: yaklaştır ya da daha güçlü çeken bir ağ seç.");
        else if (local == true)
            tips.Add($"Sinyal iyi ama modeme giden yol kötü ({m.Gateway!.Median:0} ms, dalgalanma {m.Gateway.Jitter:0} ms). "
                + (RepeaterLegGood(m) ? $"Aradaki cihaza (güçlendirici ya da ikinci modem) kadar sorun yok ({m.Repeater!.Median:0} ms), gecikme onunla asıl modem arasında"
                    : "Bu bir güçlendiriciyse modemi zayıf alıyor olabilir")
                + ". Kablosuz bağlıysa modeme yaklaştır, mümkünse kabloyla bağla.");

        if (m.Internet is { Answered: false })
            tips.Add("Bu ağdan internete hiç yanıt gelmedi. Modemin ya da güçlendiricinin internet bağlantısına bak.");

        if (local == false && (m.Internet!.Median > 90 || m.Internet.Jitter > 40 || m.Internet.LossPct > 2))
            tips.Add($"Evin içi iyi ({m.Gateway!.Median:0} ms) ama internet yavaş yanıt veriyor. Sorun hatta ya da o an hattı dolduran bir cihazda olabilir.");

        if (m.LoadIncrease > 60)
            tips.Add($"İndirme sırasında ping {m.LoadIncrease:0} ms artıyor. Biri indirme yaparken oyun takılır: modemde bu bilgisayara öncelik ver.");

        if (ap.FreqMhz is >= 2400 and < 2500)
        {
            var fast = all.Where(a => a.Ssid == ap.Ssid && a.FreqMhz >= 4900 && a.Signal >= 45).MaxBy(a => a.Signal);
            if (fast != null)
                tips.Add($"Aynı ağın {fast.Band} yayını da çekiyor (sinyal %{fast.Signal}). Genelde daha hızlı ve sakindir.");

            var overlap = Radio.Overlapping(ap, all);
            var calm = Radio.CalmestChannel(all);
            if ((ap.ChannelUse >= 45 || overlap >= 3) && calm != ap.Channel)
                tips.Add($"Kanal {ap.Channel} kalabalık ({overlap} ağ daha çakışıyor). Modem ayarında 2,4 GHz için kanal {calm} denenebilir.");
        }

        if (tips.Count == 0) tips.Add("Belirgin bir sorun görünmüyor.");
        return tips;
    }

    public static IReadOnlyList<string> ForHome(IReadOnlyCollection<Measurement> all)
    {
        var ok = all.Where(m => m is { Error: null, Busy: false }).ToList();
        var tips = new List<string>();
        if (ok.Count == 0) return tips;
        if (ok.Count > 1 && ok.All(m => LocalPathBad(m) == true))
            tips.Add(ok.Any(RepeaterLegGood)
                ? "Bütün ağlarda modeme giden yol kötü, ama bilgisayarın aradaki cihaza bağlantısı iyi. Yani bilgisayar sağlam, gecikme aradaki cihazla modem arasında. Orası kablosuzsa cihazı modeme yaklaştır ya da kabloyla bağla. Kabloluysa hattı o an dolduran bir cihaz olabilir."
                : "Ölçülen bütün ağlarda modeme giden yol kötü. Sorun bilgisayarın Wi-Fi kartında da olabilir: sürücüsünü güncelle, bilgisayarın yerini değiştirip tekrar ölç.");
        if (ok.All(m => Scoring.For(Usage.Game, m).Grade == Grade.Bad))
            tips.Add("Hiçbir ağ oyun için uygun değil. En kesin çözüm bilgisayara kablo çekmek; olmuyorsa güçlendiricileri kabloyla ya da bir mesh sistemiyle bağlamak.");
        return tips;
    }
}
