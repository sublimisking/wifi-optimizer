using WifiOptimizer.Core;

namespace WifiOptimizer.Tests;

public static class Make
{
    public static AccessPoint Ap(string ssid = "Ev", string bssid = "aa", int signal = 80, int mhz = 5180, int? stations = null,
        int? use = null, int rssi = -50, params string[] profiles) =>
        new(ssid, bssid, signal, rssi, mhz, 8, stations, use, profiles.Length == 0 ? [ssid] : profiles);

    public static Measurement M(string id = "aa", double ping = 20, double jitter = 5, double loss = 0, double down = 100,
        double worst = 60, double? modem = 5, double modemJitter = 3, double? loaded = null, int rssi = -50) => new()
        {
            Bssid = id, Name = id, Internet = new PingStats(ping, ping + jitter, loss, 60),
            Gateway = modem is { } g ? new PingStats(g, g + modemJitter, 0, 60) : null,
            Down = new Speed(down, worst), Up = new Speed(20, 10), LoadedPing = loaded, Rssi = rssi, Signal = 80,
        };
}

public class ScoringTests
{
    [Theory]
    [InlineData(49, 5, 0, Grade.Good)]
    [InlineData(51, 5, 0, Grade.Fair)]
    [InlineData(95, 5, 0, Grade.Bad)]
    [InlineData(20, 16, 0, Grade.Fair)]
    [InlineData(20, 45, 0, Grade.Bad)]
    [InlineData(20, 5, 1.7, Grade.Fair)]
    [InlineData(20, 5, 3, Grade.Bad)]
    public void Game_grade_follows_the_limits(double ping, double jitter, double loss, Grade expected) =>
        Assert.Equal(expected, Scoring.For(Usage.Game, Make.M(ping: ping, jitter: jitter, loss: loss)).Grade);

    [Fact]
    public void Game_ignores_download_speed() =>
        Assert.Equal(Scoring.For(Usage.Game, Make.M(down: 3)).Score, Scoring.For(Usage.Game, Make.M(down: 300)).Score);

    [Theory]
    [InlineData(50, Grade.Good)]
    [InlineData(15, Grade.Fair)]
    [InlineData(14, Grade.Bad)]
    public void Download_grade(double down, Grade expected) =>
        Assert.Equal(expected, Scoring.For(Usage.Download, Make.M(down: down)).Grade);

    [Fact]
    public void Video_looks_at_the_worst_second_not_the_average() =>
        Assert.Equal(Grade.Bad, Scoring.For(Usage.Video, Make.M(down: 200, worst: 3)).Grade);

    [Fact]
    public void General_is_never_good_when_one_job_is_bad() =>
        Assert.NotEqual(Grade.Good, Scoring.For(Usage.General, Make.M(ping: 10, jitter: 0, down: 500, worst: 2)).Grade);

    [Fact]
    public void The_best_network_depends_on_the_job()
    {
        var calm = Make.M("calm", ping: 15, down: 30, worst: 20);
        var fast = Make.M("fast", ping: 80, down: 150, worst: 90);
        Assert.Equal("calm", Scoring.Best(Usage.Game, [fast, calm])!.Bssid);
        Assert.Equal("fast", Scoring.Best(Usage.Download, [fast, calm])!.Bssid);
    }

    [Fact]
    public void Two_bad_networks_still_have_a_better_one() =>
        Assert.Equal("less", Scoring.Best(Usage.Game, [Make.M("more", ping: 270, jitter: 500, loss: 40, down: 9), Make.M("less", ping: 310, jitter: 216, down: 4)])!.Bssid);

    [Fact]
    public void A_failed_or_refused_measurement_is_unknown_not_bad()
    {
        Assert.Equal(Grade.Unknown, Scoring.For(Usage.Game, Make.M() with { Error = "x" }).Grade);
        Assert.Equal(Grade.Unknown, Scoring.For(Usage.Download, Make.M() with { Down = null }).Grade);
        Assert.Null(Scoring.Best(Usage.Game, [Make.M() with { Error = "x" }]));
    }
}

public class PingStatsTests
{
    [Fact]
    public void Counts_loss_and_spread()
    {
        var s = PingStats.From([10, 10, 10, null])!;
        Assert.Equal((10, 0, 25), (s.Median, s.Jitter, s.LossPct));
    }

    [Fact]
    public void Losing_everything_invents_no_latency()
    {
        var dead = Make.M() with { Internet = PingStats.From([null, null]), LoadedPing = null };
        Assert.Null(dead.LoadIncrease);
        Assert.Null(Advice.LocalPathBad(dead));
        Assert.Equal((0, Grade.Bad), (Scoring.For(Usage.Game, dead).Score, Scoring.For(Usage.Game, dead).Grade));
        Assert.Equal(20, Measurement.Merge(dead, Make.M(ping: 20)).Internet!.Median);
    }

    [Fact]
    public void A_clean_second_run_does_not_wash_a_dirty_first_one()
    {
        var dirty = Make.M() with { BackgroundMbps = 25 };
        Assert.True(Measurement.Merge(dirty, Make.M()).Busy);
        Assert.True(Measurement.Merge(Make.M(), dirty).Busy);
    }

    [Fact]
    public void All_lost_is_the_worst_case_and_no_samples_is_nothing()
    {
        Assert.Equal(100, PingStats.From([null, null])!.LossPct);
        Assert.Null(PingStats.From([]));
    }
}

public class RadioTests
{
    [Theory]
    [InlineData(2412, "2,4 GHz", 1)]
    [InlineData(2462, "2,4 GHz", 11)]
    [InlineData(5745, "5 GHz", 149)]
    [InlineData(5955, "6 GHz", 1)]
    public void Band_and_channel(int mhz, string band, int channel) => Assert.Equal((band, channel), Radio.BandAndChannel(mhz));

    [Fact]
    public void Reads_devices_and_channel_use_from_the_beacon()
    {
        byte[] ies = [0, 2, 65, 66, 11, 5, 6, 0, 20, 0, 0];
        Assert.Equal(((int?)6, (int?)7), Radio.BssLoad(ies));
    }

    [Fact]
    public void A_broken_beacon_does_not_crash()
    {
        Assert.Equal(((int?)null, (int?)null), Radio.BssLoad([11, 200, 1]));
        Assert.Equal(((int?)null, (int?)null), Radio.BssLoad([]));
    }

    [Fact]
    public void A_network_name_cannot_play_tricks_on_the_screen() =>
        Assert.Equal("Ev\uFFFDAğı\uFFFD", Radio.DisplayName("Ev\nAğı\u202E"));

    [Fact]
    public void Crowding_lowers_the_estimate() =>
        Assert.True(Radio.Estimate(Make.Ap(stations: 20, use: 80)) < Radio.Estimate(Make.Ap(stations: 1, use: 5)));

    [Fact]
    public void Suggests_the_calmest_channel() =>
        Assert.Equal(6, Radio.CalmestChannel([Make.Ap(mhz: 2412), Make.Ap(mhz: 2462, signal: 30), Make.Ap(mhz: 2412)]));
}

public class AdviceTests
{
    private static string Text(AccessPoint ap, Measurement m, params AccessPoint[] others) =>
        string.Join("\n", Advice.ForNetwork(ap, m, [ap, .. others]));

    [Fact]
    public void Strong_signal_with_a_bad_path_points_at_the_repeater() =>
        Assert.Contains("modeme yaklaştır", Text(Make.Ap(), Make.M(ping: 155, modem: 125, modemJitter: 90)));

    [Fact]
    public void A_download_on_this_computer_silences_every_other_advice()
    {
        var m = Make.M(ping: 300, modem: 280) with { BackgroundMbps = 25 };
        Assert.Contains("indirmeyi durdurup", Assert.Single(Advice.ForNetwork(Make.Ap(), m, [])));
        Assert.Empty(Advice.ForHome([m, m]));
    }

    [Fact]
    public void A_fast_first_leg_proves_the_repeater_is_the_slow_part()
    {
        var m = Make.M(ping: 270, modem: 266) with { Repeater = new PingStats(3, 82, 0, 60) };
        Assert.Contains("onunla asıl modem arasında", Text(Make.Ap(), m));
        Assert.Contains("bilgisayar sağlam", string.Join("", Advice.ForHome([m, Make.M(ping: 300, modem: 290)])));
    }

    [Fact]
    public void Weak_signal_is_named_first() =>
        Assert.StartsWith("Sinyal zayıf", Text(Make.Ap(), Make.M(ping: 155, modem: 125, rssi: -78)));

    [Fact]
    public void Good_home_and_slow_internet_points_at_the_line() =>
        Assert.Contains("Evin içi iyi", Text(Make.Ap(), Make.M(ping: 150, modem: 4)));

    [Fact]
    public void A_modem_that_answers_ping_late_is_not_blamed()
    {
        var m = Make.M(ping: 20, modem: 120);
        Assert.Null(Advice.LocalPathBad(m));
        Assert.DoesNotContain("güçlendiriciyse", Text(Make.Ap(), m));
    }

    [Fact]
    public void Mentions_the_5_ghz_radio_of_the_same_network() =>
        Assert.Contains("5 GHz", Text(Make.Ap(mhz: 2412), Make.M(), Make.Ap(bssid: "bb", mhz: 5745)));

    [Fact]
    public void A_healthy_network_gets_no_invented_problem() =>
        Assert.Equal("Belirgin bir sorun görünmüyor.", Text(Make.Ap(), Make.M()));

    [Fact]
    public void Suggests_a_cable_only_when_every_network_is_bad_for_games()
    {
        var bad = Make.M(ping: 200);
        Assert.Contains("kablo", string.Join("", Advice.ForHome([bad, bad])));
        Assert.Empty(Advice.ForHome([bad, Make.M()]));
    }
}
