using System.Security.Cryptography;
using System.Text;

namespace PortableLethe.UnityData;

/// <summary>
/// Extracts the TextAsset JSON payloads (static data tables) of Limbus Company from the Unity
/// Addressables asset bundle that ships as <c>static_s1_0_assets_all_*.bundle</c>.
///
/// Everything is implemented in managed C#: the Addressables binary catalog, the UnityFS
/// container (LZ4/LZ4HC block decompression) and the SerializedFile object table. No Python, no
/// Unity assemblies, no native binaries.
///
/// Output layout (matches the OpenLethe server / upstream static-data layout):
///   &lt;outputDir&gt;\StaticData\static-data\&lt;table&gt;\&lt;TextAssetName&gt;.json   (table folder from the catalog)
///   &lt;outputDir&gt;\Localize\en\&lt;EN_*.json&gt;                      (only when the bundle has them)
/// A table whose name the catalog does not map is written flat at the static-data root.
/// </summary>
public static class StaticDataExtractor
{
    /// <summary>Key prefix of the static data bundle inside the Addressables catalog.</summary>
    private const string StaticBundleKeyPrefix = "static_s1_0_assets_all_";

    private const string StaticDataRelativeDir = "StaticData/static-data";
    private const string LocalizeRelativeDir = "Localize/en";
    private const string LocalizeFileNamePrefix = "EN_";

    /// <summary>
    /// Resolves the <c>static_s1_0_assets_all_*.bundle</c> from the local Unity Addressables cache
    /// using the remote catalog, then extracts every TextAsset under the catalog's table folder
    /// (<c>&lt;outputDir&gt;\StaticData\static-data\&lt;table&gt;\&lt;TextAssetName&gt;.json</c>).
    /// Returns null when nothing was found/extracted.
    /// </summary>
    public static ExtractResult? ExtractFromCache(string gameDir, string outputDir, Action<string> log)
    {
        log ??= _ => { };
        if (string.IsNullOrWhiteSpace(outputDir))
            throw new ArgumentException("outputDir is required", nameof(outputDir));

        var localLow = CacheLocator.GetLocalLowDirectory();
        log($"localLow: {localLow ?? "<unresolved>"}");

        // Prefer the remote (S1) catalog; fall back to the built-in catalog shipped with the game.
        var catalogs = new List<string>();
        if (!string.IsNullOrEmpty(localLow))
        {
            catalogs.Add(Path.Combine(localLow, "ProjectMoon", "LimbusCompany", "com.unity.addressables", "catalog_S1.bin"));
        }
        if (!string.IsNullOrWhiteSpace(gameDir))
        {
            catalogs.Add(Path.Combine(gameDir, "LimbusCompany_Data", "StreamingAssets", "aa", "catalog.bin"));
        }

        BundleLocationInfo? resolved = null;
        Dictionary<string, List<string>>? folderMap = null;
        foreach (var catalogPath in catalogs)
        {
            if (!File.Exists(catalogPath))
            {
                log($"catalog: not found '{catalogPath}'");
                continue;
            }

            try
            {
                var catalog = AddressablesCatalog.Load(catalogPath);
                log($"catalog: '{catalogPath}' version={catalog.Version} keys={catalog.KeyCount} buildHash={catalog.BuildHash}");

                var hits = catalog.ResolveBundleLocations(StaticBundleKeyPrefix);
                log($"catalog: {hits.Count} location(s) match prefix '{StaticBundleKeyPrefix}'");
                foreach (var hit in hits)
                {
                    log($"  key='{hit.Key}' bundle_name='{hit.BundleName}' hash={hit.HashHex} crc={hit.Crc} size={hit.Size}");
                }

                resolved = ChooseBundleLocation(hits);
                if (resolved is not null)
                {
                    folderMap = catalog.ResolveStaticDataFolders(StaticDataFolders.CatalogMarker);
                    log($"catalog: folder map {folderMap.Count} file name(s)");
                    break;
                }
            }
            catch (Exception ex)
            {
                log($"catalog: failed to parse '{catalogPath}': {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (resolved is null)
        {
            log("no static data bundle could be resolved from any catalog");
            return null;
        }

        log($"resolved bundle key '{resolved.Key}' -> cache outer '{resolved.BundleName}' " +
            $"(suffix '{CacheLocator.ExtractBundleNameSuffix(resolved.Key)}', remote size {resolved.Size})");

        var candidates = CacheLocator.EnumerateCandidates(localLow, resolved, log);
        if (candidates.Count == 0)
        {
            log("the bundle is not present in the local Unity Addressables cache " +
                "(launch the game once so Addressables downloads it)");
            return null;
        }

        foreach (var candidate in candidates)
        {
            log($"cache: trying '{candidate}'");
            try
            {
                var result = ExtractFromBundle(candidate, outputDir, log, folderMap);
                if (result.FilesWritten > 0)
                {
                    log($"cache: extracted {result.FilesWritten} TextAssets from '{candidate}'");
                    return result;
                }

                log($"cache: no TextAssets in '{candidate}'");
            }
            catch (Exception ex)
            {
                log($"cache: candidate '{candidate}' failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        log("no TextAssets extracted from any cached candidate");
        return null;
    }

    /// <summary>Extracts TextAssets from one explicit bundle file.</summary>
    /// <param name="foldersByStem">
    /// Catalog-derived table folder per TextAsset file name (static-data relative, e.g.
    /// "battle-mirrordungeon"). When null or a name is absent the table is written flat at the
    /// static-data root.
    /// </param>
    public static ExtractResult ExtractFromBundle(string bundlePath, string outputDir, Action<string> log,
        IReadOnlyDictionary<string, List<string>>? foldersByStem = null)
    {
        if (bundlePath is null) throw new ArgumentNullException(nameof(bundlePath));
        if (string.IsNullOrWhiteSpace(outputDir))
            throw new ArgumentException("outputDir is required", nameof(outputDir));
        log ??= _ => { };

        string fullBundlePath = Path.GetFullPath(bundlePath);
        if (!File.Exists(fullBundlePath))
            throw new FileNotFoundException($"bundle not found: '{fullBundlePath}'", fullBundlePath);

        string fullOutputDir = Path.GetFullPath(outputDir);
        byte[] bundleBytes = File.ReadAllBytes(fullBundlePath);
        string sha256 = Convert.ToHexString(SHA256.HashData(bundleBytes)).ToLowerInvariant();
        log($"bundle: '{fullBundlePath}' {bundleBytes.Length} bytes sha256={sha256}");

        var archive = BundleArchive.Open(bundleBytes, log);

        string staticDataDir = Path.Combine(fullOutputDir, StaticDataRelativeDir);
        string localizeDir = Path.Combine(fullOutputDir, LocalizeRelativeDir);
        Directory.CreateDirectory(staticDataDir);

        var usedNames = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var writtenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int written = 0;
        int localizeWritten = 0;
        int skipped = 0;
        int failed = 0;
        int folded = 0;
        long totalBytes = 0;

        foreach (var node in archive.Nodes)
        {
            byte[]? nodeData = archive.GetNodeData(node);
            if (nodeData is null)
            {
                log($"node '{node.Path}': range {node.Offset}+{node.Size} outside decompressed data, skipped");
                continue;
            }

            SerializedFile file;
            try
            {
                file = SerializedFile.Parse(nodeData);
            }
            catch (Exception ex)
            {
                log($"node '{node.Path}': not a SerializedFile ({ex.GetType().Name}: {ex.Message})");
                continue;
            }

            int textAssetObjects = 0;
            log($"node '{node.Path}': SerializedFile v{file.Version}, unity='{file.UnityVersion}', " +
                $"typeTree={file.EnableTypeTree}, types={file.Types.Count}, objects={file.Objects.Count}");

            foreach (var obj in file.Objects)
            {
                if (obj.ClassId != TextAssetReader.ClassId) continue;
                textAssetObjects++;

                if (!TextAssetReader.TryRead(file, obj, out string name, out byte[] payload, out string error))
                {
                    failed++;
                    log($"TextAsset pathId={obj.PathId}: {error}");
                    continue;
                }

                if (payload.Length == 0)
                {
                    skipped++;
                    log($"TextAsset '{name}' pathId={obj.PathId}: empty payload skipped");
                    continue;
                }

                if (!LooksLikeText(payload))
                {
                    skipped++;
                    log($"TextAsset '{name}' pathId={obj.PathId}: binary payload skipped ({payload.Length} bytes)");
                    continue;
                }

                bool isLocalize = name.StartsWith(LocalizeFileNamePrefix, StringComparison.OrdinalIgnoreCase);
                string targetDir = isLocalize ? localizeDir : staticDataDir;
                if (isLocalize) Directory.CreateDirectory(localizeDir);

                // The table folder comes from the catalog key (the bundle itself only carries the
                // bare file name); a name the catalog does not map stays at the static-data root.
                var targets = new List<string>();
                if (!isLocalize && foldersByStem is not null
                    && foldersByStem.TryGetValue(name, out var folders) && folders.Count > 0)
                {
                    foreach (var folder in folders)
                    {
                        var dir = StaticDataFolders.TargetDirectory(staticDataDir, folder);
                        if (dir is null)
                        {
                            log($"TextAsset '{name}': unsafe catalog folder '{folder}' skipped");
                            continue;
                        }
                        Directory.CreateDirectory(dir);
                        string leaf = AllocateFileName(usedNames, name, obj.PathId, "StaticData/static-data/" + folder);
                        targets.Add(Path.Combine(dir, leaf));
                    }
                }
                if (targets.Count == 0)
                {
                    targets.Add(Path.Combine(targetDir,
                        AllocateFileName(usedNames, name, obj.PathId, isLocalize ? "Localize/en" : "StaticData/static-data")));
                }

                foreach (var targetPath in targets)
                {
                    string tempPath = targetPath + ".tmp";
                    try
                    {
                        // Write-then-rename so an interrupted run never leaves a truncated table behind:
                        // the real file name only ever appears with its full contents.
                        File.WriteAllBytes(tempPath, payload);
                        File.Move(tempPath, targetPath, overwrite: true);
                        writtenPaths.Add(targetPath);
                        written++;
                        if (!isLocalize) folded++;
                        if (isLocalize) localizeWritten++;
                        totalBytes += payload.Length;
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        TryDelete(tempPath);
                        log($"TextAsset '{name}' pathId={obj.PathId}: write failed: {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }

            log($"node '{node.Path}': {textAssetObjects} TextAsset object(s)");
        }

        if (localizeWritten == 0)
        {
            log($"localize: bundle has no '{LocalizeFileNamePrefix}*' TextAssets; " +
                $"'{LocalizeRelativeDir}' not populated (localization lives in a separate bundle)");
        }

        int stale = 0;
        try
        {
            foreach (var existing in Directory.EnumerateFiles(staticDataDir, "*.json", SearchOption.AllDirectories))
            {
                if (writtenPaths.Contains(existing)) continue;
                try { File.Delete(existing); stale++; } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            foreach (var dir in Directory.EnumerateDirectories(staticDataDir, "*", SearchOption.AllDirectories)
                         .OrderByDescending(d => d.Length))
            {
                try { if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); }
                catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        log($"extract: wrote {written} file(s) ({localizeWritten} localize, {folded} table), {totalBytes} bytes, " +
            $"skipped {skipped}, failed {failed}, removed {stale} stale -> '{staticDataDir}'");

        return new ExtractResult
        {
            FilesWritten = written,
            OutputDir = fullOutputDir,
            BundlePath = fullBundlePath,
            BundleSha256 = sha256,
        };
    }

    // ------------------------------------------------------------------ helpers

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static BundleLocationInfo? ChooseBundleLocation(List<BundleLocationInfo> hits)
    {
        if (hits.Count == 0) return null;

        // 1) Exact static bundle key with a hex bundle name (the normal Limbus case).
        foreach (var hit in hits)
        {
            if (hit.Key.StartsWith(StaticBundleKeyPrefix, StringComparison.OrdinalIgnoreCase) &&
                CacheLocator.IsHex32(hit.BundleName))
                return hit;
        }

        // 2) Exact static bundle key with any bundle name.
        foreach (var hit in hits)
        {
            if (hit.Key.StartsWith(StaticBundleKeyPrefix, StringComparison.OrdinalIgnoreCase))
                return hit;
        }

        // 3) Whatever matched the prefix.
        return hits[0];
    }

    private static string AllocateFileName(Dictionary<string, bool> usedNames, string rawName, long pathId, string scope)
    {
        string baseName = SanitizeFileName(rawName);
        if (baseName.Length == 0) baseName = "textasset_" + pathId;

        string Key(string candidate) => scope + "/" + candidate;
        string candidate = baseName + ".json";
        if (!usedNames.ContainsKey(Key(candidate)))
        {
            usedNames[Key(candidate)] = true;
            return candidate;
        }

        // Name collision in the same folder: disambiguate with the SerializedFile path id.
        candidate = baseName + "_" + pathId + ".json";
        int counter = 1;
        while (usedNames.ContainsKey(Key(candidate)))
        {
            candidate = baseName + "_" + pathId + "_" + counter + ".json";
            counter++;
        }
        usedNames[Key(candidate)] = true;
        return candidate;
    }

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(Array.IndexOf(invalid, c) >= 0 || c == '\0' ? '_' : c);
        string cleaned = sb.ToString().Trim().TrimEnd('.');
        if (cleaned.Length > 180) cleaned = cleaned.Substring(0, 180);
        return cleaned;
    }

    /// <summary>
    /// Conservative "is this a text payload" check: no NUL bytes near the start and the first
    /// non-whitespace byte is not an ASCII control character. All Limbus static tables are JSON.
    /// </summary>
    private static bool LooksLikeText(byte[] payload)
    {
        int limit = Math.Min(payload.Length, 512);
        for (int i = 0; i < limit; i++)
            if (payload[i] == 0) return false;

        for (int i = 0; i < limit; i++)
        {
            byte b = payload[i];
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)'\f' or (byte)'\v')
                continue;
            return b >= 0x20;
        }

        return false; // empty or whitespace-only
    }
}
