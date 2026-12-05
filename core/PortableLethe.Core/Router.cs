using System.Text.Json;

namespace PortableLethe.Core;

/// <summary>One way of reaching GitHub: an acceleration prefix, or the empty prefix for direct.</summary>
public sealed class RouteCandidate
{
    public string Prefix { get; init; } = "";
    public string Label { get; init; } = "direct";

    public bool IsDirect => Prefix.Length == 0;

    /// <summary>Only GitHub hosts are accelerated, and only over https; everything else is direct.</summary>
    public string Wrap(string url)
    {
        if (Prefix.Length == 0) return url;
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return url;
        if (!Router.IsGitHubUrl(url)) return url;
        return Prefix + url;
    }

    public override string ToString() => Label;

    // identity is the prefix: the same channel rebuilt from config or from the cache must
    // compare equal, otherwise a cached plan quietly doubles every entry
    public override bool Equals(object? obj) =>
        obj is RouteCandidate other &&
        string.Equals(Prefix, other.Prefix, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(Prefix);
}

/// <summary>One fetch attempt: the candidate that produced <paramref name="Url"/>.</summary>
public readonly record struct RouteTarget(RouteCandidate Candidate, string Url);

/// <summary>
/// The ordered list of ways to fetch something, plus why it was ordered that way.
///
/// There is deliberately no single "the route": every caller walks the candidates and moves on
/// when one fails, so a wrong country guess costs seconds instead of a failed launch.
/// </summary>
public sealed class RoutePlan
{
    public IReadOnlyList<RouteCandidate> Candidates { get; init; } = Array.Empty<RouteCandidate>();
    public string Label { get; init; } = "direct";
    public string Reason { get; init; } = "";
    public string? Country { get; init; }
    public string? CountrySource { get; init; }

    /// <summary>False for <c>AccelMode=direct</c>: the user asked for no third-party hop at all.</summary>
    public bool Probe { get; init; } = true;

    public bool IsChina => string.Equals(Country, "CN", StringComparison.OrdinalIgnoreCase);

    /// <summary>Candidate URLs for <paramref name="url"/>, in order, without duplicates.</summary>
    public IReadOnlyList<string> Urls(string url) => Targets(url).Select(t => t.Url).ToList();

    /// <summary>
    /// Candidate URL + the candidate that produced it, in order, without duplicates. Callers
    /// use this so a failure can be attributed to the exact channel that failed.
    /// </summary>
    public IReadOnlyList<RouteTarget> Targets(string url)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<RouteTarget>(Candidates.Count);
        foreach (var candidate in Candidates)
        {
            var wrapped = candidate.Wrap(url);
            if (seen.Add(wrapped)) list.Add(new RouteTarget(candidate, wrapped));
        }

        return list;
    }

    public RoutePlan With(IReadOnlyList<RouteCandidate> candidates, string label, string reason) => new()
    {
        Candidates = candidates,
        Label = label,
        Reason = reason,
        Country = Country,
        CountrySource = CountrySource,
        Probe = Probe,
    };
}

/// <summary>
/// Chooses how to reach GitHub, then proves the choice before trusting it.
///
/// History matters here: the previous implementation raced HEAD requests against
/// <c>github.com/favicon.ico</c> and cached the winner for six hours. That measured
/// time-to-first-byte of a tiny object, which is the one thing a reset-after-1MB connection
/// does perfectly — so a mainland user was pinned to a direct GitHub connection that could
/// never finish a 17 MB release asset (docs/06-选路失败复盘.md has the full post-mortem).
///
/// The rules now:
/// <list type="number">
/// <item>egress country decides the <b>starting order</b> only (China/unknown → mirror first);
/// sources are probed concurrently and a single answer is enough;</item>
/// <item>before a large download the candidates are tested against the <b>real asset</b> with a
/// ranged GET of a few hundred kilobytes (<see cref="Http.ProbeAsync"/>), and only a candidate
/// that actually delivers bytes keeps its place at the front;</item>
/// <item>a failure anywhere demotes that candidate for the rest of the process and wipes the
/// cache, so the next launch re-probes instead of repeating the mistake for hours.</item>
/// </list>
/// </summary>
public static class Router
{
    private const int CacheVersion = 2;

    private static string RouteCacheFile => Path.Combine(Paths.StateDir, "route.json");
    private static string ProbeCacheFile => Path.Combine(Paths.StateDir, "probe.json");

    private static readonly object Gate = new();

    /// <summary>Prefixes that already failed this process; they are pushed to the back.</summary>
    private static readonly HashSet<string> FailedPrefixes = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public static bool IsGitHubUrl(string url) =>
        url.Contains("://github.com/", StringComparison.OrdinalIgnoreCase)
        || url.Contains("://objects.githubusercontent.com/", StringComparison.OrdinalIgnoreCase)
        || url.Contains("://raw.githubusercontent.com/", StringComparison.OrdinalIgnoreCase)
        || url.Contains("://gist.githubusercontent.com/", StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ resolve

    public static async Task<RoutePlan> ResolveAsync(LauncherConfig cfg, CancellationToken ct)
    {
        var mode = (cfg.AccelMode ?? "auto").Trim().ToLowerInvariant();
        var prefixes = Prefixes(cfg);

        if (mode == "direct")
        {
            return new RoutePlan
            {
                Candidates = new[] { Direct },
                Label = "direct (config)",
                Reason = "AccelMode=direct：按配置完全不使用加速前缀",
                Probe = false,
            };
        }

        if (mode == "proxy")
        {
            var forced = prefixes.Select(AsCandidate).Append(Direct).ToArray();
            return new RoutePlan
            {
                Candidates = forced,
                Label = $"proxy (config) {prefixes.FirstOrDefault() ?? "（未配置前缀）"}",
                Reason = "AccelMode=proxy：按配置强制先走加速前缀",
            };
        }

        if (TryReadRouteCache(cfg, out var cached))
        {
            Log.Info($"沿用缓存的下载通道: {cached.Label}");
            return cached;
        }

        var verdict = await GeoProbe
            .DetectAsync(cfg.GeoEndpoints, TimeSpan.FromSeconds(Math.Max(1, cfg.GeoTimeoutSeconds)), ct)
            .ConfigureAwait(false);

        Log.Info(verdict.Country is null
            ? $"出口 IP 归属: 未知（{verdict.Detail}）"
            : $"出口 IP 归属: {verdict.Country}（{HostOf(verdict.Source)}，{verdict.Detail}）");

        // China and "unknown" both start with the mirror. Unknown used to start with direct,
        // which meant the worse the network (i.e. the more the probe failed), the more surely we
        // picked the channel that cannot deliver the file.
        var mirrorFirst = verdict.Country is null || string.Equals(verdict.Country, "CN", StringComparison.OrdinalIgnoreCase);

        var candidates = new List<RouteCandidate>();
        if (mirrorFirst) candidates.AddRange(prefixes.Select(AsCandidate));
        candidates.Add(Direct);
        if (!mirrorFirst) candidates.AddRange(prefixes.Select(AsCandidate));

        var china = string.Equals(verdict.Country, "CN", StringComparison.OrdinalIgnoreCase);
        var plan = new RoutePlan
        {
            Candidates = candidates,
            Country = verdict.Country,
            CountrySource = verdict.Source,
            Label = china ? "proxy (CN)"
                : verdict.Country is null ? "镜像优先（归属未知）"
                : $"direct ({verdict.Country})",
            Reason = china
                ? "归属 CN → 镜像优先"
                : verdict.Country is null
                    ? "归属探测无结论 → 镜像优先（能力探测再定）"
                    : $"归属 {verdict.Country} → 直连优先",
        };

        WriteRouteCache(plan);
        return plan;
    }

    // ------------------------------------------------------------------ capability

    /// <summary>
    /// Tests every candidate against <paramref name="assetUrl"/> and puts the ones that really
    /// deliver bytes in front (fastest first). Candidates that fail stay in the list as a last
    /// resort — a probe is evidence, not a verdict.
    /// </summary>
    public static async Task<RoutePlan> RankForAsync(RoutePlan plan, LauncherConfig cfg, string assetUrl,
                                                     CancellationToken ct)
    {
        if (!plan.Probe || !IsGitHubUrl(assetUrl)) return plan;

        if (TryReadProbeCache(assetUrl, cfg, out var cachedOrder, out var cachedDetail))
        {
            var fromCache = Reorder(plan, cachedOrder);
            Log.Info($"沿用探测结果: {cachedDetail}");
            return plan.With(fromCache, plan.Label, plan.Reason);
        }

        var bytes = Math.Clamp(cfg.ProbeBytes, 1024, 1 << 20);
        var deadline = TimeSpan.FromSeconds(Math.Clamp(cfg.ProbeDeadlineSeconds, 1, 60));

        var probes = plan.Candidates
            .Select(candidate => (candidate, task: Http.ProbeAsync(candidate.Wrap(assetUrl), bytes, deadline, ct)))
            .ToArray();
        var results = await Task.WhenAll(probes.Select(p => p.task)).ConfigureAwait(false);

        var deliverable = new List<RouteCandidate>();
        var elapsed = new Dictionary<string, TimeSpan>(StringComparer.OrdinalIgnoreCase);
        var fallback = new List<RouteCandidate>();
        var detail = new List<string>();

        for (var i = 0; i < probes.Length; i++)
        {
            var candidate = probes[i].candidate;
            var result = results[i];
            Log.Info($"探测 {candidate.Label}: {result.Describe()}");
            detail.Add($"{candidate.Label}={result.Describe()}");

            if (result.Ok && !IsFailed(candidate.Prefix))
            {
                deliverable.Add(candidate);
                elapsed[candidate.Prefix] = result.Elapsed;
            }
            else
            {
                fallback.Add(candidate);
            }
        }

        // a candidate that really delivered bytes goes first (fastest first); the rest keep
        // their heuristic order behind it as a last resort
        var ordered = deliverable
            .OrderBy(c => elapsed[c.Prefix])
            .Concat(fallback)
            .Distinct()
            .ToList();
        if (ordered.Count == 0) ordered = plan.Candidates.ToList();

        Log.Info($"下载顺序: {string.Join(" > ", ordered.Select(c => c.Label))}");

        WriteProbeCache(assetUrl, cfg, ordered.Select(c => c.Prefix).ToList(), string.Join("; ", detail));
        return plan.With(ordered, plan.Label, plan.Reason);
    }

    // ------------------------------------------------------------------ failures

    /// <summary>
    /// Records that a candidate failed to deliver. The prefix is demoted for the rest of this
    /// process and the caches are dropped, so the next launch starts from evidence again instead
    /// of repeating a stale decision. (The old code had an Invalidate method nobody called.)
    /// </summary>
    public static void ReportFailure(string prefix)
    {
        lock (Gate) FailedPrefixes.Add(prefix ?? "");
        var label = string.IsNullOrEmpty(prefix) ? "direct" : prefix;
        Log.Warn($"通道失败已记录: {label}（下次启动重新探测）");
        InvalidateCaches();
    }

    public static bool IsFailed(string prefix)
    {
        lock (Gate) return FailedPrefixes.Contains(prefix ?? "");
    }

    public static void InvalidateCaches()
    {
        try { if (File.Exists(RouteCacheFile)) File.Delete(RouteCacheFile); } catch { }
        try { if (File.Exists(ProbeCacheFile)) File.Delete(ProbeCacheFile); } catch { }
    }

    /// <summary>Kept for callers that only know the wrapped URL.</summary>
    public static void InvalidateCache() => InvalidateCaches();

    // ------------------------------------------------------------------ helpers

    private static readonly RouteCandidate Direct = new() { Prefix = "", Label = "direct" };

    private static List<string> Prefixes(LauncherConfig cfg) =>
        (cfg.AccelPrefixes ?? new List<string>())
        .Where(p => !string.IsNullOrWhiteSpace(p))
        .Select(p => p.Trim())
        .ToList();

    private static RouteCandidate AsCandidate(string prefix) => new()
    {
        Prefix = prefix,
        Label = HostOf(prefix) ?? prefix,
    };

    private static string? HostOf(string? url) =>
        Uri.TryCreate(url ?? "", UriKind.Absolute, out var uri) ? uri.Host : url;

    private static List<RouteCandidate> Reorder(RoutePlan plan, IReadOnlyList<string> prefixes)
    {
        var ordered = new List<RouteCandidate>(plan.Candidates.Count);
        foreach (var prefix in prefixes)
        {
            var match = plan.Candidates.FirstOrDefault(
                c => string.Equals(c.Prefix, prefix, StringComparison.OrdinalIgnoreCase));
            if (match is not null && !ordered.Contains(match)) ordered.Add(match);
        }

        foreach (var candidate in plan.Candidates)
            if (!ordered.Contains(candidate)) ordered.Add(candidate);

        // a prefix that failed this process never gets its old place back
        return ordered.OrderBy(c => IsFailed(c.Prefix) ? 1 : 0).ToList();
    }

    // ------------------------------------------------------------------ route cache

    private sealed class RouteCache
    {
        public int Version { get; set; }
        public DateTime At { get; set; }
        public string? Country { get; set; }
        public string? CountrySource { get; set; }
        public string Label { get; set; } = "";
        public string Reason { get; set; } = "";
        public List<string> Order { get; set; } = new();
    }

    private static bool TryReadRouteCache(LauncherConfig cfg, out RoutePlan plan)
    {
        plan = new RoutePlan();
        try
        {
            if (!File.Exists(RouteCacheFile)) return false;
            var cache = JsonSerializer.Deserialize<RouteCache>(File.ReadAllText(RouteCacheFile), Json);
            if (cache is null || cache.Version != CacheVersion) return false;
            if (DateTime.UtcNow - cache.At > TimeSpan.FromMinutes(Math.Max(1, cfg.RouteCacheMinutes))) return false;

            var candidates = new List<RouteCandidate>();
            foreach (var prefix in cache.Order)
            {
                if (prefix.Length == 0)
                {
                    if (!candidates.Contains(Direct)) candidates.Add(Direct);
                    continue;
                }

                var match = Prefixes(cfg)
                    .FirstOrDefault(p => string.Equals(p, prefix, StringComparison.OrdinalIgnoreCase));
                if (match is null) continue;
                var candidate = AsCandidate(match);
                if (!candidates.Contains(candidate)) candidates.Add(candidate);
            }

            foreach (var prefix in Prefixes(cfg))
            {
                var candidate = AsCandidate(prefix);
                if (!candidates.Contains(candidate)) candidates.Add(candidate);
            }

            if (!candidates.Contains(Direct)) candidates.Add(Direct);

            plan = new RoutePlan
            {
                Candidates = candidates.OrderBy(c => IsFailed(c.Prefix) ? 1 : 0).ToList(),
                Label = cache.Label,
                Reason = cache.Reason,
                Country = cache.Country,
                CountrySource = cache.CountrySource,
            };
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteRouteCache(RoutePlan plan)
    {
        try
        {
            Directory.CreateDirectory(Paths.StateDir);
            var payload = new RouteCache
            {
                Version = CacheVersion,
                At = DateTime.UtcNow,
                Country = plan.Country,
                CountrySource = plan.CountrySource,
                Label = plan.Label,
                Reason = plan.Reason,
                Order = plan.Candidates.Select(c => c.Prefix).ToList(),
            };
            File.WriteAllText(RouteCacheFile, JsonSerializer.Serialize(payload, Json));
        }
        catch (Exception ex)
        {
            Log.Warn($"写 route 缓存失败: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ probe cache

    private sealed class ProbeCacheEntry
    {
        public DateTime At { get; set; }
        public int Bytes { get; set; }
        public int DeadlineSeconds { get; set; }
        public List<string> Order { get; set; } = new();
        public string Detail { get; set; } = "";
    }

    private static bool TryReadProbeCache(string assetUrl, LauncherConfig cfg, out List<string> order,
                                          out string detail)
    {
        order = new List<string>();
        detail = "";
        try
        {
            if (!File.Exists(ProbeCacheFile)) return false;
            var all = JsonSerializer.Deserialize<Dictionary<string, ProbeCacheEntry>>(
                File.ReadAllText(ProbeCacheFile), Json);
            if (all is null || !all.TryGetValue(assetUrl, out var entry)) return false;
            if (DateTime.UtcNow - entry.At > TimeSpan.FromMinutes(Math.Max(1, cfg.RouteCacheMinutes))) return false;

            // a result measured with different probe parameters is not comparable: ignore it
            if (entry.Bytes != Math.Clamp(cfg.ProbeBytes, 1024, 1 << 20) ||
                entry.DeadlineSeconds != Math.Clamp(cfg.ProbeDeadlineSeconds, 1, 60)) return false;
            if (entry.Order.Any(IsFailed)) return false;

            order = entry.Order;
            detail = entry.Detail;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteProbeCache(string assetUrl, LauncherConfig cfg, List<string> order, string detail)
    {
        try
        {
            Directory.CreateDirectory(Paths.StateDir);
            var all = new Dictionary<string, ProbeCacheEntry>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(ProbeCacheFile))
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, ProbeCacheEntry>>(
                    File.ReadAllText(ProbeCacheFile), Json);
                if (parsed is not null)
                    foreach (var pair in parsed) all[pair.Key] = pair.Value;
            }

            // keep the file small: drop entries older than a day
            foreach (var stale in all.Where(p => DateTime.UtcNow - p.Value.At > TimeSpan.FromDays(1))
                                     .Select(p => p.Key).ToList())
                all.Remove(stale);

            all[assetUrl] = new ProbeCacheEntry
            {
                At = DateTime.UtcNow,
                Bytes = Math.Clamp(cfg.ProbeBytes, 1024, 1 << 20),
                DeadlineSeconds = Math.Clamp(cfg.ProbeDeadlineSeconds, 1, 60),
                Order = order,
                Detail = detail,
            };
            File.WriteAllText(ProbeCacheFile, JsonSerializer.Serialize(all, Json));
        }
        catch (Exception ex)
        {
            Log.Warn($"写 probe 缓存失败: {ex.Message}");
        }
    }
}
