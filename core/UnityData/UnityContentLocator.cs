namespace PortableLethe.UnityData;

/// <summary>
/// Resolves an Addressables key such as <c>Unit_EgoCG/20101_cg.png</c> to the bundle file that
/// carries it inside the local Unity Addressables cache.
///
/// This is the small public face of the catalog + cache code the static-data extractor uses
/// internally: callers outside this assembly (the server's artwork extractor) need "which file do I
/// open", not the whole location graph.
///
/// Nothing here downloads anything. A key whose bundle the game has never needed yet resolves to no
/// candidate, which the caller reports as "not cached".
/// </summary>
public static class UnityContentLocator
{
    /// One cached bundle file for a key. <see cref="CachePath"/> is the Unity <c>__data</c> file.
    public sealed record CachedBundle(string Key, string BundleName, long Size, string CachePath);

    private static readonly object Gate = new();

    /// Parsed catalogs keyed by path, with the write time they were parsed from: a game patch
    /// rewrites catalog.bin, and every bundle name from the old one is meaningless afterwards.
    private static readonly Dictionary<string, (long Stamp, AddressablesCatalog Catalog)> Catalogs = new(StringComparer.OrdinalIgnoreCase);

    /// Resolved key -> location, per catalog. The catalog's own lookup is a linear scan over ~55k
    /// keys (it matches by substring), so one answer per key is remembered instead of re-scanned.
    private static readonly Dictionary<string, (long Stamp, Dictionary<string, BundleLocationInfo?> Memo)> Memos =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The cached bundles that can serve <paramref name="key"/>, best candidate first. Empty when
    /// the catalog is missing, the key is unknown, or the bundle has not been downloaded yet.
    /// </summary>
    public static IReadOnlyList<CachedBundle> ResolveCached(string gameDir, string key, Action<string>? log = null)
    {
        log ??= _ => { };
        if (string.IsNullOrWhiteSpace(key)) return [];

        var localLow = CacheLocator.GetLocalLowDirectory();
        var results = new List<CachedBundle>();

        foreach (var catalogPath in CatalogPaths(gameDir, localLow))
        {
            if (!File.Exists(catalogPath)) continue;

            var location = Lookup(catalogPath, key, log);
            if (location is null) continue;

            foreach (var candidate in CacheLocator.EnumerateCandidates(localLow, location, log))
                results.Add(new CachedBundle(location.Key, location.BundleName, location.Size, candidate));

            if (results.Count > 0)
            {
                log($"[art] '{key}' -> bundle '{location.BundleName}' ({location.Size} bytes) at {results[0].CachePath}");
                break;
            }
        }

        return results;
    }

    /// <summary>
    /// Like <see cref="ResolveCached"/> but takes a key *fragment* and returns the cached candidates
    /// of the first matching key family (e.g. "static_s1_0_assets_all_" - that is how the static-data
    /// bundle is named, and its hex suffix changes with every content patch).
    /// </summary>
    public static IReadOnlyList<CachedBundle> ResolveCachedByFragment(string gameDir, string fragment, Action<string>? log = null)
    {
        foreach (var key in KeysContaining(gameDir, fragment, log))
        {
            if (!key.Contains(fragment, StringComparison.OrdinalIgnoreCase)) continue;
            var hits = ResolveCached(gameDir, key, log);
            if (hits.Count > 0) return hits;
        }

        return [];
    }

    /// <summary>
    /// How many catalog keys contain <paramref name="fragment"/>, and their names. The catalog
    /// matches by substring, so treat this as a search rather than a strict prefix listing.
    /// </summary>
    public static IReadOnlyList<string> KeysContaining(string gameDir, string fragment, Action<string>? log = null)
    {
        log ??= _ => { };
        var localLow = CacheLocator.GetLocalLowDirectory();

        foreach (var catalogPath in CatalogPaths(gameDir, localLow))
        {
            if (!File.Exists(catalogPath)) continue;
            try
            {
                var (_, catalog) = LoadCatalog(catalogPath, log);
                return catalog.ResolveBundleLocations(fragment).Select(hit => hit.Key).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (Exception ex)
            {
                log($"[art] catalog '{catalogPath}' failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        return [];
    }

    // --- internals -------------------------------------------------------------

    private static IEnumerable<string> CatalogPaths(string? gameDir, string? localLow)
    {
        if (!string.IsNullOrEmpty(localLow))
            yield return Path.Combine(localLow, "ProjectMoon", "LimbusCompany", "com.unity.addressables", "catalog_S1.bin");

        if (!string.IsNullOrWhiteSpace(gameDir))
            yield return Path.Combine(gameDir, "LimbusCompany_Data", "StreamingAssets", "aa", "catalog.bin");
    }

    private static (long Stamp, AddressablesCatalog Catalog) LoadCatalog(string path, Action<string> log)
    {
        var info = new FileInfo(path);
        long stamp = info.Exists ? info.LastWriteTimeUtc.Ticks : 0;

        lock (Gate)
        {
            if (Catalogs.TryGetValue(path, out var cached) && cached.Stamp == stamp) return cached;

            var catalog = AddressablesCatalog.Load(path);
            Catalogs[path] = (stamp, catalog);
            Memos[path] = (stamp, new Dictionary<string, BundleLocationInfo?>(StringComparer.OrdinalIgnoreCase));
            log($"[art] catalog '{path}' loaded (v{catalog.Version}, {catalog.KeyCount} keys)");
            return (stamp, catalog);
        }
    }

    private static BundleLocationInfo? Lookup(string catalogPath, string key, Action<string> log)
    {
        lock (Gate)
        {
            var (stamp, catalog) = LoadCatalog(catalogPath, log);

            if (!Memos.TryGetValue(catalogPath, out var memo) || memo.Stamp != stamp)
            {
                memo = (stamp, new Dictionary<string, BundleLocationInfo?>(StringComparer.OrdinalIgnoreCase));
                Memos[catalogPath] = memo;
            }

            if (memo.Memo.TryGetValue(key, out var known)) return known;

            // The catalog matches by substring; keep only the location that really bears this key.
            var hit = catalog.ResolveBundleLocations(key)
                .FirstOrDefault(location => location.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

            memo.Memo[key] = hit;
            return hit;
        }
    }
}


