using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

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
/// </summary>
public static class DiscordCdn
{
    private const string CdnHost = "cdn.discordapp.com";
    private const string DohEndpoint = "https://doh.pub/dns-query?name=cdn.discordapp.com&type=A";
    private const int Lanes = 6;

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
    public static bool TryDownload(string signedUrl, string dest, Action<string> log)
    {
        if (!Uri.TryCreate(signedUrl, UriKind.Absolute, out var uri))
        {
            log($"[discord] 无效地址: {signedUrl}");
            return false;
        }

        var addresses = ResolveAddresses(log);
        if (addresses.Length == 0) return false;

        long total;
        try
        {
            total = ProbeSize(uri, addresses, log);
        }
        catch (Exception ex)
        {
            log($"[discord] 探测大小失败: {ex.Message}");
            return false;
        }

        if (total <= 0) return false;
        log($"[discord] 直连 {CdnHost}（空 SNI，{addresses.Length} 个 anycast IP，{total / 1024} KB）");

        var lanes = (int)Math.Min(Lanes, Math.Max(1, total / (256 * 1024)));
        var chunk = (total + lanes - 1) / lanes;
        var parts = new byte[lanes][];
        var done = 0L;
        var nextReport = 10;

        try
        {
            var tasks = new List<Task>();
            for (var i = 0; i < lanes; i++)
            {
                var index = i;
                var from = index * chunk;
                var to = Math.Min(total - 1, from + chunk - 1);
                if (from > to) continue;

                tasks.Add(Task.Run(() =>
                {
                    parts[index] = FetchRange(uri, addresses, from, to, log);
                    var bytes = Interlocked.Add(ref done, parts[index].Length);
                    var percent = (int)(bytes * 100 / total);
                    lock (parts)
                    {
                        if (percent >= nextReport)
                        {
                            nextReport = (percent / 10 + 1) * 10;
                            log($"[discord]   下载中 {percent}%");
                        }
                    }
                }));
            }

            Task.WaitAll(tasks.ToArray());
        }
        catch (Exception ex)
        {
            log($"[discord] 分块下载失败: {ex.Message}");
            return false;
        }

        var written = 0L;
        foreach (var part in parts)
        {
            if (part is null) return false;
            written += part.Length;
        }

        if (written != total)
        {
            log($"[discord] 大小不符：期望 {total}，实际 {written}");
            return false;
        }

        var tmp = dest + ".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
        {
            foreach (var part in parts) stream.Write(part);
        }

        if (File.Exists(dest)) File.Delete(dest);
        File.Move(tmp, dest);
        log($"[discord] 下载完成: {total / 1024} KB");
        return true;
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
                if (ip is null || !System.Net.IPAddress.TryParse(ip, out var parsed)) continue;
                if (!IsDiscordAnycast(parsed)) continue;
                list.Add(ip);
            }

            if (list.Count == 0) return KnownFallback(log);
            log($"[discord] DoH 返回 {list.Count} 个 anycast 地址");
            return list.Take(6).ToArray();
        }
        catch (Exception ex)
        {
            log($"[discord] DoH 解析失败: {ex.Message}");
            return KnownFallback(log);
        }
    }

    private static bool IsDiscordAnycast(System.Net.IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 && bytes[0] == CloudflareFirstOctet[0] && bytes[1] == CloudflareSecondOctet;
    }

    private static string[] KnownFallback(Action<string> log)
    {
        log($"[discord] DoH 结果不可用（疑似投毒），改用内置 anycast 地址 {KnownAnycast.Length} 个");
        return KnownAnycast;
    }

    private static long ProbeSize(Uri uri, string[] addresses, Action<string> log)
    {
        foreach (var address in addresses)
        {
            try
            {
                var (status, headers, _) = Request(uri, address, 0, 0);
                if (status is not (200 or 206)) continue;

                if (headers.TryGetValue("content-range", out var range))
                {
                    var slash = range.LastIndexOf('/');
                    if (slash >= 0 && long.TryParse(range[(slash + 1)..].Trim(), out var total) && total > 0)
                        return total;
                }

                if (headers.TryGetValue("content-length", out var length) &&
                    long.TryParse(length.Trim(), out var size) && size > 0)
                    return size;
            }
            catch (Exception ex)
            {
                log($"[discord] {address} 探测失败: {ex.Message}");
            }
        }

        return -1;
    }

    private static byte[] FetchRange(Uri uri, string[] addresses, long from, long to, Action<string> log)
    {
        Exception? last = null;
        foreach (var address in addresses)
        {
            try
            {
                var (status, _, body) = Request(uri, address, from, to);
                if (status is not (200 or 206)) throw new InvalidOperationException($"HTTP {status}");

                var expected = (int)(to - from + 1);
                if (body.Length != expected)
                    throw new InvalidOperationException($"长度不符 {body.Length} != {expected}");

                return body;
            }
            catch (Exception ex)
            {
                last = ex;
                log($"[discord] {address} 分块 {from}-{to} 失败: {ex.Message}");
            }
        }

        throw last ?? new IOException("所有地址都失败");
    }

    /// <summary>One HTTP/1.1 request over a fresh empty-SNI TLS connection to <paramref name="address"/>.</summary>
    private static (int status, Dictionary<string, string> headers, byte[] body) Request(
        Uri uri, string address, long from, long to)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var client = new TcpClient();
        if (!client.ConnectAsync(address, 443).Wait(TimeSpan.FromSeconds(8)))
            throw new TimeoutException("连接超时");

        using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false, ValidateCertificate);
        // empty targetHost: no SNI is sent, which is exactly what gets past the block
        ssl.AuthenticateAsClient(string.Empty);

        var request = new StringBuilder()
            .Append("GET ").Append(uri.PathAndQuery).Append(" HTTP/1.1\r\n")
            .Append("Host: ").Append(uri.Host).Append("\r\n")
            .Append("User-Agent: PortableLethe/0.1\r\n")
            .Append("Accept: */*\r\n")
            .Append("Range: bytes=").Append(from).Append('-').Append(to).Append("\r\n")
            .Append("Connection: close\r\n\r\n")
            .ToString();

        var payload = Encoding.ASCII.GetBytes(request);
        ssl.Write(payload, 0, payload.Length);
        ssl.Flush();

        var buffer = new MemoryStream();
        var chunk = new byte[1 << 16];
        int read;
        while ((read = ssl.Read(chunk, 0, chunk.Length)) > 0) buffer.Write(chunk, 0, read);

        var raw = buffer.ToArray();
        var split = FindHeaderEnd(raw);
        if (split < 0) throw new IOException("响应头不完整");

        var head = Encoding.ASCII.GetString(raw, 0, split);
        var lines = head.Split("\r\n");
        var statusText = lines[0];
        var status = statusText.Contains(' ') && int.TryParse(statusText.Split(' ')[1], out var code) ? code : 0;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
        }

        var bodyLength = raw.Length - (split + 4);
        var body = new byte[bodyLength];
        Array.Copy(raw, split + 4, body, 0, bodyLength);
        return (status, headers, body);
    }

    private static int FindHeaderEnd(byte[] data)
    {
        for (var i = 0; i + 3 < data.Length; i++)
        {
            if (data[i] == 13 && data[i + 1] == 10 && data[i + 2] == 13 && data[i + 3] == 10) return i;
        }

        return -1;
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
}
