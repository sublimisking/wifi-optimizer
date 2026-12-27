using WifiOptimizer.Core;

namespace WifiOptimizer.Tests;

/// <summary>A whole home on paper: networks, card, disk and user, each able to fail at a chosen moment.</summary>
internal sealed class FakeHome : IWifi, IMeter, ITuner, IUndoStore
{
    public string? At = "a";
    public readonly List<string> Visits = [];
    public readonly HashSet<string> Unreachable = [];
    public bool LinkUnknown;
    public Func<string, int, Measurement> Result = (bssid, _) => Make.M(bssid, bssid == "b" ? 80 : 150);
    public int Measurements;

    public readonly List<Tweak> Tweaks = [];
    public readonly Dictionary<string, string> Card = [];
    public readonly HashSet<string> Stuck = [];
    public Action<string, string>? OnApply;
    public bool Allowed = true;

    public Dictionary<Guid, Dictionary<string, string>> Disk = [];
    public bool DiskFull, DiskUnreadable;
    public readonly CancellationTokenSource Stop = new();

    public static readonly Guid Me = Guid.NewGuid(), Other = Guid.NewGuid();
    Guid ITuner.Card => Me;

    public FakeHome With(params Tweak[] tweaks)
    {
        Tweaks.AddRange(tweaks);
        foreach (var t in tweaks) Card[t.Keyword] = t.Old;
        return this;
    }

    public Link? Current() => LinkUnknown ? throw new InvalidOperationException("bilinmiyor")
        : At is null ? null : new Link("p-" + At, "ağ", At, 80, 100, 100);

    public Task<bool> ConnectAsync(string profile, string? bssid, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var target = profile[2..];
        if (Unreachable.Contains(target)) return Task.FromResult(false);
        Visits.Add(target);
        At = target;
        return Task.FromResult(true);
    }

    public Task<Measurement> MeasureAsync(AccessPoint ap, IProgress<string> step, CancellationToken ct)
    {
        var m = Result(ap.Bssid, ++Measurements);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(m);
    }

    public IReadOnlyList<Tweak> Options(AccessPoint ap) => Tweaks;
    public Task<bool> StartAsync(CancellationToken ct) => Task.FromResult(Allowed);

    public Task ApplyAsync(string keyword, string value)
    {
        OnApply?.Invoke(keyword, value);
        if (Stuck.Contains(keyword + value)) throw new InvalidOperationException("sürücü reddetti");
        Card[keyword] = value;
        return Task.CompletedTask;
    }

    public Dictionary<Guid, Dictionary<string, string>> Load() => DiskUnreadable ? throw new IOException("bozuk")
        : Disk.ToDictionary(c => c.Key, c => new Dictionary<string, string>(c.Value));

    public void Save(Dictionary<Guid, Dictionary<string, string>> originals)
    {
        if (DiskFull) throw new IOException("disk dolu");
        Disk = originals.ToDictionary(c => c.Key, c => new Dictionary<string, string>(c.Value));
    }

    private static readonly IProgress<string> Quiet = new Progress<string>();
    public static AccessPoint Ap(string id) => Make.Ap(bssid: id, profiles: "p-" + id);

    public Task<SessionResult> RunAsync(bool optimize = false, IProgress<string>? step = null) =>
        new NetworkSession(this, this, this, this).RunAsync([Ap("a"), Ap("b"), Ap("c")], Usage.Game, optimize, step ?? Quiet, Stop.Token);

    public Task<UndoResult> UndoAsync() => new NetworkSession(this, this, this, this).UndoAsync(Quiet);
}

public class SessionTests
{
    private static readonly Tweak K = new("K", "2", "1", "ilk"), L = new("L", "5", "6", "ikinci");

    private sealed class Watch(Action<string> act) : IProgress<string>
    {
        public void Report(string value) => act(value);
    }

    // Best network is b with 80 ms. While K is at its new value everything is fast.
    private static FakeHome KHelps(params Tweak[] tweaks)
    {
        var home = new FakeHome().With(tweaks);
        home.Result = (bssid, _) => Make.M(bssid, bssid != "b" ? 150 : home.Card["K"] == "1" ? 20 : 80);
        return home;
    }

    private static void AssertAllBack(FakeHome home, SessionResult r, Outcome outcome)
    {
        Assert.Equal(outcome, r.Outcome);
        Assert.Equal("a", home.At);
        Assert.True(r.OnOrigin);
        Assert.Equal(0, r.Pending);
        Assert.All(home.Tweaks, t => Assert.Equal(t.Old, home.Card[t.Keyword]));
        Assert.Empty(home.Disk);
    }

    [Fact]
    public async Task Ends_on_the_best_network()
    {
        var home = new FakeHome();
        var r = await home.RunAsync();
        Assert.Equal((Outcome.Finished, "b", "b"), (r.Outcome, r.Best!.Bssid, home.At));
        Assert.Equal(3, home.Measurements);
    }

    [Fact]
    public async Task Measures_the_first_two_again_when_they_are_too_close()
    {
        var home = new FakeHome { Result = (id, _) => Make.M(id, id == "a" ? 20 : id == "b" ? 21 : 150) };
        await home.RunAsync();
        Assert.Equal(5, home.Measurements);
    }

    [Fact]
    public async Task One_failing_network_does_not_stop_the_others()
    {
        var home = new FakeHome { Result = (id, _) => id == "b" ? throw new InvalidOperationException("koptu") : Make.M(id, id == "c" ? 20 : 150) };
        Assert.Equal("c", (await home.RunAsync()).Best!.Bssid);
    }

    [Fact]
    public async Task Touches_nothing_when_the_start_is_unknown()
    {
        var home = new FakeHome { LinkUnknown = true };
        Assert.Equal(Outcome.Failed, (await home.RunAsync()).Outcome);
        Assert.Empty(home.Visits);
    }

    [Fact]
    public async Task Nothing_measured_goes_back()
    {
        var home = new FakeHome { Result = (_, _) => throw new InvalidOperationException("x") };
        AssertAllBack(home, await home.RunAsync(), Outcome.NothingMeasured);
    }

    [Fact]
    public async Task A_winner_that_cannot_be_joined_again_goes_back()
    {
        var home = new FakeHome();
        var step = new Watch(s => { if (s.StartsWith("En iyisine")) home.Unreachable.Add("b"); });
        AssertAllBack(home, await home.RunAsync(step: step), Outcome.Failed);
    }

    [Fact]
    public async Task Keeps_a_setting_that_helps_twice_and_remembers_the_original()
    {
        var home = KHelps(K);
        var r = await home.RunAsync(optimize: true);
        Assert.Equal(Outcome.Finished, r.Outcome);
        Assert.True(Assert.Single(r.Trials).Kept);
        Assert.Equal(("1", "2", "b"), (home.Card["K"], home.Disk[FakeHome.Me]["K"], home.At));
    }

    [Fact]
    public async Task A_gain_is_not_reported_before_it_is_final()
    {
        var home = KHelps(K, L);
        var seen = new List<double>();
        var session = new NetworkSession(home, home, home, home);
        session.Measured += m => seen.Add(m.Internet!.Median);
        var step = new Watch(s => { if (s == "Deneniyor: ikinci") home.Stop.Cancel(); });
        var r = await session.RunAsync([FakeHome.Ap("a"), FakeHome.Ap("b")], Usage.Game, true, step, home.Stop.Token);
        Assert.Equal(Outcome.Stopped, r.Outcome);
        Assert.DoesNotContain(20, seen);
    }

    [Fact]
    public async Task Takes_back_a_lucky_first_run()
    {
        var home = new FakeHome().With(K);
        home.Result = (id, n) => Make.M(id, n == 4 ? 20 : id == "b" ? 80 : 150);
        var r = await home.RunAsync(optimize: true);
        Assert.False(Assert.Single(r.Trials).Kept);
        Assert.Equal(("2", "b"), (home.Card["K"], home.At));
        Assert.Empty(home.Disk);
    }

    [Theory]
    [InlineData("b ")] // the name in every step while measuring
    [InlineData("En iyisine")]
    [InlineData("Deneniyor: ilk")]
    [InlineData("İyileşme var")]
    [InlineData("Deneniyor: ikinci")]
    [InlineData("Eski ayara dönülüyor: ikinci")] // the very last thing before the end
    public async Task Stop_at_any_moment_takes_everything_back(string moment)
    {
        var home = KHelps(K, L);
        var step = new Watch(s => { if (s.StartsWith(moment) || moment == "b " && home.At == "b") home.Stop.Cancel(); });
        AssertAllBack(home, await home.RunAsync(optimize: true, step), Outcome.Stopped);
    }

    [Fact]
    public async Task One_setting_that_will_not_go_back_does_not_hold_the_others()
    {
        var home = KHelps(K, L);
        home.Stuck.Add("L5");
        var r = await home.RunAsync(optimize: true);
        Assert.Equal((Outcome.Failed, 1, "a"), (r.Outcome, r.Pending, home.At));
        Assert.Equal("2", home.Card["K"]);
        Assert.Equal(["L"], home.Disk[FakeHome.Me].Keys);
    }

    [Fact]
    public async Task Losing_the_network_after_a_rejected_setting_goes_back()
    {
        var home = new FakeHome().With(L);
        home.OnApply = (k, v) => { if (k + v == "L5") { home.Unreachable.Add("b"); home.At = "c"; } };
        AssertAllBack(home, await home.RunAsync(optimize: true), Outcome.Failed);
    }

    [Fact]
    public async Task Says_so_when_it_could_not_return()
    {
        var home = new FakeHome();
        var step = new Watch(s => { if (home.At == "b") { home.Unreachable.Add("a"); home.Stop.Cancel(); } });
        var r = await home.RunAsync(step: step);
        Assert.False(r.OnOrigin); // every network here has the same name, only the profile tells them apart
    }

    [Fact]
    public async Task A_full_disk_means_hands_off_the_card()
    {
        var home = KHelps(K);
        home.DiskFull = true;
        home.OnApply = (_, _) => Assert.Fail("kart ayarı değişmemeliydi");
        var r = await home.RunAsync(optimize: true);
        Assert.Equal(Outcome.Finished, r.Outcome);
        Assert.Contains("dokunulmadı", r.Note);
        Assert.Empty(home.Disk);
    }

    [Fact]
    public async Task An_unreadable_record_means_hands_off_the_card()
    {
        var home = KHelps(K);
        home.DiskUnreadable = true;
        home.OnApply = (_, _) => Assert.Fail("kart ayarı değişmemeliydi");
        Assert.Contains("dokunulmadı", (await home.RunAsync(optimize: true)).Note);
    }

    [Fact]
    public async Task A_refused_permission_still_leaves_the_best_network()
    {
        var home = KHelps(K);
        home.Allowed = false;
        var r = await home.RunAsync(optimize: true);
        Assert.Equal((Outcome.Finished, "b", "2"), (r.Outcome, home.At, home.Card["K"]));
        Assert.Contains("izni verilmedi", r.Note);
    }

    [Fact]
    public async Task A_second_run_keeps_the_oldest_original()
    {
        var home = KHelps(K);
        home.Disk[FakeHome.Me] = new() { ["K"] = "0" };
        await home.RunAsync(optimize: true);
        Assert.Equal("0", home.Disk[FakeHome.Me]["K"]);
    }

    [Fact]
    public async Task Does_not_tune_on_a_dirty_measurement()
    {
        var home = new FakeHome { Result = (id, _) => Make.M(id, id == "b" ? 80 : 150) with { BackgroundMbps = 25 } }.With(K);
        var r = await home.RunAsync(optimize: true);
        Assert.Empty(r.Trials);
        Assert.Contains("indirme", r.Note);
    }

    [Fact]
    public void A_better_ping_is_not_worth_losing_a_third_of_the_speed() =>
        Assert.False(NetworkSession.Better(Usage.Game, Make.M(ping: 80, down: 100), Make.M(ping: 20, down: 50)));

    // -- Undo ---------------------------------------------------------------------------

    private static FakeHome Changed()
    {
        var home = new FakeHome().With(K, L);
        (home.Card["K"], home.Card["L"]) = ("1", "6");
        home.Disk = new() { [FakeHome.Me] = new() { ["K"] = "2", ["L"] = "5" }, [FakeHome.Other] = new() { ["K"] = "9" } };
        return home;
    }

    [Fact]
    public async Task Undo_restores_this_card_and_leaves_the_other_alone()
    {
        var home = Changed();
        var r = await home.UndoAsync();
        Assert.Equal((2, 0, false), (r.Restored, r.Pending, r.Refused));
        Assert.Equal(("2", "5"), (home.Card["K"], home.Card["L"]));
        Assert.Equal([FakeHome.Other], home.Disk.Keys);
    }

    [Fact]
    public async Task Undo_refused_changes_and_moves_nothing()
    {
        var home = Changed();
        home.Allowed = false;
        var r = await home.UndoAsync();
        Assert.True(r.Refused);
        Assert.Empty(home.Visits);
        Assert.Equal(2, home.Disk[FakeHome.Me].Count);
    }

    [Fact]
    public async Task Undo_counts_what_is_left_and_returns_to_the_live_network()
    {
        var home = Changed();
        home.At = "c";
        home.Stuck.Add("K2");
        home.OnApply = (_, _) => home.At = "b"; // the restarted card lands somewhere else
        var r = await home.UndoAsync();
        Assert.Equal((1, 1, "c"), (r.Restored, r.Pending, home.At));
        Assert.Equal(["K"], home.Disk[FakeHome.Me].Keys);
    }

    [Fact]
    public async Task Undo_admits_when_the_record_could_not_be_updated()
    {
        var home = Changed();
        home.DiskFull = true;
        var r = await home.UndoAsync();
        Assert.True(r.SaveFailed);
        Assert.Equal(2, r.Restored);
    }
}
