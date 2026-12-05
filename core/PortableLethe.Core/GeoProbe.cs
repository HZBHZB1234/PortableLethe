using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PortableLethe.Core;

/// <summary>What the egress probe concluded, and from where (for the log and the settings page).</summary>
public sealed record GeoVerdict(string? Country, string? Source, string Detail)
{
    public static GeoVerdict Unknown(string detail) => new(null, null, detail);

    public bool IsChina => string.Equals(Country, "CN", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Finds the machine's egress country, used only to <b>order</b> download candidates.
///
/// Rules, deliberately simple:
/// <list type="bullet">
/// <item>all sources are started at once and the <b>first usable answer wins</b> — a single
/// source is enough, there is no quorum and no confidence scoring;</item>
/// <item>a source that answers with something unusable (4xx, garbage) is skipped, not treated
/// as "country unknown";</item>
/// <item>one source is domestic (<c>myip.ipip.net</c>), which is reachable from mainland China
/// precisely when the overseas ones are not — the old pool was 100% overseas, so the worse the
/// network, the less it learned;</item>
/// <item>when a source reports an IP but no usable country, the embedded <see cref="ChnRoute"/>
/// table decides CN vs. not-CN without any further request.</item>
/// </list>
/// Any failure here is harmless: the capability probe still picks a channel that demonstrably
/// delivers bytes (see <see cref="Http.ProbeAsync"/>).
/// </summary>
public static class GeoProbe
{
    private static readonly Regex Ipv4 = new(@"\b(\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3})\b",
                                             RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex TraceLoc = new(@"^loc=([A-Za-z]{2})\s*$",
                                                 RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly Regex PlainCode = new(@"^\s*([A-Za-z]{2})\s*$", RegexOptions.Compiled);

    /// <summary>Country names these endpoints like to return instead of a code.</summary>
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        // sub-country names first: a body like "中国 香港" must not answer CN
        ["hong kong"] = "HK", ["香港"] = "HK", ["macau"] = "MO", ["macao"] = "MO", ["澳门"] = "MO",
        ["taiwan"] = "TW", ["台湾"] = "TW",
        ["china"] = "CN", ["中国"] = "CN", ["中国大陆"] = "CN", ["prc"] = "CN",
        ["japan"] = "JP", ["日本"] = "JP", ["korea"] = "KR", ["south korea"] = "KR", ["韩国"] = "KR",
        ["singapore"] = "SG", ["新加坡"] = "SG", ["malaysia"] = "MY", ["thailand"] = "TH",
        ["vietnam"] = "VN", ["philippines"] = "PH", ["indonesia"] = "ID", ["india"] = "IN",
        ["united states"] = "US", ["united states of america"] = "US", ["usa"] = "US", ["美国"] = "US",
        ["canada"] = "CA", ["australia"] = "AU", ["united kingdom"] = "GB", ["uk"] = "GB",
        ["germany"] = "DE", ["france"] = "FR", ["netherlands"] = "NL", ["russia"] = "RU",
    };

    /// <summary>
    /// Probes <paramref name="endpoints"/> concurrently. Returns the first verdict that names a
    /// country, or <see cref="GeoVerdict.Unknown"/> when none did.
    /// </summary>
    public static async Task<GeoVerdict> DetectAsync(IReadOnlyList<string> endpoints,
                                                     TimeSpan perSourceTimeout,
                                                     CancellationToken ct)
    {
        var usable = endpoints?.Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e.Trim()).ToArray()
                     ?? Array.Empty<string>();
        if (usable.Length == 0) return GeoVerdict.Unknown("未配置归属探测端点");

        using var abort = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tasks = usable.Select(url => AskAsync(url, perSourceTimeout, abort.Token)).ToList();

        var failures = new List<string>();
        while (tasks.Count > 0)
        {
            var finished = await Task.WhenAny(tasks).ConfigureAwait(false);
            tasks.Remove(finished);
            var answer = await finished.ConfigureAwait(false);

            if (answer.Country is { Length: > 0 })
            {
                abort.Cancel();
                return new GeoVerdict(answer.Country, answer.Url, answer.Detail);
            }

            failures.Add($"{Short(answer.Url)}: {answer.Detail}");
        }

        return GeoVerdict.Unknown(string.Join("; ", failures));
    }

    private sealed record Answer(string Url, string? Country, string Detail);

    private static async Task<Answer> AskAsync(string url, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            var body = await Http.GetStringAsync(url, cts.Token).ConfigureAwait(false);
            var (country, detail) = Classify(body);
            return new Answer(url, country, detail);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new Answer(url, null, $"超时 {timeout.TotalSeconds:F1}s");
        }
        catch (Exception ex)
        {
            return new Answer(url, null, ex.Message);
        }
    }

    /// <summary>Turns a response body into a country code. Pure, so it is easy to test.</summary>
    public static (string? country, string detail) Classify(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return (null, "空响应");

        var text = body.Trim();

        // 1) JSON with a country field (api.country.is, ipwho.is, ip.sb, generic services)
        if (text.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    foreach (var key in new[] { "country_code", "countryCode", "country", "loc" })
                    {
                        if (!root.TryGetProperty(key, out var value) ||
                            value.ValueKind != JsonValueKind.String) continue;
                        var code = Normalize(value.GetString());
                        if (code is not null) return (code, $"字段 {key}");
                    }
                }
            }
            catch (JsonException)
            {
                // not JSON after all: fall through to the text heuristics
            }
        }

        // 2) cloudflare cdn-cgi/trace style key=value body
        var trace = TraceLoc.Match(text);
        if (trace.Success) return (trace.Groups[1].Value.ToUpperInvariant(), "字段 loc");

        // 3) a bare two-letter code (ipinfo.io/country)
        var plain = PlainCode.Match(text);
        if (plain.Success) return (plain.Groups[1].Value.ToUpperInvariant(), "纯文本国家码");

        // 4) a Chinese/English country name (myip.ipip.net, ifconfig.co)
        foreach (var (name, code) in Names)
            if (text.Contains(name, StringComparison.OrdinalIgnoreCase))
                return (code, $"国家名 “{name}”");

        // 5) last resort: take the IP out of the body and ask the offline CN table
        var ip = FirstIpv4(text);
        if (ip is not null)
        {
            var inChina = ChnRoute.Contains(ip);
            return (inChina ? "CN" : null, inChina
                ? $"{ip} 命中内置 CN 路由表"
                : $"{ip} 不在内置 CN 路由表内（无法据此判定国家）");
        }

        return (null, "无法解析");
    }

    private static string? Normalize(string? value)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0) return null;
        if (text.Length == 2 && text.All(char.IsLetter)) return text.ToUpperInvariant();
        return Names.TryGetValue(text, out var code) ? code : null;
    }

    private static string? FirstIpv4(string text)
    {
        foreach (Match match in Ipv4.Matches(text))
        {
            if (IPAddress.TryParse(match.Groups[1].Value, out var address)) return address.ToString();
        }

        return null;
    }

    private static string Short(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url;
    }
}
