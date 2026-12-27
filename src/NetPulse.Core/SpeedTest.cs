using System.Diagnostics;
using System.Net.Http.Headers;

namespace NetPulse.Core;

public sealed record SpeedProgress(bool Uploading, double BytesPerSecond);
public sealed record SpeedResult(double DownBytesPerSecond, double UpBytesPerSecond, long BytesUsed);

/// <summary>Measures throughput against Cloudflare's public speed test server.</summary>
public sealed class SpeedTest
{
    const string Server = "https://speed.cloudflare.com/";
    const int Streams = 4, DownloadRequest = 10_000_000, UploadRequest = 262_144;

    readonly HttpMessageHandler? _handler;
    public TimeSpan Duration { get; init; } = TimeSpan.FromSeconds(8);
    public TimeSpan Warmup { get; init; } = TimeSpan.FromSeconds(1.5);
    public long MaxDownload { get; init; } = 200L * 1024 * 1024;
    public long MaxUpload { get; init; } = 100L * 1024 * 1024;

    public SpeedTest(HttpMessageHandler? handler = null) => _handler = handler;

    public async Task<SpeedResult> Run(IProgress<SpeedProgress>? progress, CancellationToken cancel)
    {
        using var client = _handler == null ? new HttpClient() : new HttpClient(_handler, false);
        client.BaseAddress = new Uri(Server);
        client.Timeout = TimeSpan.FromSeconds(30);

        var (down, downBytes) = await Phase(false, MaxDownload, progress, cancel, async (count, token) =>
        {
            using var response = await client.GetAsync($"__down?bytes={DownloadRequest}",
                HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            var buffer = new byte[65536];
            int read;
            while ((read = await stream.ReadAsync(buffer, token)) > 0) count(read);
        });

        var payload = new byte[UploadRequest];
        Random.Shared.NextBytes(payload);
        var (up, upBytes) = await Phase(true, MaxUpload, progress, cancel, async (count, token) =>
        {
            using var content = new ByteArrayContent(payload);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var response = await client.PostAsync("__up", content, token);
            response.EnsureSuccessStatusCode();
            count(payload.Length); // counted only once the server has it all
        });

        return new SpeedResult(down, up, downBytes + upBytes);
    }

    async Task<(double Rate, long Bytes)> Phase(bool uploading, long limit, IProgress<SpeedProgress>? progress,
        CancellationToken cancel, Func<Action<int>, CancellationToken, Task> transfer)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        stop.CancelAfter(Duration);
        var clock = Stopwatch.StartNew();
        var gate = new object();
        long total = 0, warmupBytes = 0;
        double warmupTime = 0, reported = 0;

        void Count(int bytes)
        {
            lock (gate)
            {
                total += bytes;
                double now = clock.Elapsed.TotalSeconds;
                // The first moments are slow while the connection speeds up, so they are left out.
                if (warmupTime == 0 && now >= Warmup.TotalSeconds) { warmupTime = now; warmupBytes = total; }
                if (now - reported >= 0.25)
                {
                    reported = now;
                    progress?.Report(new SpeedProgress(uploading, total / now));
                }
                if (total >= limit) stop.Cancel();
            }
        }

        async Task Worker()
        {
            try
            {
                while (!stop.IsCancellationRequested) await transfer(Count, stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException)
            {
                // Errors caused by stopping the phase are expected. Anything else ends it for all workers.
                if (stop.IsCancellationRequested) return;
                stop.Cancel();
                throw new HttpRequestException("The speed test server could not be reached: " + ex.Message, ex);
            }
        }

        var workers = Enumerable.Range(0, Streams).Select(_ => Task.Run(Worker)).ToArray();
        await Task.WhenAll(workers);
        cancel.ThrowIfCancellationRequested();

        double end = clock.Elapsed.TotalSeconds;
        double rate = warmupTime > 0 && end - warmupTime > 0.5 && total > warmupBytes
            ? (total - warmupBytes) / (end - warmupTime)
            : total / Math.Max(end, 0.001);
        if (total == 0) throw new HttpRequestException("No data was transferred before the test ended.");
        return (rate, total);
    }
}
