using System.Diagnostics;
using System.Text.Json;

namespace LimbusPrivate.Core;

/// <summary>Which prefix to put in front of GitHub URLs ("" = direct).</summary>
public sealed class Route
{
    public string Prefix { get; init; } = "";
    public string Label { get; init; } = "direct";

    /// <summary>Only GitHub hosts are accelerated; other downloads go direct.</summary>
    public string Wrap(string url)
    {
        if (Prefix.Length == 0) return url;
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return url;
        var isGitHub = url.Contains("://github.com/", StringComparison.OrdinalIgnoreCase)
                       || url.Contains("://objects.githubusercontent.com/", StringComparison.OrdinalIgnoreCase)
                       || url.Contains("://raw.githubusercontent.com/", StringComparison.OrdinalIgnoreCase)
                       || url.Contains("://gist.githubusercontent.com/", StringComparison.OrdinalIgnoreCase);
        return isGitHub ? Prefix + url : url;
    }
}

/// <summary>
/// Decides whether to reach GitHub directly or through an acceleration prefix.
/// Primary signal: the machine's egress country. Fallback: measured latency.
/// Result is cached for a few hours so startup stays fast.
/// </summary>
public static class Router
{
    private static readonly string CacheFile = Path.Combine(Paths.StateDir, "route.json");
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(6);

    private const string LatencyTarget = "https://github.com/favicon.ico";

    private static readonly string[] GeoEndpoints =
    {
        "https://api.ip.sb/geoip",
        "https://ipapi.co/json/",
        "http://ip-api.com/json/?fields=countryCode",
    };

    public static async Task<Route> ResolveAsync(LauncherConfig cfg, CancellationToken ct)
    {
        if (string.Equals(cfg.AccelMode, "direct", StringComparison.OrdinalIgnoreCase))
            return new Route { Prefix = "", Label = "direct (config)" };

        if (string.Equals(cfg.AccelMode, "proxy", StringComparison.OrdinalIgnoreCase))
        {
            var forced = cfg.AccelPrefixes.FirstOrDefault() ?? "";
            return new Route { Prefix = forced, Label = $"proxy (config) {forced}" };
        }

        if (TryReadCache(out var cached)) return cached;

        var country = await DetectCountryAsync(ct).ConfigureAwait(false);
        Log.Info($"出口 IP 归属: {country ?? "未知"}");

        Route route;
        if (country == "CN")
        {
            route = new Route { Prefix = cfg.AccelPrefixes.FirstOrDefault() ?? "", Label = "proxy (CN)" };
        }
        else if (country is null)
        {
            route = await PickByLatencyAsync(cfg, ct).ConfigureAwait(false);
        }
        else
        {
            route = new Route { Prefix = "", Label = $"direct ({country})" };
        }

        WriteCache(route);
        return route;
    }

    private static async Task<string?> DetectCountryAsync(CancellationToken ct)
    {
        foreach (var endpoint in GeoEndpoints)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(6));
                var json = await Http.GetStringAsync(endpoint, timeout.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                foreach (var key in new[] { "country_code", "countryCode", "country" })
                {
                    if (root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
                    {
                        var code = value.GetString();
                        if (string.IsNullOrWhiteSpace(code)) continue;
                        return code!.Trim().ToUpperInvariant();
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"出口 IP 探测失败 ({endpoint}): {ex.Message}");
            }
        }

        return null;
    }

    private static async Task<Route> PickByLatencyAsync(LauncherConfig cfg, CancellationToken ct)
    {
        var direct = await MeasureAsync(LatencyTarget, ct).ConfigureAwait(false);
        Log.Info($"直连 GitHub 延迟: {Describe(direct)}");

        var bestPrefix = "";
        var best = direct;
        foreach (var prefix in cfg.AccelPrefixes)
        {
            var latency = await MeasureAsync(prefix + LatencyTarget, ct).ConfigureAwait(false);
            Log.Info($"加速 {prefix} 延迟: {Describe(latency)}");
            if (latency < best)
            {
                best = latency;
                bestPrefix = prefix;
            }
        }

        var label = bestPrefix.Length == 0 ? "direct (latency)" : $"proxy (latency) {bestPrefix}";
        return new Route { Prefix = bestPrefix, Label = label };
    }

    private static async Task<TimeSpan> MeasureAsync(string url, CancellationToken ct)
    {
        var best = TimeSpan.MaxValue;
        for (var i = 0; i < 2; i++)
        {
            var sw = Stopwatch.StartNew();
            var latency = await Http.LatencyAsync(url, ct).ConfigureAwait(false);
            sw.Stop();
            if (latency == TimeSpan.MaxValue) return TimeSpan.MaxValue;
            if (latency < best) best = latency;
        }
        return best;
    }

    private static string Describe(TimeSpan span) =>
        span == TimeSpan.MaxValue ? "不可达" : $"{span.TotalMilliseconds:F0} ms";

    private static bool TryReadCache(out Route route)
    {
        route = new Route();
        try
        {
            if (!File.Exists(CacheFile)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(CacheFile));
            var at = doc.RootElement.GetProperty("at").GetDateTime();
            if (DateTime.UtcNow - at > CacheTtl) return false;
            route = new Route
            {
                Prefix = doc.RootElement.GetProperty("prefix").GetString() ?? "",
                Label = doc.RootElement.GetProperty("label").GetString() ?? "cache",
            };
            Log.Info($"沿用缓存的下载通道: {route.Label}");
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteCache(Route route)
    {
        try
        {
            File.WriteAllText(CacheFile, JsonSerializer.Serialize(new
            {
                prefix = route.Prefix,
                label = route.Label,
                at = DateTime.UtcNow,
            }));
        }
        catch (Exception ex)
        {
            Log.Warn($"写 route 缓存失败: {ex.Message}");
        }
    }

    /// <summary>Drops the cache so the next boot re-probes (used after repeated failures).</summary>
    public static void InvalidateCache()
    {
        try { if (File.Exists(CacheFile)) File.Delete(CacheFile); } catch { }
    }
}
