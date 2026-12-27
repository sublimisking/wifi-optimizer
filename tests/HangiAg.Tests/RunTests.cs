using System.Net;
using HangiAg.Core;

namespace HangiAg.Tests;

internal sealed class FakeWifi(string start) : IWifi
{
    public string At = start;
    public readonly List<string> Visits = [];
    public readonly HashSet<string> BrokenProfiles = [];
    public bool Unknown;
    public int Failures;
    public Link? Current() => Unknown ? throw new InvalidOperationException("bilinmiyor") : new("p-" + At, At, At, 80, 100, 100);

    public Task<bool> ConnectAsync(string profile, string? bssid, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Failures-- > 0) throw new InvalidOperationException("kart meşgul");
        if (BrokenProfiles.Contains(profile)) return Task.FromResult(false);
        At = bssid ?? profile;
        Visits.Add(At);
        return Task.FromResult(true);
    }
}

internal sealed class FakeMeter(Func<AccessPoint, Measurement> measure) : IMeter
{
    public int Calls;
    public Task<Measurement> MeasureAsync(AccessPoint ap, IProgress<string> step, CancellationToken ct)
    {
        Calls++;
        return Task.FromResult(measure(ap));
    }
}

internal sealed class FakePinger(params string?[] path) : IPinger
{
    public Task<int?> PingAsync(IPAddress target, int timeoutMs) => Task.FromResult<int?>(1);
    public Task<IPAddress?> HopAsync(IPAddress target, byte steps, int timeoutMs) =>
        Task.FromResult(steps <= path.Length && path[steps - 1] is { } a ? IPAddress.Parse(a) : null);
}

public class FindModemTests
{
    [Theory]
    [InlineData("192.168.1.1", "192.168.1.1", "203.0.113.1", "203.0.113.2")] // straight on the modem
    [InlineData("192.168.1.1", "192.168.50.1", "192.168.1.1", "203.0.113.1")] // repeater with its own network
    [InlineData("192.168.1.1", "192.168.50.1", null, "192.168.1.1")] // one step stayed silent
    [InlineData("192.168.1.1", "192.168.1.1", "10.20.30.1", "203.0.113.1")] // the provider's own private hop is not a modem
    [InlineData("192.168.50.1", "192.168.50.1", null, null)] // silent path: keep the gateway
    public async Task Looks_past_a_repeater(string expected, string first, string? second, string? third) =>
        Assert.Equal(expected, (await Meter.FindModemAsync(new FakePinger(first, second, third), IPAddress.Parse(first))).ToString());
}

public class TestRunnerTests
{
    private static readonly IProgress<string> Quiet = new Progress<string>();
    private static readonly AccessPoint[] Three = [Make.Ap(bssid: "a"), Make.Ap(bssid: "b"), Make.Ap(bssid: "c")];
    private static double PingOf(AccessPoint ap) => ap.Bssid switch { "a" => 150, "b" => 10, _ => 80 };

    [Fact]
    public async Task Ends_on_the_best_network()
    {
        var wifi = new FakeWifi("a");
        var result = await new TestRunner(wifi, new FakeMeter(ap => Make.M(ap.Bssid, PingOf(ap)))).RunAsync(Three, Usage.Game, Quiet, default);
        Assert.Equal("b", result.Best!.Bssid);
        Assert.True(result.Connected);
        Assert.Equal("b", wifi.At);
        Assert.Equal("a", wifi.Visits[0]);
    }

    [Fact]
    public async Task Cancel_returns_to_the_first_network()
    {
        var wifi = new FakeWifi("a");
        using var cts = new CancellationTokenSource();
        var meter = new FakeMeter(ap => { if (ap.Bssid == "b") cts.Cancel(); return Make.M(ap.Bssid); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new TestRunner(wifi, meter).RunAsync(Three, Usage.Game, Quiet, cts.Token));
        Assert.Equal("a", wifi.At);
    }

    [Fact]
    public async Task Cancel_at_the_very_end_still_goes_back()
    {
        using var cts = new CancellationTokenSource();
        var wifi = new FakeWifi("a");
        var step = new Now(s => { if (s.StartsWith("En iyisine")) cts.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new TestRunner(wifi, new FakeMeter(ap => Make.M(ap.Bssid, PingOf(ap)))).RunAsync(Three, Usage.Game, step, cts.Token));
        Assert.Equal("a", wifi.At);
    }

    private sealed class Now(Action<string> act) : IProgress<string>
    {
        public void Report(string value) => act(value);
    }

    [Fact]
    public async Task Does_not_leave_when_the_starting_network_is_unknown()
    {
        var wifi = new FakeWifi("a") { Unknown = true };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new TestRunner(wifi, new FakeMeter(ap => Make.M(ap.Bssid))).RunAsync(Three, Usage.Game, Quiet, default));
        Assert.Empty(wifi.Visits);
    }

    [Fact]
    public async Task Returning_tells_the_truth()
    {
        var origin = new Link("p-a", "a", "a", 80, 1, 1);
        var busy = new FakeWifi("b") { Failures = 1 };
        Assert.True(await new TestRunner(busy, new FakeMeter(_ => Make.M())).ReturnAsync(origin, Quiet));
        var gone = new FakeWifi("b") { BrokenProfiles = { "p-a" } };
        Assert.False(await new TestRunner(gone, new FakeMeter(_ => Make.M())).ReturnAsync(origin, Quiet));
    }

    [Fact]
    public async Task One_failing_network_does_not_stop_the_others()
    {
        var wifi = new FakeWifi("a");
        var meter = new FakeMeter(ap => ap.Bssid == "b" ? throw new InvalidOperationException("koptu") : Make.M(ap.Bssid, PingOf(ap)));
        var result = await new TestRunner(wifi, meter).RunAsync(Three, Usage.Game, Quiet, default);
        Assert.Equal(3, result.All.Count);
        Assert.Contains("koptu", result.All.Single(m => m.Bssid == "b").Error);
        Assert.Equal("c", wifi.At);
    }

    [Fact]
    public async Task Nothing_measured_returns_to_the_first_network()
    {
        var wifi = new FakeWifi("a");
        var result = await new TestRunner(wifi, new FakeMeter(_ => throw new InvalidOperationException("x"))).RunAsync(Three, Usage.Game, Quiet, default);
        Assert.Null(result.Best);
        Assert.False(result.Connected);
        Assert.Equal("a", wifi.At);
    }

    [Fact]
    public async Task Tries_the_second_profile_when_the_first_has_an_old_password()
    {
        var wifi = new FakeWifi("x");
        wifi.BrokenProfiles.Add("Ev");
        var ap = Make.Ap(bssid: "a", profiles: ["Ev", "Ev 2"]);
        var result = await new TestRunner(wifi, new FakeMeter(a => Make.M(a.Bssid))).RunAsync([ap], Usage.Game, Quiet, default);
        Assert.True(result.Connected);
    }

    [Fact]
    public async Task Measures_the_first_two_again_when_they_are_too_close()
    {
        var close = new FakeMeter(ap => Make.M(ap.Bssid, ap.Bssid == "a" ? 20 : 21));
        await new TestRunner(new FakeWifi("a"), close).RunAsync(Three[..2], Usage.Game, Quiet, default);
        Assert.Equal(4, close.Calls);

        var clear = new FakeMeter(ap => Make.M(ap.Bssid, PingOf(ap)));
        await new TestRunner(new FakeWifi("a"), clear).RunAsync(Three, Usage.Game, Quiet, default);
        Assert.Equal(3, clear.Calls);
    }
}

internal sealed class FakeTuner(params Tweak[] tweaks) : ITuner
{
    public readonly Dictionary<string, string> Now = tweaks.ToDictionary(t => t.Keyword, t => t.Old);
    public Task ApplyAsync(string keyword, string value, CancellationToken ct)
    {
        Now[keyword] = value;
        return Task.CompletedTask;
    }
}

public class OptimizerTests
{
    private static readonly IProgress<string> Quiet = new Progress<string>();
    private static readonly AccessPoint Ap = Make.Ap(bssid: "a");
    private static readonly Tweak Tweak = new("K", "2", "1", "deneme");
    private static readonly Measurement Slow = Make.M("a", ping: 80);

    private static async Task<(Trial Trial, FakeTuner Tuner)> Run(Func<int, Measurement> measure, Measurement? baseline = null)
    {
        var tuner = new FakeTuner(Tweak);
        var calls = 0;
        var runner = new TestRunner(new FakeWifi("a"), new FakeMeter(_ => measure(++calls)));
        var trials = await new Optimizer(runner, tuner).RunAsync(Ap, [Tweak], baseline ?? Slow, Usage.Game, Quiet, default);
        return (Assert.Single(trials), tuner);
    }

    [Fact]
    public async Task Keeps_a_setting_that_helps_twice()
    {
        var (trial, tuner) = await Run(_ => Make.M("a", ping: 20));
        Assert.True(trial.Kept);
        Assert.Equal("1", tuner.Now["K"]);
    }

    [Fact]
    public async Task Undoes_a_lucky_first_run()
    {
        var (trial, tuner) = await Run(call => call == 1 ? Make.M("a", ping: 20) : Slow);
        Assert.False(trial.Kept);
        Assert.Equal("2", tuner.Now["K"]);
    }

    [Fact]
    public async Task Undoes_a_setting_that_breaks_the_connection()
    {
        var (trial, tuner) = await Run(_ => throw new InvalidOperationException("koptu"));
        Assert.False(trial.Kept);
        Assert.Equal("2", tuner.Now["K"]);
    }

    [Fact]
    public async Task Cancel_puts_the_old_setting_back()
    {
        var tuner = new FakeTuner(Tweak);
        using var cts = new CancellationTokenSource();
        var runner = new TestRunner(new FakeWifi("a"), new FakeMeter(_ => { cts.Cancel(); throw new OperationCanceledException(cts.Token); }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new Optimizer(runner, tuner).RunAsync(Ap, [Tweak], Slow, Usage.Game, Quiet, cts.Token));
        Assert.Equal("2", tuner.Now["K"]);
    }

    [Fact]
    public async Task Cancel_also_takes_back_settings_that_already_won()
    {
        var second = new Tweak("L", "5", "6", "ikinci");
        var tuner = new FakeTuner(Tweak, second);
        using var cts = new CancellationTokenSource();
        var calls = 0;
        var runner = new TestRunner(new FakeWifi("a"), new FakeMeter(_ =>
        {
            if (++calls <= 2) return Make.M("a", ping: 20);
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new Optimizer(runner, tuner).RunAsync(Ap, [Tweak, second], Slow, Usage.Game, Quiet, cts.Token));
        Assert.Equal(("2", "5"), (tuner.Now["K"], tuner.Now["L"]));
    }

    [Fact]
    public async Task Does_not_trust_a_measurement_with_a_download_in_the_background()
    {
        var (trial, _) = await Run(_ => Make.M("a", ping: 20), Slow with { BackgroundMbps = 25 });
        Assert.False(trial.Kept);
    }

    [Fact]
    public void A_better_ping_is_not_worth_losing_a_third_of_the_speed() =>
        Assert.False(Optimizer.Better(Usage.Game, Make.M(ping: 80, down: 100), Make.M(ping: 20, down: 50)));
}

public sealed class SpeedTestTests : IDisposable
{
    private readonly HttpListener _server = new();
    private readonly Uri _url;
    private readonly HttpClient _http = new();
    private volatile int _status = 200;
    private volatile int _bytesPerSecond;

    public SpeedTestTests()
    {
        for (var tries = 0; ; tries++)
        {
            _url = new Uri($"http://localhost:{Random.Shared.Next(20000, 60000)}/");
            _server.Prefixes.Clear();
            _server.Prefixes.Add(_url.ToString());
            try { _server.Start(); break; }
            catch (HttpListenerException) when (tries < 20) { }
        }
        _ = Task.Run(async () =>
        {
            while (_server.IsListening)
                try { var c = await _server.GetContextAsync(); _ = Task.Run(() => Serve(c)); }
                catch (Exception) { return; }
        });
    }

    private async Task Serve(HttpListenerContext c)
    {
        try
        {
            c.Response.StatusCode = _status;
            if (c.Request.HttpMethod == "POST") await c.Request.InputStream.CopyToAsync(Stream.Null);
            else if (_status == 200)
                for (var i = 0; i < 200; i++)
                {
                    await c.Response.OutputStream.WriteAsync(new byte[_bytesPerSecond / 20]);
                    await Task.Delay(50);
                }
            c.Response.Close();
        }
        catch (Exception) { }
    }

    [Fact]
    public async Task Download_reports_the_rate_the_server_sends()
    {
        _bytesPerSecond = 1_000_000;
        var s = await SpeedTest.DownloadAsync(_http, _url, TimeSpan.FromSeconds(4), 2, default);
        // Two streams of 8 Mbit/s. Task.Delay runs a little long, so the server is somewhat slower than asked.
        Assert.InRange(s!.Average, 9, 17);
        Assert.InRange(s.WorstSecond, 6, s.Average);
    }

    [Fact]
    public async Task Upload_counts_bytes()
    {
        var s = await SpeedTest.UploadAsync(_http, _url, TimeSpan.FromSeconds(3), 2, default);
        Assert.True(s!.Average > 10);
    }

    [Fact]
    public async Task A_refusing_test_server_gives_no_result_instead_of_zero()
    {
        _status = 429;
        Assert.Null(await SpeedTest.DownloadAsync(_http, _url, TimeSpan.FromSeconds(3), 2, default));
    }

    [Fact]
    public async Task An_unreachable_server_is_unknown_not_zero() =>
        Assert.Null(await SpeedTest.DownloadAsync(_http, new Uri("http://localhost:1/"), TimeSpan.FromSeconds(2), 1, default));

    [Fact]
    public async Task User_cancel_is_not_swallowed()
    {
        using var cts = new CancellationTokenSource(300);
        _bytesPerSecond = 100_000;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => SpeedTest.DownloadAsync(_http, _url, TimeSpan.FromSeconds(5), 1, cts.Token));
    }

    public void Dispose()
    {
        _server.Close();
        _http.Dispose();
    }
}
