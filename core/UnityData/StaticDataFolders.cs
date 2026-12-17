using System.Text;

namespace PortableLethe.UnityData;

/// <summary>
/// Restores the upstream table-folder layout from the Addressables catalog.
///
/// The static-data bundle only stores TextAsset objects whose m_Name is a bare file name
/// ("mirrordungeon-abbattle6-extreme.json"); the folder a table was built from is not in the
/// bundle. The Addressables catalog, however, addresses every table by its original asset path
/// ("Assets/Resources_moved/StaticData/static-data/battle-mirrordungeon/
/// mirrordungeon-abbattle6-extreme.json"), which is exactly the upstream
/// static-data/&lt;table&gt;/&lt;file&gt;.json layout the server's folder lookups expect.
///
/// Both extractors therefore write each TextAsset under the folder the catalog names, so the
/// extracted tree matches the upstream checkout (and the server's test fixture) again. A table
/// the catalog does not know falls back to a flat file at the static-data root.
/// </summary>
public static class StaticDataFolders
{
    public const string CatalogMarker = "/StaticData/static-data/";

    /// <summary>Loads the folder map from the S1 (remote) catalog, else the game's built-in one.</summary>
    public static Dictionary<string, List<string>>? TryLoad(string? gameDir, Action<string>? log = null)
    {
        var candidates = new List<string>();
        var localLow = CacheLocator.GetLocalLowDirectory();
        if (!string.IsNullOrEmpty(localLow))
            candidates.Add(Path.Combine(localLow, "ProjectMoon", "LimbusCompany", "com.unity.addressables", "catalog_S1.bin"));
        if (!string.IsNullOrWhiteSpace(gameDir))
            candidates.Add(Path.Combine(gameDir, "LimbusCompany_Data", "StreamingAssets", "aa", "catalog.bin"));

        foreach (var path in candidates)
        {
            if (!File.Exists(path)) continue;
            try
            {
                var catalog = AddressablesCatalog.Load(path);
                var map = catalog.ResolveStaticDataFolders(CatalogMarker);
                if (map.Count > 0)
                {
                    log?.Invoke($"[staticdata] catalog folder map: {map.Count} file name(s) from '{path}'");
                    return map;
                }
                log?.Invoke($"[staticdata] catalog '{path}' names no static-data folders");
            }
            catch (Exception ex)
            {
                log?.Invoke($"[staticdata] catalog '{path}' unreadable: {ex.GetType().Name}: {ex.Message}");
            }
        }
        return null;
    }

    /// <summary>
    /// Resolves a catalog folder path ("battle-mirrordungeon", "RPGSystem/Common", "") under
    /// <paramref name="root"/>. Null when a segment is unsafe (traversal / invalid file name chars),
    /// so a hostile catalog can never write outside the output tree.
    /// </summary>
    public static string? TargetDirectory(string root, string relativeFolder)
    {
        if (string.IsNullOrEmpty(relativeFolder)) return root;
        var parts = relativeFolder.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            if (part is "." or "..") return null;
            if (part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        }
        var sb = new StringBuilder(root);
        foreach (var part in parts)
        {
            sb.Append(Path.DirectorySeparatorChar).Append(part);
        }
        return sb.ToString();
    }
}
