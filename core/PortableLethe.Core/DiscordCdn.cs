using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

// The community artifact does no mod sync, so the Discord fallback channel (and its DoH lookup) is
// not part of it: the only network it may use is the private mirror and the framework's own
// release endpoints. Keeping the code out of the binary is also what the egress audit checks.
#if !COMMUNITY

namespace PortableLethe.Core;

/// <summary>
/// Fallback channel for the Lethe cloud's mod files.
///
/// The Lethe cloud answers <c>/&lt;mod&gt;</c> with a 307 to a <b>signed Discord attachment URL</b>,
/// and Discord's CDN is unreachable from mainland China. Measurements show the block is
/// SNI-based: connecting to the same Cloudflare anycast IP with a real SNI is reset, while the
/// same connection with an EMPTY SNI completes and serves a valid public certificate for
/// discordapp.com.
///
/// So: resolve cdn.discordapp.com over DoH (public resolvers return the real anycast set),
/// open TLS with no SNI, still validate the certificate against the public roots and the
/// discordapp.com name, and fetch the signed URL with the correct Host header. Nothing is
/// intercepted, no hosts file is touched and no certificates are installed.
///
/// Only the TLS handshake is ours (it has to be: no SNI is not expressible through HttpClient's
/// own TLS setup without relying on <c>SslClientAuthenticationOptions.TargetHost</c> staying
/// empty). Everything above it — request framing, chunked bodies, header parsing, connection
/// reuse — is <see cref="HttpClient"/>/<see cref="SocketsHttpHandler"/>: the hand-rolled HTTP/1.1
/// client this used to carry could not read a chunked response and buffered each lane whole.
/// </summary>
public static class DiscordCdn
{
    private const string CdnHost = "cdn.discordapp.com";
    private const string DohEndpoint = "https://doh.pub/dns-query?name=cdn.discordapp.com&type=A";
    private const int Lanes = 6;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    private static readonly string[] AllowedNames = { "discordapp.com", "discord.com" };

    /// <summary>
    /// Discord's fronting anycast lives in 162.159.0.0/16. Public DoH resolvers are themselves
    /// unreliable here — doh.pub answered 162.125.7.1 / 199.59.148.246 (poisoned) in testing —
    /// so answers outside that range are discarded instead of dialed.
    /// </summary>
    private static readonly byte[] CloudflareFirstOctet = { 162 };
    private const int CloudflareSecondOctet = 159;

    /// <summary>Verified Discord anycast addresses, used when DoH gives nothing usable.</summary>
    private static readonly string[] KnownAnycast =
    {
        "162.159.133.233",
        "162.159.129.233",
        "162.159.130.233",
        "162.159.134.233",
        "162.159.135.233",
    };

    public static bool Accepts(string? url) =>
        url is not null &&
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Host.EndsWith("discordapp.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>Downloads <paramref name="signedUrl"/> through the empty-SNI channel.</summary>
    public static bool TryDownload(string signedUrl, string dest, Action<string> log, string label = "")
    {
        // One place adds the channel tag and the mod name, so every line below - including the
        // per-lane diagnostics - is attributable to the file being fetched.
        void Say(string message) =>
            log(label.Length == 0 ? $"[discord] {message}" : $"[discord] {label} {message}");

        if (!Uri.TryCreate(signedUrl, UriKind.Absolute, out var uri))
        {
            Say($"无效地址: {signedUrl}");
            return false;
        }

        var addresses = ResolveAddresses(Say);
        if (addresses.Length == 0) return false;

        var tmp = dest + ".tmp";
        try
        {
            var total = ProbeSize(uri, addresses, Say);
            if (total <= 0) return false;
            Say($"直连 {CdnHost}（空 SNI，{addresses.Length} 个 anycast IP，{Http.Size(total)}）");

            var lanes = LaneCount(total);

            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            try
            {
                // One file, written positionally: the lanes never sit in memory, so a 300 MB mod
                // costs 300 MB of disk and a few 64 KB buffers instead of 300 MB of process memory.
                // The stream is only used to size the file; every byte goes through RandomAccess.
                using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write,
                                                   FileShare.ReadWrite, bufferSize: 1))
                {
                    stream.SetLength(total);
                    DownloadLanes(uri, addresses, stream.SafeFileHandle, total, lanes, Say);
                }

                if (File.Exists(dest)) File.Delete(dest);
                File.Move(tmp, dest);
                Say($"下载完成: {Http.Size(total)}");
                return true;
            }
            catch
            {
                try { File.Delete(tmp); } catch { }
                throw;
            }
        }
        catch (Exception ex)
        {
            Say($"下载失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>Runs every lane to completion; the first failure aborts the whole download.</summary>
    private static void DownloadLanes(Uri uri, string[] addresses, SafeFileHandle handle, long total,
                                      int lanes, Action<string> log)
    {
        var progress = new ProgressState(total, log);
        var tasks = new List<Task>();
        for (var i = 0; i < lanes; i++)
        {
            var (from, to) = LaneBounds(total, lanes, i);
            if (from > to) break;
            var laneFrom = from;
            var laneTo = to;
            tasks.Add(Task.Run(() => FetchLaneAsync(uri, addresses, handle, laneFrom, laneTo, progress, log)
                                    .GetAwaiter().GetResult()));
        }

        try
        {
            Task.WaitAll(tasks.ToArray());
        }
        catch (AggregateException ex)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.GetBaseException()).Throw();
        }
    }

    /// <summary>
    /// One range of the object, over the first address that answers. The framework reads the body
    /// (chunked or not) and hands back a stream; this method only places it at its offset.
    /// </summary>
    private static async Task FetchLaneAsync(Uri uri, string[] addresses, SafeFileHandle handle,
                                             long from, long to, ProgressState progress, Action<string> log)
    {
        var expected = to - from + 1;
        Exception? last = null;

        foreach (var address in addresses)
        {
            using var timeout = new CancellationTokenSource(RequestTimeout);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, PlainUri(uri));
                request.Version = HttpVersion.Version11;
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(from, to);

                using var response = await ClientFor(address)
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);

                var status = (int)response.StatusCode;
                // 206 is the ranged answer we asked for. A 200 is only usable for the lane that
                // starts at zero: the server then ignored Range and sent the object from its first
                // byte, which is still the right data for that lane.
                if (status != 206 && !(status == 200 && from == 0))
                    throw new InvalidOperationException($"HTTP {status}");

                await using var source = await response.Content.ReadAsStreamAsync(timeout.Token)
                    .ConfigureAwait(false);
                var buffer = new byte[1 << 16];
                long left = expected;
                long at = from;
                while (left > 0)
                {
                    var want = (int)Math.Min(buffer.Length, left);
                    var read = await source.ReadAsync(buffer.AsMemory(0, want), timeout.Token)
                        .ConfigureAwait(false);
                    if (read <= 0) break;

                    await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, read), at, timeout.Token)
                        .ConfigureAwait(false);
                    at += read;
                    left -= read;
                    progress.Add(read);
                }

                if (left != 0) throw new IOException($"长度不符：还差 {left} 字节");
                return;
            }
            catch (Exception ex)
            {
                last = ex;
                log($"{address} 分块 {from}-{to} 失败: {ex.Message}");
            }
        }

        throw last ?? new IOException("所有地址都失败");
    }

    /// <summary>DoH lookup; only Cloudflare's anycast range is accepted.</summary>
    private static string[] ResolveAddresses(Action<string> log)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var json = Http.GetStringAsync(DohEndpoint, cts.Token).GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("Answer", out var answers)) return KnownFallback(log);

            var list = new List<string>();
            foreach (var answer in answers.EnumerateArray())
            {
                if (answer.TryGetProperty("type", out var type) && type.GetInt32() != 1) continue;
                if (!answer.TryGetProperty("data", out var data)) continue;

                var ip = data.GetString();
                if (ip is null || !IPAddress.TryParse(ip, out var parsed)) continue;
                if (!IsDiscordAnycast(parsed)) continue;
                list.Add(ip);
            }

            if (list.Count == 0) return KnownFallback(log);
            log($"DoH 返回 {list.Count} 个 anycast 地址");
            return list.Take(6).ToArray();
        }
        catch (Exception ex)
        {
            log($"DoH 解析失败: {ex.Message}");
            return KnownFallback(log);
        }
    }

    private static bool IsDiscordAnycast(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 && bytes[0] == CloudflareFirstOctet[0] && bytes[1] == CloudflareSecondOctet;
    }

    private static string[] KnownFallback(Action<string> log)
    {
        log($"DoH 结果不可用（疑似投毒），改用内置 anycast 地址 {KnownAnycast.Length} 个");
        return KnownAnycast;
    }

    /// <summary>Content-Range's total, or Content-Length when the server ignored the 0-0 range.</summary>
    private static long ProbeSize(Uri uri, string[] addresses, Action<string> log)
    {
        foreach (var address in addresses)
        {
            try
            {
                using var timeout = new CancellationTokenSource(RequestTimeout);
                using var request = new HttpRequestMessage(HttpMethod.Get, PlainUri(uri));
                request.Version = HttpVersion.Version11;
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);

                using var response = ClientFor(address)
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .GetAwaiter().GetResult();

                if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent)) continue;

                if (response.Content.Headers.ContentRange?.Length is long total && total > 0) return total;
                if (response.Content.Headers.ContentLength is long size && size > 0) return size;
            }
            catch (Exception ex)
            {
                log($"{address} 探测失败: {ex.Message}");
            }
        }

        return -1;
    }

    // ---- transport -------------------------------------------------------------

    private static readonly object ClientGate = new();
    private static readonly Dictionary<string, HttpClient> Clients = new(StringComparer.Ordinal);

    /// <summary>
    /// A client pinned to one anycast address. The TLS handshake is ours (empty SNI); the request
    /// it sends is plain <c>http</c> so the handler never renegotiates TLS on top, and the Host
    /// header keeps the real name so the anycast server routes by it. No proxy, no redirects, no
    /// content decoding: Range offsets refer to the encoded representation, so decompression here
    /// would shift every byte count.
    /// </summary>
    private static HttpClient ClientFor(string address)
    {
        lock (ClientGate)
        {
            if (Clients.TryGetValue(address, out var existing)) return existing;

            var endpoint = new IPEndPoint(IPAddress.Parse(address), 443);
            var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
                ConnectTimeout = ConnectTimeout,
                ConnectCallback = (_, ct) => ConnectEmptySniAsync(endpoint, ct),
            };

            var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("PortableLethe/0.2 (+https://github.com/HZBHZB1234)");
            Clients[address] = client;
            return client;
        }
    }

    private static async ValueTask<Stream> ConnectEmptySniAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
            var ssl = new SslStream(new NetworkStream(socket, ownsSocket: true),
                                    leaveInnerStreamOpen: false, ValidateCertificate);
            // empty targetHost: no SNI is sent, which is exactly what gets past the block
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = string.Empty,
                RemoteCertificateValidationCallback = ValidateCertificate,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            }, ct).ConfigureAwait(false);
            return ssl;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>The signed URL with its scheme swapped to http: the handler then just writes our
    /// already-encrypted stream, while Host/Path/Query stay exactly what Discord signed.</summary>
    internal static Uri PlainUri(Uri uri)
    {
        var builder = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttp, Port = -1 };
        return builder.Uri;
    }

    // ---- lane arithmetic (internal: the offline checks prove it) -----------------

    /// <summary>One lane per 256 KB of object, capped at <see cref="Lanes"/>.</summary>
    internal static int LaneCount(long total) =>
        (int)Math.Min(Lanes, Math.Max(1, total / (256 * 1024)));

    /// <summary>Inclusive byte range of lane <paramref name="index"/>; empty when it starts past the end.</summary>
    internal static (long from, long to) LaneBounds(long total, int lanes, int index)
    {
        var chunk = (total + lanes - 1) / lanes;
        var from = index * chunk;
        return (from, Math.Min(total - 1, from + chunk - 1));
    }

    /// <summary>
    /// With no SNI the certificate is the anycast default; still require a chain to the public
    /// roots and a discordapp.com/discord.com name. Never accepts an arbitrary certificate.
    /// </summary>
    private static bool ValidateCertificate(object sender, X509Certificate? certificate,
                                            X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate is null) return false;

        var leaf = certificate as X509Certificate2 ?? new X509Certificate2(certificate);
        using var check = new X509Chain();
        check.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        check.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        if (!check.Build(leaf)) return false;

        var name = leaf.GetNameInfo(X509NameType.DnsName, false) ?? string.Empty;
        foreach (var allowed in AllowedNames)
        {
            if (name.EndsWith(allowed, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return name.Length == 0 && errors == SslPolicyErrors.None;
    }

    /// <summary>Bytes landed so far, logged in 10% steps.</summary>
    private sealed class ProgressState
    {
        private readonly long _total;
        private readonly Action<string> _log;
        private readonly object _gate = new();
        private long _done;
        private int _next = 10;

        public ProgressState(long total, Action<string> log)
        {
            _total = total;
            _log = log;
        }

        public void Add(int bytes)
        {
            var done = Interlocked.Add(ref _done, bytes);
            lock (_gate)
            {
                // A lane that failed on one address is retried from its start on the next, so the
                // raw counter can pass the object size. The file itself is written positionally
                // and stays correct; only the display has to be clamped.
                var percent = (int)Math.Min(100, done * 100 / _total);
                if (percent < _next) return;
                _next = (percent / 10 + 1) * 10;
                _log($"下载中 {percent}%（{Http.Size(Math.Min(done, _total))}/{Http.Size(_total)}）");
            }
        }
    }
}

#endif
