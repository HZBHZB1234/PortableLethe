using System.Net;
using System.Security.Cryptography;

namespace LimbusPrivate.Core;

/// <summary>Shared HTTP helpers: one client, resumable-ish downloads, hashing.</summary>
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
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LimbusPrivate/0.1 (+https://github.com/HZBHZB1234)");
        return client;
    }

    public static async Task<byte[]> GetBytesAsync(string url, CancellationToken ct)
        => await Client.GetByteArrayAsync(url, ct).ConfigureAwait(false);

    public static async Task<string> GetStringAsync(string url, CancellationToken ct)
        => await Client.GetStringAsync(url, ct).ConfigureAwait(false);

    /// <summary>Downloads to <paramref name="dest"/> via a .part file, reporting bytes.</summary>
    public static async Task<long> DownloadAsync(string url, string dest, CancellationToken ct,
                                                 IProgress<long>? progress = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        var part = dest + ".part";

        using var response = await Client
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var total = response.Content.Headers.ContentLength ?? -1;
        await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var target = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true))
        {
            var buffer = new byte[1 << 16];
            long done = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                done += read;
                progress?.Report(total > 0 ? done * 100 / total : done);
            }
        }

        if (File.Exists(dest)) File.Delete(dest);
        File.Move(part, dest);
        return new FileInfo(dest).Length;
    }

    public static string Sha256Of(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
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

    private sealed class InlineProgress : IProgress<long>
    {
        private readonly Action<long> _report;
        public InlineProgress(Action<long> report) => _report = report;
        public void Report(long value) => _report(value);
    }

    /// <summary>Measures time-to-first-byte; returns TimeSpan.MaxValue on failure.</summary>
    public static async Task<TimeSpan> LatencyAsync(string url, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            var started = DateTime.UtcNow;
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                                             .ConfigureAwait(false);
            return DateTime.UtcNow - started;
        }
        catch
        {
            return TimeSpan.MaxValue;
        }
    }
}
