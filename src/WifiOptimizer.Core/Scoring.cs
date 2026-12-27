namespace WifiOptimizer.Core;

public sealed record Verdict(int Score, Grade Grade, string Reason)
{
    public static readonly Verdict None = new(0, Grade.Unknown, "Ölçülemedi.");
}

/// <summary>
/// Turns numbers into "good / fair / bad for this job". Every curve gives 70 at the "good" limit and
/// 40 at the "fair" limit, so score and grade can never disagree.
/// </summary>
public static class Scoring
{
    public const int GoodFrom = 70, FairFrom = 40;

    public static Verdict For(Usage usage, Measurement? m)
    {
        if (m is null || m.Error != null) return Verdict.None;
        return usage switch
        {
            Usage.Game => Game(m),
            Usage.Download => Download(m),
            Usage.Video => Video(m),
            _ => General(m),
        };
    }

    public static Measurement? Best(Usage usage, IEnumerable<Measurement> all) =>
        all.Select(m => (m, v: For(usage, m)))
            .Where(x => x.v.Grade != Grade.Unknown)
            .OrderByDescending(x => x.v.Score)
            .ThenByDescending(x => x.m.Down?.Average ?? 0)
            .Select(x => x.m)
            .FirstOrDefault();

    private static Verdict Game(Measurement m)
    {
        if (m.Internet is not { } p) return Verdict.None;
        if (!p.Answered) return new Verdict(0, Grade.Bad, "İnternetten hiç yanıt gelmedi.");
        // The long tails keep "bad" and "hopeless" apart: my first real run had every network at 0.
        // The weakest part decides: a fast but jumpy line is still bad to play on.
        var parts = new[]
        {
            (Score: Curve(p.LossPct, (0, 100), (0.01, 65), (2.5, 40), (6, 15), (50, 0)), Bad: $"Paketlerin %{p.LossPct:0.#} kadarı kayboluyor."),
            (Score: Curve(p.Jitter, (0, 100), (15, 70), (40, 40), (120, 15), (600, 0)), Bad: $"Ping çok oynuyor (dalgalanma {p.Jitter:0} ms)."),
            (Score: Curve(p.Median, (0, 100), (50, 70), (90, 40), (200, 15), (800, 0)), Bad: $"Ping yüksek ({p.Median:0} ms)."),
        };
        var worst = parts.MinBy(x => x.Score);
        return Make(worst.Score, $"Ping düşük ve sabit ({p.Median:0} ms).", worst.Bad);
    }

    private static Verdict Download(Measurement m) => m.Down is not { } d ? Verdict.None
        : Make(Curve(d.Average, (0, 0), (15, 40), (50, 70), (200, 100)),
            $"Hızlı indiriyor ({d.Average:0} Mbit/s).", $"İndirme hızı düşük ({d.Average:0.#} Mbit/s).");

    private static Verdict Video(Measurement m) => m.Down is not { } d ? Verdict.None
        : Make(Curve(d.WorstSecond, (0, 0), (8, 40), (25, 70), (80, 100)),
            $"En kötü anda bile {d.WorstSecond:0} Mbit/s, 4K akar.",
            $"Hız en kötü anda {d.WorstSecond:0.#} Mbit/s'ye düşüyor.");

    private static Verdict General(Measurement m)
    {
        var parts = new[] { Game(m), Download(m), Video(m) };
        if (parts.Any(p => p.Grade == Grade.Unknown)) return Verdict.None;
        var score = parts.Average(p => p.Score);
        var worst = parts.MinBy(p => p.Score)!;
        if (worst.Grade == Grade.Bad) score = Math.Min(score, GoodFrom - 1);
        return Make(score, "Her iş için dengeli.", worst.Reason);
    }

    private static Verdict Make(double raw, string good, string otherwise)
    {
        var score = (int)Math.Floor(raw);
        var grade = GradeOf(score);
        return new Verdict(score, grade, grade == Grade.Good ? good : otherwise);
    }

    public static Grade GradeOf(int score) => score >= GoodFrom ? Grade.Good : score >= FairFrom ? Grade.Fair : Grade.Bad;

    private static double Curve(double x, params (double X, double Y)[] points)
    {
        if (x <= points[0].X) return points[0].Y;
        for (var i = 1; i < points.Length; i++)
        {
            var (x0, y0) = points[i - 1];
            var (x1, y1) = points[i];
            if (x <= x1) return y0 + (y1 - y0) * (x - x0) / (x1 - x0);
        }
        return points[^1].Y;
    }
}
