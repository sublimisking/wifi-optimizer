namespace HangiAg.Core;

/// <summary>One Wi-Fi card setting worth trying. Old is what to go back to.</summary>
public sealed record Tweak(string Keyword, string Old, string New, string Label);

public interface ITuner
{
    /// <summary>Changes one setting and waits until the card is back. Throws when it could not.</summary>
    Task ApplyAsync(string keyword, string value, CancellationToken ct);
}

public sealed record Trial(string Keyword, string Label, Verdict Before, Verdict? After, bool Kept, string Note);

/// <summary>
/// Tries settings one at a time and keeps only what measurably helps. A win has to repeat,
/// because Wi-Fi changes from minute to minute and one lucky run proves nothing.
/// </summary>
public sealed class Optimizer(TestRunner runner, ITuner tuner)
{
    public event Action<Measurement>? Measured;

    public async Task<IReadOnlyList<Trial>> RunAsync(
        AccessPoint ap, IReadOnlyList<Tweak> tweaks, Measurement baseline, Usage usage, IProgress<string> step, CancellationToken ct)
    {
        var trials = new List<Trial>();
        var wins = new Stack<Tweak>();
        try
        {
            foreach (var tweak in tweaks)
            {
                baseline = await TryAsync(tweak, ap, baseline, usage, trials, step, ct);
                if (trials[^1].Kept) wins.Push(tweak);
            }
            return trials;
        }
        catch
        {
            // Stopped halfway: the settings that already won go back too, as the window promises.
            while (wins.TryPop(out var tweak)) await tuner.ApplyAsync(tweak.Keyword, tweak.Old, CancellationToken.None);
            throw;
        }
    }

    private async Task<Measurement> TryAsync(
        Tweak tweak, AccessPoint ap, Measurement baseline, Usage usage, List<Trial> trials, IProgress<string> step, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var before = Scoring.For(usage, baseline);
        var kept = false;
        Measurement? result = null;
        var note = "";
        try
        {
            step.Report($"Deneniyor: {tweak.Label}");
            await tuner.ApplyAsync(tweak.Keyword, tweak.New, ct);
            result = await runner.VisitAsync(ap, step, ct);
            if (Better(usage, baseline, result))
            {
                step.Report($"İyileşme var, emin olmak için bir daha ölçülüyor: {tweak.Label}");
                var again = await runner.VisitAsync(ap, step, ct);
                kept = Better(usage, baseline, again);
                result = again.Error is null ? Measurement.Merge(result, again) : result;
                if (!kept) note = "İkinci ölçümde aynı sonucu vermedi.";
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            note = e.Message;
        }
        finally
        {
            if (!kept) await UndoAsync(tweak, ap, step);
        }
        trials.Add(new Trial(tweak.Keyword, tweak.Label, before, result is null ? null : Scoring.For(usage, result), kept, note));
        if (!kept) return baseline;
        Measured?.Invoke(result!);
        return result!;
    }

    private async Task UndoAsync(Tweak tweak, AccessPoint ap, IProgress<string> step)
    {
        step.Report($"Eski ayara dönülüyor: {tweak.Label}");
        await tuner.ApplyAsync(tweak.Keyword, tweak.Old, CancellationToken.None);
        await runner.ConnectAsync(ap, CancellationToken.None);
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
}
