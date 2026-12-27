using System.Diagnostics;
using System.Net;

namespace WifiOptimizer.Core;

/// <summary>
/// Runs for a fixed time, not a fixed size: on my worst network a 200 KB upload did not finish in 20 seconds.
/// The first second is dropped because TCP is still speeding up.
/// null means "could not be measured", which must never be shown as a speed of zero.
/// </summary>
public static class SpeedTest
{
    private const int Chunk = 16 * 1024;

    public static Action<Exception>? OnProblem { get; set; }

    public static Task<Speed?> DownloadAsync(HttpClient http, Uri url, TimeSpan time, int streams, CancellationToken ct) =>
        RunAsync(time, streams, ct, async (count, token) =>
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            await using var body = await response.Content.ReadAsStreamAsync(token);
            var buffer = new byte[Chunk * 4];
            int read;
            while ((read = await body.ReadAsync(buffer, token)) > 0) count(read);
        });

    public static Task<Speed?> UploadAsync(HttpClient http, Uri url, TimeSpan time, int streams, CancellationToken ct) =>
        RunAsync(time, streams, ct, async (count, token) =>
        {
            using var content = new CountingContent(10_000_000, count);
            using var response = await http.PostAsync(url, content, token);
            response.EnsureSuccessStatusCode();
        });

    private static async Task<Speed?> RunAsync(
        TimeSpan time, int streams, CancellationToken ct, Func<Action<int>, CancellationToken, Task> transfer)
    {
        var bins = new long[Math.Max(2, (int)Math.Round(time.TotalSeconds))];
        var refused = false;
        Exception? problem = null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = Stopwatch.StartNew();
        stop.CancelAfter(time);

        void Count(int bytes)
        {
            var second = (int)clock.Elapsed.TotalSeconds;
            if (second < bins.Length) Interlocked.Add(ref bins[second], bytes);
        }

        await Task.WhenAll(Enumerable.Range(0, streams).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested && !Volatile.Read(ref refused))
            {
                try
                {
                    await transfer(Count, stop.Token);
                }
                catch (HttpRequestException e) when (e.StatusCode is not null)
                {
                    problem = e;
                    Volatile.Write(ref refused, true); // the test server said no, that says nothing about the network
                }
                catch (Exception e) when (!stop.IsCancellationRequested)
                {
                    problem = e;
                    await Task.Delay(200, CancellationToken.None); // dropped connection: the lost time stays in the result
                }
                catch (Exception)
                {
                    return; // time is up
                }
            }
        }, CancellationToken.None)));

        ct.ThrowIfCancellationRequested();
        if (problem != null) OnProblem?.Invoke(problem);
        if (refused || bins.Sum() == 0) return null;
        var steady = bins.Skip(1).Select(b => b * 8 / 1e6).ToList();
        return new Speed(steady.Average(), steady.Min());
    }

    private sealed class CountingContent(long length, Action<int> count) : HttpContent
    {
        private static readonly byte[] Noise = MakeNoise();

        private static byte[] MakeNoise()
        {
            var bytes = new byte[Chunk];
            Random.Shared.NextBytes(bytes);
            return bytes;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            for (long sent = 0; sent < length; sent += Chunk)
            {
                var size = (int)Math.Min(Chunk, length - sent);
                await stream.WriteAsync(Noise.AsMemory(0, size), ct);
                await stream.FlushAsync(ct);
                count(size);
            }
        }

        protected override bool TryComputeLength(out long computed)
        {
            computed = length;
            return true;
        }
    }
}
