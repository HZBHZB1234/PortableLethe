namespace LimbusPrivate.UnityData;

/// What an extraction produced. `FilesWritten == 0` means the source held nothing usable.
public sealed class ExtractResult
{
    public int FilesWritten { get; init; }
    public string OutputDir { get; init; } = "";
    public string BundlePath { get; init; } = "";
    public string BundleSha256 { get; init; } = "";
}

/// Reads the game's static-data TextAsset tables out of the local Unity addressables cache
/// (or out of a specific bundle) and writes them as JSON under `outputDir`.
///
/// STUB. This project exists so OpenLethe.Server can reference the real extractor by type;
/// the actual UnityFS/catalog parsing still has to be implemented here (see
/// tools/oracle_unitypy.py and docs/00-总体设计.md §4 for the intended approach:
/// catalog_S1.bin or StreamingAssets/aa/catalog.bin -> static_s1_0_assets_all_* bundle ->
/// %LOCALAPPDATA%Low\Unity\ProjectMoon_LimbusCompany\<outer>\<inner>\__data -> TextAsset).
///
/// Until then both entry points report nothing written and the server logs an actionable
/// "put the game data here" error instead of failing.
public static class StaticDataExtractor
{
    /// Locates the static-data bundle in the local addressables cache beneath `gameDir`,
    /// extracts it into `outputDir`, and returns what it wrote. Null when the cache, the
    /// catalog or the bundle cannot be found.
    public static ExtractResult? ExtractFromCache(string gameDir, string outputDir, Action<string> log)
    {
        log($"[UnityData] ExtractFromCache stub called (gameDir='{gameDir}', output='{outputDir}'): " +
            "not implemented yet, no files written.");
        return null;
    }

    /// Extracts one already-located bundle file. FilesWritten == 0 when it holds no tables.
    public static ExtractResult ExtractFromBundle(string bundlePath, string outputDir, Action<string> log)
    {
        log($"[UnityData] ExtractFromBundle stub called (bundle='{bundlePath}', output='{outputDir}'): " +
            "not implemented yet, no files written.");
        return new ExtractResult { FilesWritten = 0, OutputDir = outputDir, BundlePath = bundlePath };
    }
}
