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
/// The cache can be stale relative to the downloaded catalog (the game keeps bundles of older
/// builds until it re-downloads), so when the exact inner directory is missing we fall back to any
/// sibling inner directory of the same outer name that contains a UnityFS __data file.
/// </summary>
internal static class CacheLocator
{
    public const string CacheEnvironmentVariable = "LIMBUS_UNITY_CACHE";

    /// <summary>
    /// Directory walk used by every cache listing: inaccessible entries are skipped, and the walk
    /// descends two levels (outer cache name, inner hex dir) so a stale/renamed sibling is found.
    /// AttributesToSkip is cleared to match the previous non-recursive overload (it also returned
    /// hidden/system entries).
    /// </summary>
    private static readonly EnumerationOptions DirectoryWalk = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = true,
        MaxRecursionDepth = 2,
        AttributesToSkip = 0,
    };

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
        var keySuffix = ExtractBundleNameSuffix(bundle.Key);
        if (keySuffix is not null) suffixes.Add(keySuffix);
        if (IsHex32(bundle.HashHex) && !suffixes.Contains(bundle.HashHex, StringComparer.OrdinalIgnoreCase))
            suffixes.Add(bundle.HashHex.ToLowerInvariant());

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

        string outer = bundle.BundleName;
        bool outerIsUsableDirName = IsUsableDirectoryName(outer);

        foreach (var root in GetCacheRoots(localLow))
        {
            if (!Directory.Exists(root)) continue;

            if (outerIsUsableDirName)
            {
                var outerDir = Path.Combine(root, outer);
                if (Directory.Exists(outerDir))
                {
                    foreach (var suffix in suffixes)
                        AddCandidate(Path.Combine(outerDir, suffix, "__data"));

                    // Stale-cache fallback: accept any other bundle cached under the same outer name.
                    foreach (var innerDir in SafeEnumerateDirectories(outerDir))
                        AddCandidate(Path.Combine(innerDir, "__data"));
                }
                else
                {
                    log($"cache: outer directory '{outer}' not found under '{root}'");
                }
            }

            // Last resort (also covers non-hex bundle names): scan the root for the known suffixes.
            if (results.Count == 0)
            {
                foreach (var outerDir in SafeEnumerateDirectories(root))
                {
                    foreach (var suffix in suffixes)
                        AddCandidate(Path.Combine(outerDir, suffix, "__data"));
                }
            }
        }

        return results;
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string path)
    {
        try
        {
            // IgnoreInaccessible replaces the old "try { } catch { empty }" around the enumerator:
            // denied subdirectories are skipped individually instead of dropping the whole listing.
            return Directory.EnumerateDirectories(path, "*", DirectoryWalk)
                            .OrderBy(p => p, StringComparer.Ordinal);
        }
        catch (IOException)
        {
            return Array.Empty<string>();
        }
        catch (UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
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
