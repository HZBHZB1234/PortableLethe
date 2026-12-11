using System.Text;

namespace PortableLethe.UnityData;

/// <summary>
/// Locates the cached bundle file for a resolved catalog location.
///
/// Unity's Addressables bundle cache layout (verified on the local machine, 1619 cached bundles):
///     &lt;cacheRoot&gt;\&lt;ABRO.bundle_name: 32 hex&gt;\&lt;bundle file name suffix: 32 hex&gt;\__data
/// where the inner directory is the trailing 32-hex of the bundle *file name* from the catalog
/// (e.g. static_s1_0_assets_all_f4948ac0eebe88b6f361caf9d39e2034.bundle -&gt; f4948ac0...),
/// NOT the AssetBundleRequestOptions.hash (content Hash128).
///
/// **Exact match only, deliberately.** There used to be two fallbacks:
///   1. "stale sibling": when the exact inner directory was missing, any other inner directory of
///      the same outer name whose __data looked like UnityFS was accepted (a previous build's copy
///      of the same bundle group);
///   2. "root-wide scan": when nothing was found at all, the whole cache root was walked and every
///      outer directory probed for the known suffixes.
/// Both are gone (2026-12-11). They cost O(whole cache) per miss - a single picture whose bundle
/// was never downloaded measured 1.8-4.8 s, and the artwork prewarm's ten such pictures burned
/// 87 s per launch - and every caller already has a fallback that is honest about what happened:
/// the save editor falls back to its mirror, and the static-data bootstrap keeps the tables it
/// already extracted (see StaticDataExtractor's "the bundle is not present" path). A miss is now a
/// miss, and it is cheap.
///
/// The inner name has to be derived properly, which is what made the sibling scan look load-bearing:
/// for a *bundle* key (`unitsprite_..._24c12c....bundle`) the trailing hex is in the key itself,
/// while for an *asset* key (`Unit_Info/10101_normal_info.png`) it is in the location's
/// **InternalId** - the bundle's own URL, which the catalog hands us as the dependency's internal
/// id. `BundleLocationInfo.HashHex` is the content Hash128 and is never the cache directory name.
/// </summary>
internal static class CacheLocator
{
    public const string CacheEnvironmentVariable = "LIMBUS_UNITY_CACHE";

    public static string? GetLocalLowDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(localAppData)) return null;
        var appData = Path.GetDirectoryName(localAppData.TrimEnd(Path.DirectorySeparatorChar));
        if (string.IsNullOrEmpty(appData)) return null;
        return Path.Combine(appData, "LocalLow");
    }

    public static List<string> GetCacheRoots(string? localLow)
    {
        var roots = new List<string>();
        var fromEnv = Environment.GetEnvironmentVariable(CacheEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnv)) roots.Add(fromEnv);
        if (!string.IsNullOrEmpty(localLow))
        {
            roots.Add(Path.Combine(localLow, "Unity", "ProjectMoon_LimbusCompany"));
            roots.Add(Path.Combine(localLow, "ProjectMoon", "LimbusCompany", "com.unity.addressables"));
        }
        return roots.Where(r => !string.IsNullOrEmpty(r)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Trailing 32-hex token of a bundle file name (the cache inner directory name): the last
    /// non-overlapping 32-hex run of the string, which is what the previous regex scan returned.
    /// </summary>
    public static string? ExtractBundleNameSuffix(string bundleKey)
    {
        if (string.IsNullOrEmpty(bundleKey)) return null;

        int end = bundleKey.Length;
        while (end > 0)
        {
            int runEnd = end;
            while (runEnd > 0 && !Uri.IsHexDigit(bundleKey[runEnd - 1])) runEnd--;
            if (runEnd == 0) return null;

            int runStart = runEnd;
            while (runStart > 0 && Uri.IsHexDigit(bundleKey[runStart - 1])) runStart--;

            // A run of n hex chars yields floor(n / 32) non-overlapping 32-hex matches, packed from
            // the start of the run; the last one is the last match of the whole string.
            int matches = (runEnd - runStart) / 32;
            if (matches > 0)
                return bundleKey.Substring(runStart + (matches - 1) * 32, 32).ToLowerInvariant();

            end = runStart;
        }

        return null;
    }

    public static List<string> EnumerateCandidates(string? localLow, BundleLocationInfo bundle, Action<string> log)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var suffixes = new List<string>();
        void AddSuffix(string? suffix)
        {
            if (string.IsNullOrEmpty(suffix)) return;
            if (!suffixes.Contains(suffix, StringComparer.OrdinalIgnoreCase)) suffixes.Add(suffix);
        }

        // A bundle key carries the cache inner name itself; an asset key carries it only in the
        // location's BundleInternalId - the bundle's own URL, which the catalog resolves from the
        // dependency. Without it an asset key would have no hex at all.
        AddSuffix(ExtractBundleNameSuffix(bundle.Key));
        AddSuffix(ExtractBundleNameSuffix(bundle.BundleInternalId));
        AddSuffix(ExtractBundleNameSuffix(bundle.InternalId));
        // The content Hash128 is not the directory name, but a hash match means identical bytes, so
        // probing it costs one File.Exists and can only ever find the right bundle.
        if (IsHex32(bundle.HashHex)) AddSuffix(bundle.HashHex.ToLowerInvariant());

        void AddCandidate(string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                if (!LooksLikeUnityFs(path)) return;
                var full = Path.GetFullPath(path);
                if (seen.Add(full)) results.Add(full);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        // A bundle name that cannot be a directory name has no exact location to look at; the old
        // code used the root-wide scan for that case, which is exactly what was removed. Say so
        // instead of guessing.
        if (!IsUsableDirectoryName(bundle.BundleName))
        {
            log($"cache: bundle name '{bundle.BundleName}' is not a usable cache directory name; not searched");
            return results;
        }

        var outer = bundle.BundleName;

        foreach (var root in GetCacheRoots(localLow))
        {
            if (!Directory.Exists(root)) continue;

            var outerDir = Path.Combine(root, outer);
            if (!Directory.Exists(outerDir))
            {
                log($"cache: outer directory '{outer}' not found under '{root}'");
                continue;
            }

            foreach (var suffix in suffixes)
                AddCandidate(Path.Combine(outerDir, suffix, "__data"));
        }

        return results;
    }

    public static bool IsHex32(string? value)
    {
        if (value is null || value.Length != 32) return false;
        foreach (char c in value)
            if (!Uri.IsHexDigit(c)) return false;
        return true;
    }

    /// <summary>A value that can be used verbatim as a single directory name below the cache root.</summary>
    public static bool IsUsableDirectoryName(string? value)
        => !string.IsNullOrWhiteSpace(value) &&
           value != "." && value != ".." &&
           value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
           value.IndexOf(Path.DirectorySeparatorChar) < 0 &&
           value.IndexOf(Path.AltDirectorySeparatorChar) < 0;

    public static bool LooksLikeUnityFs(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            if (fs.Length < 8) return false;
            Span<byte> magic = stackalloc byte[8];
            int read = fs.Read(magic);
            return read == 8 && magic[0] == (byte)'U' && magic[1] == (byte)'n' && magic[2] == (byte)'i' &&
                   magic[3] == (byte)'t' && magic[4] == (byte)'y' && magic[5] == (byte)'F' &&
                   magic[6] == (byte)'S' && magic[7] == 0;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
