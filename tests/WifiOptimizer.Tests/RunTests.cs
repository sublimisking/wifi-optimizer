using System.Net;
using WifiOptimizer.Core;

namespace WifiOptimizer.Tests;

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
