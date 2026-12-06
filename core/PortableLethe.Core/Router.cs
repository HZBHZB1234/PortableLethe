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
/// Decides how to reach GitHub in two deliberately separate stages, because they cost very
/// different amounts and happen at very different rates.
///
/// <b>Stage 1 — the manifest</b> (<see cref="ManifestCandidates"/>). A release manifest is a
/// couple hundred bytes and most launches do not need an update, so this is pure configuration:
/// direct first, then the configured prefixes (a "proxy" mode puts the prefixes first, and
/// "direct" never uses them). No probing, no country lookup, no state. If it fails everywhere the
/// launch carries on with the installed version — that is the same fallback the native framework
/// updater has always used.
///
/// <b>Stage 2 — a real download</b> (<see cref="GeoAsync"/> + <see cref="PlanFor"/> +
/// <see cref="RankForAsync"/>). Only reached when the manifest says an update is actually needed.
/// The egress country is fetched lazily (6 h cache, one source is enough, and <c>direct</c>/
/// <c>proxy</c> modes skip it entirely because their order is already explicit), and it only
/// decides the *starting order*. What actually decides is a ranged 256 KB GET against the real
/// asset, which is the one measurement that distinguishes "GitHub answers" from "GitHub dies
/// after 1 MB" (docs/06-选路失败复盘.md).
///
/// Consequence: a normal launch costs one request, an update costs one probe round, and the
/// country lookup is a six-hourly diagnostic that never blocks anything.
/// </summary>
public static class Router
{
    private const int GeoCacheVersion = 3;

    private static string GeoCacheFile => Path.Combine(Paths.StateDir, "geo.json");
    private static string ProbeCacheFile => Path.Combine(Paths.StateDir, "probe.json");

    /// <summary>Cache file of the old single-route design; removed on sight.</summary>
    private static string LegacyRouteCacheFile => Path.Combine(Paths.StateDir, "route.json");

    private static readonly object Gate = new();

    /// <summary>Prefixes that already failed this process; they are pushed to the back.</summary>
    private static readonly HashSet<string> FailedPrefixes = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly RouteCandidate Direct = new() { Prefix = "", Label = "direct" };

    public static bool IsGitHubUrl(string url) =>
        url.Contains("://github.com/", StringComparison.OrdinalIgnoreCase)
        || url.Contains("://objects.githubusercontent.com/", StringComparison.OrdinalIgnoreCase)
        || url.Contains("://raw.githubusercontent.com/", StringComparison.OrdinalIgnoreCase)
        || url.Contains("://gist.githubusercontent.com/", StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ stage 1: manifest

    /// <summary>
    /// Candidate order for the (tiny, frequent, cheap) manifest fetch. Pure: same inputs, same
    /// list — which is what makes it testable without a network.
    ///
    /// <paramref name="rememberedPrefix"/> is the channel that served the manifest last time
    /// (see <see cref="NoteManifestSuccess"/>): it goes first when it is still configured, so a
    /// mainland machine reaches the mirror directly instead of paying a direct-connection stall
    /// on every launch.
    /// </summary>
    public static IReadOnlyList<RouteCandidate> ManifestCandidates(LauncherConfig cfg,
                                                                   string? rememberedPrefix = null)
    {
        var mode = Mode(cfg);
        var prefixes = Prefixes(cfg);
        var list = new List<RouteCandidate>();

        if (mode == "direct")
        {
            list.Add(Direct);
            return list;
        }

        if (mode == "proxy")
        {
            // "always accelerate", but a dead prefix list must not wedge the launch: direct is
            // still the last resort (it is only reached after every prefix failed)
            foreach (var prefix in prefixes) Add(list, prefix);
            Add(list, null);
            return list;
        }

        var remembered = (rememberedPrefix ?? "").Trim();
        if (remembered.Length > 0 && prefixes.Any(p => Same(p, remembered)))
            Add(list, remembered);

        Add(list, null);
        foreach (var prefix in prefixes) Add(list, prefix);
        return list;

        void Add(List<RouteCandidate> target, string? prefix)
        {
            var candidate = AsCandidate(prefix);
            if (!target.Contains(candidate)) target.Add(candidate);
        }
    }

    // ------------------------------------------------------------------ stage 2: egress country

    /// <summary>
    /// Egress country, lazily and at most once per <see cref="LauncherConfig.GeoCacheMinutes"/>.
    /// Never called for <c>direct</c>/<c>proxy</c> mode (their order is explicit) and never called
    /// unless an update is really going to be downloaded.
    /// </summary>
    public static async Task<GeoVerdict?> GeoAsync(LauncherConfig cfg, CancellationToken ct)
    {
        var mode = Mode(cfg);
        if (mode == "direct" || mode == "proxy") return null;

        if (TryReadGeoCache(cfg, out var cached, out var age))
        {
            Log.Info($"沿用归属缓存: {(string.IsNullOrEmpty(cached.Country) ? "未知" : cached.Country)}" +
                     $"（{age.TotalMinutes:F0} 分钟前测得，{cfg.GeoCacheMinutes} 分钟内有效）");
            return cached;
        }

        var verdict = await GeoProbe
            .DetectAsync(cfg.GeoEndpoints, TimeSpan.FromSeconds(Math.Max(1, cfg.GeoTimeoutSeconds)), ct)
            .ConfigureAwait(false);

        Log.Info(verdict.Country is null
            ? $"出口 IP 归属: 未知（{verdict.Detail}）"
            : $"出口 IP 归属: {verdict.Country}（{HostOf(verdict.Source)}，{verdict.Detail}）");

        WriteGeoCache(cfg, verdict, keepManifestHint: true);
        return verdict;
    }

    // ------------------------------------------------------------------ stage 2: plan

    /// <summary>
    /// Turns a (possibly null) egress verdict into an ordered candidate list. The verdict only
    /// orders: China and "unknown" start with the mirrors (the old code started unknown with
    /// direct, which turned "the probe failed" into "use the channel that cannot work"), everyone
    /// else starts direct. Every plan keeps all candidates, so a wrong guess is a few seconds.
    /// </summary>
    public static RoutePlan PlanFor(LauncherConfig cfg, GeoVerdict? geo)
    {
        var mode = Mode(cfg);
        var prefixes = Prefixes(cfg).Select(p => AsCandidate(p)).ToList();

        var candidates = new List<RouteCandidate>();
        string label;
        string reason;
        var probe = true;

        if (mode == "direct")
        {
            candidates.Add(Direct);
            label = "direct (config)";
            reason = "AccelMode=direct：按配置完全不使用加速前缀";
            probe = false;
        }
        else if (mode == "proxy")
        {
            candidates.AddRange(prefixes);
            candidates.Add(Direct);
            label = $"proxy (config) {prefixes.FirstOrDefault()?.Label ?? "（未配置前缀）"}";
            reason = "AccelMode=proxy：按配置强制先走加速前缀";
        }
        else
        {
            var china = geo is not null && geo.IsChina;
            // unknown and China both start with the mirrors; the trailing OrderBy demotes any
            // prefix that already failed this process, so a broken mirror cannot pin the plan
            var mirrorFirst = geo is null || china;

            if (mirrorFirst) candidates.AddRange(prefixes);
            candidates.Add(Direct);
            if (!mirrorFirst) candidates.AddRange(prefixes);

            label = china ? "proxy (CN)"
                : geo?.Country is null ? "镜像优先（归属未知）"
                : $"direct ({geo.Country})";
            reason = china
                ? "归属 CN → 镜像优先"
                : geo?.Country is null
                    ? "归属未知 → 镜像优先（能力探测再定）"
                    : $"归属 {geo.Country} → 直连优先";
        }

        // a prefix that already failed this process does not get its old place back
        var ordered = candidates.Distinct().OrderBy(c => IsFailed(c.Prefix) ? 1 : 0).ToList();
        return new RoutePlan
        {
            Candidates = ordered,
            Label = label,
            Reason = reason,
            Country = geo?.Country,
            CountrySource = geo?.Source,
            Probe = probe,
        };
    }

    // ------------------------------------------------------------------ capability probe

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
        var fallback = new List<RouteCandidate>();
        var detail = new List<string>();

        for (var i = 0; i < probes.Length; i++)
        {
            var candidate = probes[i].candidate;
            var result = results[i];
            Log.Info($"探测 {candidate.Label}: {result.Describe()}");
            detail.Add($"{candidate.Label}={result.Describe()}");

            // The probe is a gate, not a race: a channel that cannot deliver its 256 KB is
            // dropped behind the others, but among the ones that can, the heuristic order wins.
            // Sorting by probe speed puts direct first whenever GitHub happens to be fast for
            // a quarter of a megabyte — which is precisely the state that dies later
            // (docs/06-选路失败复盘.md).
            if (result.Ok && !IsFailed(candidate.Prefix)) deliverable.Add(candidate);
            else fallback.Add(candidate);
        }

        var ordered = deliverable.Concat(fallback).Distinct().ToList();
        if (ordered.Count == 0) ordered = plan.Candidates.ToList();

        Log.Info($"下载顺序: {string.Join(" > ", ordered.Select(c => c.Label))}");

        WriteProbeCache(assetUrl, cfg, ordered.Select(c => c.Prefix).ToList(), string.Join("; ", detail));
        return plan.With(ordered, plan.Label, plan.Reason);
    }

    // ------------------------------------------------------------------ failures

    /// <summary>
    /// Records that a candidate failed to deliver. The prefix is demoted for the rest of this
    /// process and the probe cache is dropped, so the next launch starts from evidence again
    /// instead of repeating a stale decision. (The old code had an Invalidate method nobody
    /// called; the six-hour route cache is gone with it.)
    /// </summary>
    public static void ReportFailure(string prefix)
    {
        lock (Gate) FailedPrefixes.Add(prefix ?? "");
        var label = string.IsNullOrEmpty(prefix) ? "direct" : prefix;
        Log.Warn($"通道失败已记录: {label}（下次重新探测）");
        try { if (File.Exists(ProbeCacheFile)) File.Delete(ProbeCacheFile); } catch { }
    }

    private static bool IsFailed(string prefix)
    {
        lock (Gate) return FailedPrefixes.Contains(prefix ?? "");
    }

    /// <summary>Drops every cached decision (exposed for diagnostics/tests).</summary>
    public static void InvalidateCaches()
    {
        try { if (File.Exists(ProbeCacheFile)) File.Delete(ProbeCacheFile); } catch { }
        try { if (File.Exists(GeoCacheFile)) File.Delete(GeoCacheFile); } catch { }
    }

    public static void InvalidateCache() => InvalidateCaches();

    // ------------------------------------------------------------------ manifest memory

    /// <summary>
    /// The channel that last served the manifest (six hours), so a mainland machine keeps using
    /// the mirror that worked instead of stalling on a direct attempt at every launch.
    /// </summary>
    public static string? LastGoodManifestPrefix(LauncherConfig cfg)
    {
        try
        {
            var cache = ReadGeoCacheFile();
            if (cache is null) return null;
            if (!IsFresh(cache.ManifestAt, TimeSpan.FromMinutes(Math.Max(1, cfg.GeoCacheMinutes)), DateTime.UtcNow))
                return null;

            var prefix = cache.ManifestPrefix ?? "";
            if (prefix.Length == 0) return "";
            return Prefixes(cfg).Any(p => Same(p, prefix)) ? prefix : null;
        }
        catch
        {
            return null;
        }
    }

    public static void NoteManifestSuccess(LauncherConfig cfg, string prefix)
    {
        try
        {
            var cache = ReadGeoCacheFile() ?? NewGeoCache();
            cache.ManifestPrefix = prefix ?? "";
            cache.ManifestAt = DateTime.UtcNow;
            WriteGeoCacheFile(cache);
        }
        catch (Exception ex)
        {
            Log.Warn($"写清单通道缓存失败: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>True when <paramref name="at"/> is inside <paramref name="ttl"/> (clock-safe).</summary>
    public static bool IsFresh(DateTime at, TimeSpan ttl, DateTime now)
    {
        if (at == default) return false;
        var age = now - at;
        return age <= ttl; // a stamp from the future (clock change) is treated as fresh
    }

    private static string Mode(LauncherConfig cfg)
    {
        var mode = (cfg.AccelMode ?? "auto").Trim().ToLowerInvariant();
        return mode is "direct" or "proxy" ? mode : "auto";
    }

    private static List<string> Prefixes(LauncherConfig cfg) =>
        (cfg.AccelPrefixes ?? new List<string>())
        .Where(p => !string.IsNullOrWhiteSpace(p))
        .Select(p => p.Trim())
        .ToList();

    private static RouteCandidate AsCandidate(string? prefix) => new()
    {
        Prefix = (prefix ?? "").Trim(),
        Label = (prefix ?? "").Trim().Length == 0 ? "direct" : HostOf(prefix) ?? prefix!.Trim(),
    };

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string? HostOf(string? url) =>
        Uri.TryCreate(url ?? "", UriKind.Absolute, out var uri) ? uri.Host : url;

    private static List<RouteCandidate> Reorder(RoutePlan plan, IReadOnlyList<string> prefixes)
    {
        var ordered = new List<RouteCandidate>(plan.Candidates.Count);
        foreach (var prefix in prefixes)
        {
            var match = plan.Candidates.FirstOrDefault(c => Same(c.Prefix, prefix));
            if (match is not null && !ordered.Contains(match)) ordered.Add(match);
        }

        foreach (var candidate in plan.Candidates)
            if (!ordered.Contains(candidate)) ordered.Add(candidate);

        return ordered.OrderBy(c => IsFailed(c.Prefix) ? 1 : 0).ToList();
    }

    // ------------------------------------------------------------------ geo cache

    private sealed class GeoCache
    {
        public int Version { get; set; }
        public DateTime At { get; set; }
        public string? Country { get; set; }
        public string? Source { get; set; }
        public string? Detail { get; set; }
        public string? ManifestPrefix { get; set; }
        public DateTime ManifestAt { get; set; }
    }

    private static GeoCache NewGeoCache() => new() { Version = GeoCacheVersion };

    private static GeoCache? ReadGeoCacheFile()
    {
        // the pre-v3 single-route cache is meaningless now: one bad measurement pinned the
        // launch for six hours, which is exactly what this rewrite removes
        try
        {
            if (File.Exists(LegacyRouteCacheFile)) File.Delete(LegacyRouteCacheFile);
        }
        catch { }

        if (!File.Exists(GeoCacheFile)) return null;
        var cache = JsonSerializer.Deserialize<GeoCache>(File.ReadAllText(GeoCacheFile), Json);
        if (cache is null || cache.Version != GeoCacheVersion) return null;
        return cache;
    }

    private static void WriteGeoCacheFile(GeoCache cache)
    {
        Directory.CreateDirectory(Paths.StateDir);
        cache.Version = GeoCacheVersion;
        File.WriteAllText(GeoCacheFile, JsonSerializer.Serialize(cache, Json));
    }

    private static bool TryReadGeoCache(LauncherConfig cfg, out GeoVerdict verdict, out TimeSpan age)
    {
        verdict = GeoVerdict.Unknown("无缓存");
        age = TimeSpan.Zero;
        try
        {
            var cache = ReadGeoCacheFile();
            if (cache is null || string.IsNullOrEmpty(cache.Country)) return false;
            age = DateTime.UtcNow - cache.At;
            if (!IsFresh(cache.At, TimeSpan.FromMinutes(Math.Max(1, cfg.GeoCacheMinutes)), DateTime.UtcNow))
                return false;

            verdict = new GeoVerdict(cache.Country, cache.Source, cache.Detail ?? "");
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteGeoCache(LauncherConfig cfg, GeoVerdict verdict, bool keepManifestHint)
    {
        try
        {
            var cache = keepManifestHint ? ReadGeoCacheFile() ?? NewGeoCache() : NewGeoCache();
            cache.At = DateTime.UtcNow;
            cache.Country = verdict.Country;
            cache.Source = verdict.Source;
            cache.Detail = verdict.Detail;
            WriteGeoCacheFile(cache);
        }
        catch (Exception ex)
        {
            Log.Warn($"写归属缓存失败: {ex.Message}");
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
            if (!IsFresh(entry.At, TimeSpan.FromMinutes(Math.Max(1, cfg.ProbeCacheMinutes)), DateTime.UtcNow))
                return false;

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
