using System.Diagnostics;
using System.Net;

namespace PortableLethe.Core;

/// <summary>One "can I actually download this?" measurement.</summary>
public readonly struct ProbeResult
{
    public ProbeResult(bool ok, long bytes, TimeSpan elapsed, string? error)
    {
        Ok = ok;
        Bytes = bytes;
        Elapsed = elapsed;
        Error = error;
    }

    public bool Ok { get; }
    public long Bytes { get; }
    public TimeSpan Elapsed { get; }
    public string? Error { get; }

    /// <summary>Throughput over the probe window; TTFB counts against it on purpose.</summary>
    public double Kbps => Elapsed.TotalSeconds > 0 ? Bytes / 1024.0 / Elapsed.TotalSeconds : 0;

    public string Describe() => Ok
        ? $"{Elapsed.TotalMilliseconds:F0} ms，{Kbps:F0} KB/s"
        : $"失败（{Error}）";
}

/// <summary>Shared HTTP helpers: one client, integrity-checked downloads, capability probes.</summary>
public static class Http
{
    public static readonly HttpClient Client = CreateClient();

    /// <summary>Same client but without following redirects (used to read the signed CDN URL).</summary>
    public static readonly HttpClient NoRedirect = CreateClient(followRedirects: false);

    private static HttpClient CreateClient(bool followRedirects = true)
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = followRedirects,
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PortableLethe/0.2 (+https://github.com/HZBHZB1234)");
        return client;
    }

    public static async Task<byte[]> GetBytesAsync(string url, CancellationToken ct)
        => await Client.GetByteArrayAsync(url, ct).ConfigureAwait(false);

    public static async Task<string> GetStringAsync(string url, CancellationToken ct)
        => await Client.GetStringAsync(url, ct).ConfigureAwait(false);

    /// <summary>
    /// Answers "can this URL actually deliver bytes to me?", which is the only thing the route
    /// chooser may act on. Connects, asks for the first <paramref name="bytes"/> of the real
    /// object and requires that many bytes to arrive inside <paramref name="deadline"/>.
    ///
    /// This replaces the old HEAD-time-to-first-byte race, which was blind to the failure that
    /// actually happens here: a GitHub release asset whose TTFB is fine and whose transfer is
    /// reset after a few hundred kilobytes (see docs/06-选路失败复盘.md).
    /// </summary>
    public static async Task<ProbeResult> ProbeAsync(string url, long bytes, TimeSpan deadline,
                                                     CancellationToken ct)
    {
        if (bytes <= 0) bytes = 1;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(deadline);
        var watch = Stopwatch.StartNew();

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, bytes - 1);

            using var response = await Client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);

            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
            {
                watch.Stop();
                return new ProbeResult(false, 0, watch.Elapsed, $"HTTP {(int)response.StatusCode}");
            }

            await using var source = await response.Content.ReadAsStreamAsync(timeout.Token)
                .ConfigureAwait(false);
            var buffer = new byte[1 << 16];
            long got = 0;
            while (got < bytes)
            {
                var want = (int)Math.Min(buffer.Length, bytes - got);
                var read = await source.ReadAsync(buffer.AsMemory(0, want), timeout.Token)
                    .ConfigureAwait(false);
                if (read <= 0) break;
                got += read;
            }

            watch.Stop();
            if (got < bytes)
                return new ProbeResult(false, got, watch.Elapsed, $"只收到 {got}/{bytes} 字节");
            return new ProbeResult(true, got, watch.Elapsed, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            watch.Stop();
            return new ProbeResult(false, 0, watch.Elapsed, $"超时 {deadline.TotalSeconds:F0}s");
        }
        catch (Exception ex)
        {
            watch.Stop();
            return new ProbeResult(false, 0, watch.Elapsed, ex.Message);
        }
    }

    /// <summary>
    /// Downloads <paramref name="url"/> to <paramref name="dest"/>, resuming a previous
    /// <c>.part</c> when the server honours the range. A truncated transfer therefore costs the
    /// remaining bytes instead of the whole package (the old code restarted at zero every time).
    ///
    /// Three server behaviours are handled: 206 (resumed), 200 to a ranged request (ignored the
    /// header, so the body starts at zero), and 416 (cannot satisfy the offset — restart clean).
    /// </summary>
    public static async Task<long> DownloadAsync(string url, string dest, CancellationToken ct,
                                                 IProgress<long>? progress = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        var part = dest + ".part";

        for (var attempt = 0; ; attempt++)
        {
            long existing = attempt == 0 && File.Exists(part) ? new FileInfo(part).Length : 0;
            if (existing > 0) Log.Info($"  续传：已有 {existing / 1024} KB");

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (existing > 0)
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(existing, null);

            using var response = await Client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (existing > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                Log.Info("  服务器拒绝续传范围（416），重新开始");
                try { File.Delete(part); } catch { }
                if (attempt >= 1) response.EnsureSuccessStatusCode();
                continue;
            }

            response.EnsureSuccessStatusCode();

            // a server that ignores Range answers 200 with the whole body: restart from zero
            if (existing > 0 && response.StatusCode != HttpStatusCode.PartialContent)
            {
                Log.Info("  服务器不支持续传，重新开始");
                existing = 0;
                try { File.Delete(part); } catch { }
            }

            var received = response.Content.Headers.ContentLength ?? -1;
            var total = received >= 0 ? received + existing : -1;

            await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var target = new FileStream(part, existing > 0 ? FileMode.Append : FileMode.Create,
                                                     FileAccess.Write, FileShare.None, 1 << 16, true))
            {
                var buffer = new byte[1 << 16];
                long done = existing;
                int read;
                while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    done += read;
                    progress?.Report(total > 0 ? done * 100 / total : done);
                }

                // keep the .part on a short transfer: the next attempt resumes from there
                if (received >= 0 && done - existing != received)
                    throw new IOException($"下载不完整：{done - existing}/{received} 字节（已保留，下次续传）");
            }

            if (File.Exists(dest)) File.Delete(dest);
            File.Move(part, dest);
            return new FileInfo(dest).Length;
        }
    }

    /// <summary>
    /// Streams the body of an already-sent response into <paramref name="path"/> and reports the
    /// running byte count. Unlike <see cref="DownloadAsync"/> this does no resume and no
    /// replacement: the caller owns the path (a <c>.tmp</c> sibling, normally) and decides when
    /// the file is complete enough to be moved into place.
    ///
    /// The response was requested with <see cref="HttpCompletionOption.ResponseHeadersRead"/>, so
    /// nothing is buffered: a 17 MB mod costs one 64 KB buffer instead of 17 MB of process memory,
    /// and progress is reported while it arrives rather than after it is all here.
    /// </summary>
    public static async Task<long> SaveContentAsync(HttpResponseMessage response, string path,
                                                    IProgress<long>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None,
                                                1 << 16, useAsync: true);

        var buffer = new byte[1 << 16];
        long done = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            done += read;
            progress?.Report(done);
        }

        await target.FlushAsync(ct).ConfigureAwait(false);
        return done;
    }

    /// <summary>Drops a half-downloaded file so the next attempt starts clean (bad content).</summary>
    public static void DiscardPartial(string dest)
    {
        try { if (File.Exists(dest + ".part")) File.Delete(dest + ".part"); } catch { }
        try { if (File.Exists(dest)) File.Delete(dest); } catch { }
    }

    public static string Sha256Of(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha = System.Security.Cryptography.SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    /// <summary>Progress sink that logs at 10% steps (inline, no SynchronizationContext).</summary>
    public static IProgress<long> Percent(string label)
    {
        var last = -10;
        return new InlineProgress(percent =>
        {
            var bucket = (int)(percent / 10) * 10;
            if (bucket <= last) return;
            last = bucket;
            Log.Info($"{label} {bucket}%");
        });
    }

    /// <summary>
    /// Progress sink for a byte stream (values are BYTES, unlike <see cref="Percent"/> which takes
    /// a percentage): one line per 10%, plus a line every few seconds when a 10% step takes
    /// longer, so a slow channel still shows movement. The average speed is measured from the
    /// start of the transfer, which is what a player reads as "how fast is this going".
    ///
    /// <paramref name="total"/> may be -1 (chunked answer). It is only a display value: with
    /// automatic decompression the advertised Content-Length is the compressed size, so the
    /// percentage is clamped instead of trusted.
    /// </summary>
    public static IProgress<long> ByteProgress(string label, long total) =>
        new InlineProgress(new ByteProgressSink(label, total).Report);

    /// <summary>Human-readable size for progress lines: "16.0 MB", "812 KB".</summary>
    public static string Size(long bytes) => bytes switch
    {
        >= 1 << 30 => $"{bytes / 1024.0 / 1024.0 / 1024.0:0.00} GB",
        >= 1 << 20 => $"{bytes / 1024.0 / 1024.0:0.0} MB",
        _ => $"{bytes / 1024.0:0} KB",
    };

    private sealed class ByteProgressSink
    {
        private static readonly TimeSpan MaxSilence = TimeSpan.FromSeconds(3);

        private readonly string _label;
        private readonly long _total;
        private readonly Stopwatch _watch = Stopwatch.StartNew();
        private int _next = 10;
        private long _lastBytes;
        private TimeSpan _lastLine;

        public ByteProgressSink(string label, long total)
        {
            _label = label;
            _total = total;
        }

        public void Report(long done)
        {
            var elapsed = _watch.Elapsed;
            var percent = _total > 0 ? (int)Math.Min(100, done * 100 / _total) : -1;

            var byPercent = percent >= _next;
            var byTime = elapsed - _lastLine >= MaxSilence && done > _lastBytes;
            if (!byPercent && !byTime) return;

            if (byPercent) _next = (percent / 10 + 1) * 10;
            _lastLine = elapsed;
            _lastBytes = done;

            var speed = elapsed.TotalSeconds >= 2 && done >= 256 * 1024
                ? $"，平均 {done / 1024.0 / elapsed.TotalSeconds:0} KB/s"
                : "";
            var size = _total > 0 ? $"{Size(done)}/{Size(_total)}" : Size(done);
            var percentText = percent >= 0 ? $" {percent}%" : "";
            Log.Info($"{_label}{percentText}（{size}{speed}）");
        }
    }

    private sealed class InlineProgress : IProgress<long>
    {
        private readonly Action<long> _report;
        public InlineProgress(Action<long> report) => _report = report;
        public void Report(long value) => _report(value);
    }
}
