namespace WifiOptimizer.Core;

public sealed record Link(string Profile, string Ssid, string Bssid, int Signal, double LinkDown, double LinkUp);

public interface IWifi
{
    /// <summary>null when not connected. Throws when Windows cannot tell.</summary>
    Link? Current();
    /// <summary>bssid null means "any radio of this profile". False when it did not connect in time.</summary>
    Task<bool> ConnectAsync(string profile, string? bssid, CancellationToken ct);
}

public interface IMeter
{
    Task<Measurement> MeasureAsync(AccessPoint ap, IProgress<string> step, CancellationToken ct);
}

/// <summary>One Wi-Fi card setting worth trying. Old is what to go back to.</summary>
public sealed record Tweak(string Keyword, string Old, string New, string Label);

public interface ITuner
{
    Guid Card { get; }
    IReadOnlyList<Tweak> Options(AccessPoint ap);
    /// <summary>Asks for the right to change settings. False when the user said no.</summary>
    Task<bool> StartAsync(CancellationToken ct);
    /// <summary>Changes one setting and waits until the card is back. Throws when it could not.</summary>
    Task ApplyAsync(string keyword, string value);
}

/// <summary>Original settings per card. Both throw rather than pretend.</summary>
public interface IUndoStore
{
    Dictionary<Guid, Dictionary<string, string>> Load();
    void Save(Dictionary<Guid, Dictionary<string, string>> originals);
}

public sealed record Trial(string Label, Verdict Before, Verdict? After, bool Kept, string Note);

public enum Outcome { Finished, Stopped, NothingMeasured, Failed }

/// <summary>What is true after the session ended, checked and not assumed.</summary>
public sealed record SessionResult(
    Outcome Outcome, Measurement? Best, IReadOnlyList<Trial> Trials, string Note,
    Link? Origin, Link? Now, int Pending, string? Error)
{
    /// <summary>Same saved profile. Another radio of it is fine, a lookalike name is not.</summary>
    public bool OnOrigin => Origin?.Profile == Now?.Profile;
}

public sealed record UndoResult(bool Refused, int Restored, int Pending, bool SaveFailed, Link? Origin, Link? Now, string? Error)
{
    public bool OnOrigin => Origin?.Profile == Now?.Profile;
}

/// <summary>
/// The only owner of "where did we start and what did we change". Either everything finishes, or every
/// change goes back and the computer returns to the network it was on. There is one commit point, at the
/// end of <see cref="RunAsync"/>.
/// </summary>
public sealed class NetworkSession(IWifi wifi, IMeter meter, ITuner tuner, IUndoStore store)
{
    public event Action<AccessPoint, int, int>? Started;
    public event Action<Measurement>? Measured;

    // Settings changed and not yet put back, oldest first.
    private readonly List<Tweak> _changed = [];
    private HashSet<string> _olderRecords = [];
    private bool _recorded;

    public async Task<SessionResult> RunAsync(
        IReadOnlyList<AccessPoint> candidates, Usage usage, bool optimize, IProgress<string> step, CancellationToken ct)
    {
        Link? origin;
        try { origin = wifi.Current(); }
        catch (Exception e)
        {
            // Without a known start there is no way back, so nothing is touched.
            return new SessionResult(Outcome.Failed, null, [], "", null, null, 0, e.Message);
        }

        var trials = new List<Trial>();
        var note = "";
        try
        {
            var results = await MeasureAllAsync(candidates, origin, usage, step, ct);
            var best = Scoring.Best(usage, results);
            if (best is null) return await RollBackAsync(Outcome.NothingMeasured, null);

            step.Report($"En iyisine bağlanılıyor: {best.Name}");
            var ap = candidates.First(a => a.Bssid == best.Bssid);
            if (!await ConnectAsync(ap, ct)) throw new InvalidOperationException($"En iyisi {best.Name}, ama bağlanılamadı.");
            if (optimize) (best, note) = await TuneAsync(ap, best, usage, trials, step, ct);

            // The commit point. Up to here "stop" takes everything back, after it the result stands.
            ct.ThrowIfCancellationRequested();
            var now = Now();
            if (now is null || !ap.Profiles.Contains(now.Profile)) throw new InvalidOperationException($"{best.Name} bağlantısı koptu.");
            if (optimize) note = Join(note, Settle());
            return new SessionResult(Outcome.Finished, best, trials, note, origin, now, 0, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return await RollBackAsync(Outcome.Stopped, null);
        }
        catch (Exception e)
        {
            return await RollBackAsync(Outcome.Failed, e.Message);
        }

        async Task<SessionResult> RollBackAsync(Outcome outcome, string? error)
        {
            foreach (var tweak in _changed.AsEnumerable().Reverse().ToList())
            {
                step.Report($"Eski ayara dönülüyor: {tweak.Label}");
                try
                {
                    await tuner.ApplyAsync(tweak.Keyword, tweak.Old);
                    _changed.Remove(tweak);
                }
                catch (Exception) { } // counted as pending, and the others still get their turn
            }
            var pending = _changed.Count;
            var saved = Settle();
            if (origin != null) await ReturnAsync(origin, step);
            return new SessionResult(outcome, null, [], Join(note, saved), origin, Now(), pending, error);
        }
    }

    /// <summary>Puts back the original settings of the current card. Records of other cards are left alone.</summary>
    public async Task<UndoResult> UndoAsync(IProgress<string> step)
    {
        Link? origin = null;
        int restored = 0, pending = 0;
        bool tried = false, saveFailed = false;
        string? error = null;
        Dictionary<Guid, Dictionary<string, string>>? remaining = null;
        try
        {
            origin = wifi.Current();
            var all = remaining = store.Load();
            if (!all.TryGetValue(tuner.Card, out var originals)) return Result(false);
            pending = originals.Count;
            if (!await tuner.StartAsync(CancellationToken.None)) return Result(true);
            foreach (var (keyword, value) in originals.ToList())
            {
                tried = true;
                step.Report($"Eski ayara dönülüyor ({restored + 1})");
                try { await tuner.ApplyAsync(keyword, value); }
                catch (Exception e)
                {
                    error = e.Message;
                    continue;
                }
                restored++;
                pending--;
                originals.Remove(keyword);
                if (originals.Count == 0) all.Remove(tuner.Card);
                try
                {
                    store.Save(all);
                    saveFailed = false;
                }
                catch (Exception) { saveFailed = true; }
            }
        }
        catch (Exception e)
        {
            error = e.Message;
        }
        if (saveFailed && remaining != null)
        {
            // A stale record would later overwrite a choice made in Windows, so try once more.
            try
            {
                store.Save(remaining);
                saveFailed = false;
            }
            catch (Exception) { }
        }
        if (tried && origin != null) await ReturnAsync(origin, step);
        return Result(false);

        UndoResult Result(bool refused) => new(refused, restored, pending, saveFailed, origin, Now(), error);
    }

    // -- Measuring ------------------------------------------------------------------

    private async Task<IReadOnlyCollection<Measurement>> MeasureAllAsync(
        IReadOnlyList<AccessPoint> candidates, Link? origin, Usage usage, IProgress<string> step, CancellationToken ct)
    {
        // Start with the current network: it saves one switch.
        var order = candidates.OrderByDescending(a => a.Bssid == origin?.Bssid).ToList();
        var results = new Dictionary<string, Measurement>();
        for (var i = 0; i < order.Count; i++)
        {
            Started?.Invoke(order[i], i + 1, order.Count);
            Keep(await VisitAsync(order[i], step, ct));
        }
        foreach (var first in TooClose(usage, results.Values))
        {
            var ap = order.First(a => a.Bssid == first.Bssid);
            step.Report($"İlk iki ağ çok yakın, bir daha ölçülüyor: {ap.Name}");
            Keep(Measurement.Merge(first, await VisitAsync(ap, step, ct)));
        }
        return results.Values;

        void Keep(Measurement m)
        {
            results[m.Bssid] = m;
            Measured?.Invoke(m);
        }
    }

    private async Task<Measurement> VisitAsync(AccessPoint ap, IProgress<string> step, CancellationToken ct)
    {
        try
        {
            step.Report($"{ap.Name} ağına bağlanılıyor");
            if (!await ConnectAsync(ap, ct))
                return Failed(Now()?.Ssid == ap.Ssid
                    ? "Windows aynı ağın öteki yayınını seçti, bu yayın ayrıca ölçülemedi. Bu bir arıza değil."
                    : "Bu ağa bağlanılamadı. Sinyal çok zayıf ya da kayıtlı şifre eski olabilir.");
            return await meter.MeasureAsync(ap, step, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            return Failed($"Ölçüm yarıda kaldı: {e.Message}");
        }

        Measurement Failed(string why) =>
            new() { Bssid = ap.Bssid, Name = ap.Name, At = DateTime.Now, Signal = ap.Signal, Rssi = ap.Rssi, Error = why };
    }

    /// <summary>The first two when they are within 10 percent, otherwise nothing. Two bad ones are not worth the wait.</summary>
    public static IReadOnlyList<Measurement> TooClose(Usage usage, IEnumerable<Measurement> all)
    {
        var top = all.Select(m => (m, v: Scoring.For(usage, m))).Where(x => x.v.Grade is Grade.Good or Grade.Fair)
            .OrderByDescending(x => x.v.Score).Take(2).ToList();
        return top.Count == 2 && top[0].v.Score - top[1].v.Score < top[0].v.Score * 0.1 ? [top[0].m, top[1].m] : [];
    }

    // -- Card settings ----------------------------------------------------------------

    /// <summary>
    /// Tries settings one at a time and keeps only what helps twice in a row, because Wi-Fi changes from
    /// minute to minute and one lucky run proves nothing.
    /// </summary>
    private async Task<(Measurement Best, string Note)> TuneAsync(
        AccessPoint ap, Measurement baseline, Usage usage, List<Trial> trials, IProgress<string> step, CancellationToken ct)
    {
        if (baseline.Busy) return (baseline, "Arka planda indirme varken kart ayarı denenmedi. Sonucu ayırt edilemezdi.");
        var options = tuner.Options(ap);
        if (options.Count == 0) return (baseline, "Denenecek bir şey kalmadı, kartın bilinen ayarları zaten iyi durumda.");
        try
        {
            step.Report("Windows izin isteyecek. İşe yaramayan ayar geri alınır");
            if (!await tuner.StartAsync(ct)) return (baseline, "Yönetici izni verilmedi, kart ayarlarına dokunulmadı.");
            // On disk before the first change, so there is a way back even after a crash.
            var all = store.Load();
            var mine = all.TryGetValue(tuner.Card, out var known) ? known : all[tuner.Card] = [];
            _olderRecords = [.. mine.Keys];
            foreach (var o in options) mine.TryAdd(o.Keyword, o.Old);
            store.Save(all);
            _recorded = true;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            return (baseline, $"Kart ayarlarına dokunulmadı: {e.Message}");
        }

        foreach (var tweak in options)
        {
            ct.ThrowIfCancellationRequested();
            var before = Scoring.For(usage, baseline);
            step.Report($"Deneniyor: {tweak.Label}");
            _changed.Add(tweak); // first, because a failed change may still have happened
            var note = "";
            Measurement? result = null;
            var kept = false;
            try
            {
                await tuner.ApplyAsync(tweak.Keyword, tweak.New);
                result = await VisitAsync(ap, step, ct);
                if (Better(usage, baseline, result))
                {
                    step.Report($"İyileşme var, emin olmak için bir daha ölçülüyor: {tweak.Label}");
                    var again = await VisitAsync(ap, step, ct);
                    kept = Better(usage, baseline, again);
                    if (kept) result = Measurement.Merge(result, again);
                    else note = "İkinci ölçümde aynı sonucu vermedi.";
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                note = e.Message;
            }
            ct.ThrowIfCancellationRequested();
            trials.Add(new Trial(tweak.Label, before, result is null ? null : Scoring.For(usage, result), kept, note));
            if (kept)
            {
                baseline = result!; // reported with the result, not now: it is only true if the session finishes
                continue;
            }
            // Not caught here on purpose: when this fails the whole session goes back.
            step.Report($"Eski ayara dönülüyor: {tweak.Label}");
            await tuner.ApplyAsync(tweak.Keyword, tweak.Old);
            _changed.Remove(tweak);
            if (!await ConnectAsync(ap, ct)) throw new InvalidOperationException("Ayar geri alındıktan sonra ağa bağlanılamadı.");
        }
        return (baseline, "");
    }

    /// <summary>Drops the records of settings that are back to normal. Says so when the file could not be updated.</summary>
    private string Settle()
    {
        if (!_recorded) return "";
        try
        {
            var all = store.Load();
            if (!all.TryGetValue(tuner.Card, out var mine)) return "";
            foreach (var keyword in mine.Keys.Except(_olderRecords).Except(_changed.Select(t => t.Keyword)).ToList())
                mine.Remove(keyword);
            if (mine.Count == 0) all.Remove(tuner.Card);
            store.Save(all);
            return "";
        }
        catch (Exception e)
        {
            return $"Geri alma kaydı güncellenemedi: {e.Message}";
        }
    }

    /// <summary>At least 10 percent and 5 points better, without giving up much download speed for it.</summary>
    public static bool Better(Usage usage, Measurement old, Measurement now)
    {
        if (now.Busy || old.Busy) return false; // a download on this computer hides what the setting did
        var a = Scoring.For(usage, old);
        var b = Scoring.For(usage, now);
        if (a.Grade == Grade.Unknown || b.Grade == Grade.Unknown) return false;
        if (old.Down is { } d && (now.Down?.Average ?? 0) < d.Average * 0.7) return false;
        return b.Score >= a.Score + Math.Max(5, a.Score * 0.1);
    }

    // -- Connecting ---------------------------------------------------------------------

    private Link? Now()
    {
        try { return wifi.Current(); }
        catch (Exception) { return null; }
    }

    private async Task<bool> ConnectAsync(AccessPoint ap, CancellationToken ct)
    {
        // The same network can be saved twice, once with an old password. Try each.
        foreach (var profile in ap.Profiles)
            if (await wifi.ConnectAsync(profile, ap.Bssid, ct)) return true;
        return false;
    }

    private async Task ReturnAsync(Link origin, IProgress<string> step)
    {
        if (Now()?.Profile == origin.Profile) return;
        step.Report($"Eski ağa dönülüyor: {origin.Ssid}");
        foreach (var bssid in new[] { origin.Bssid, null, null })
        {
            try
            {
                if (await wifi.ConnectAsync(origin.Profile, bssid, CancellationToken.None) && Now()?.Profile == origin.Profile) return;
            }
            catch (Exception) { await Task.Delay(500); } // the card may be busy for a moment, try the next way
        }
    }

    private static string Join(string a, string b) => a.Length == 0 ? b : b.Length == 0 ? a : a + " " + b;
}
