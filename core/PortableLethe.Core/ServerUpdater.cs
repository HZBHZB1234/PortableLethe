using System.IO.Compression;
using System.Text.Json;

namespace PortableLethe.Core;

public sealed class ServerManifest
{
    public string Version { get; set; } = "";
    public string Url { get; set; } = "";
    public string? Sha256 { get; set; }
    public string Entry { get; set; } = "OpenLethe.Server.exe";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };
}

/// <summary>
/// Keeps the server package in sync with our own release manifest and returns the directory the
/// runner should start.
///
/// The package is installed <b>flat</b> in <c>PortableLethe\server\</c> - no per-version
/// sub-directory. The version lives in <c>state\server.json</c> (that is what the manifest is
/// compared against), so an update is an in-place file swap instead of a directory rename.
///
/// The swap keeps three directories that belong to the player, not to the package:
/// <c>plugins</c> (DLL mods dropped in by hand), <c>data</c> (runtime state written by the
/// server and its plugins) and <c>logs</c>. Everything else is replaced, with the previous
/// files parked in <c>.old</c> until the new tree proves it has the entry point - a failed
/// update therefore rolls back instead of leaving a half-new server behind.
///
/// Every network step walks the candidate list from <see cref="RoutePlan"/> instead of betting
/// the launch on one channel: the manifest is fetched through the first prefix that answers,
/// and the package itself is fetched after a capability probe has proved which candidate really
/// delivers bytes. A truncated transfer keeps its <c>.part</c>, so the next attempt (even on a
/// different candidate) resumes by range instead of starting over.
/// </summary>
public static class ServerUpdater
{
    private const string DefaultEntry = "OpenLethe.Server.exe";
    private const string VersionMarker = "server-version.json";
    private const string StagingName = ".staging";
    private const string BackupName = ".old";

    /// Directories inside server\ that belong to the player: an update never deletes them.
    private static readonly string[] PreservedNames = { "plugins", "data", "logs" };

    private static string StateFile => Path.Combine(Paths.StateDir, "server.json");

    public sealed class State
    {
        public string Version { get; set; } = "";
        public string Entry { get; set; } = DefaultEntry;
    }

    /// The version marker a package carries (<c>server\server-version.json</c>). It is how a
    /// server unzipped by hand is adopted instead of being treated as "nothing installed".
    private sealed class VersionMarkerFile
    {
        public string Version { get; set; } = "";
        public string Entry { get; set; } = DefaultEntry;
        public string BuiltUtc { get; set; } = "";
    }

    public static (string dir, string entry)? Ensure(LauncherConfig cfg, CancellationToken ct)
    {
        RecoverInterruptedUpdate();
        NormalizeLegacyLayout();

        var state = ReadState();
        var entry = EntryFor(state);
        var installedEntry = Path.Combine(Paths.ServerDir, entry);
        var haveInstalled = File.Exists(installedEntry);

        // A package unzipped by hand (or installed before state existed) describes itself.
        if (state is null && haveInstalled)
        {
            var adopted = AdoptFromVersionMarker();
            if (adopted is not null)
            {
                state = adopted;
                entry = EntryFor(state);
                installedEntry = Path.Combine(Paths.ServerDir, entry);
                haveInstalled = File.Exists(installedEntry);
                WriteState(state);
                Log.Info($"按包内的 {VersionMarker} 认定本机服务端版本 {state.Version}");
            }
        }

        if (!cfg.ServerAutoUpdate)
        {
            if (haveInstalled)
            {
                Log.Info($"服务端自动更新已关闭（ServerUpdateMode=off），沿用已安装版本 {(string.IsNullOrEmpty(state?.Version) ? "（未知）" : state!.Version)}");
                return (Paths.ServerDir, entry);
            }

            Log.Error("服务端自动更新已关闭（ServerUpdateMode=off），且本机没有已安装的服务端；" +
                      $"请把它解压到 {Paths.ServerDir}\\ 或把 ServerUpdateMode 改回 on");
            return null;
        }

        // Stage 1: the manifest. Tiny object, and most launches need no update at all, so this is
        // plain configuration order (direct -> prefixes) with no country lookup and no probing.
        var (manifest, manifestChannel) = FetchManifestWithFallback(cfg, ct);
        if (manifest is null)
        {
            if (haveInstalled)
            {
                Log.Warn($"获取服务端清单失败，沿用已安装版本 {state?.Version}");
                return (Paths.ServerDir, entry);
            }

            Log.Error("获取服务端清单失败，且本机没有已安装版本");
            return null;
        }

        if (string.IsNullOrWhiteSpace(manifest.Url))
        {
            if (haveInstalled)
            {
                Log.Warn("服务端清单无效（缺少 url），沿用已安装版本");
                return (Paths.ServerDir, entry);
            }

            Log.Error("服务端清单无效（缺少 url）");
            return null;
        }

        if (haveInstalled)
        {
            var cmp = CompareVersions(manifest.Version, state!.Version);
            if (cmp == 0)
            {
                Log.Info($"服务端已是最新: {state.Version}（清单经 {manifestChannel}）");
                RemoveLegacyVersionDirs();
                return (Paths.ServerDir, entry);
            }

            if (cmp < 0)
            {
                /* The manifest is not newer. Updating would be a downgrade (this is how 0.1.3
                 * became 0.1.2 when releases/latest still pointed at the previous release). */
                Log.Info($"清单版本 {manifest.Version} 低于本机 {state.Version}，跳过（自动更新只升不降）");
                RemoveLegacyVersionDirs();
                return (Paths.ServerDir, entry);
            }

            Log.Info($"发现服务端新版本 {manifest.Version}（当前 {state.Version}），现在更新");
        }
        else if (state is not null && !string.IsNullOrEmpty(state.Version))
        {
            Log.Warn($"记录的服务端版本 {state.Version} 在 {Paths.ServerDir}\\ 里找不到，按清单重新安装");
        }

        var zip = Path.Combine(Paths.StateDir, $"server-{manifest.Version}.zip");

        // Stage 2: an update is really going to happen, so now the expensive part is worth it —
        // the egress country (six-hour cache, direct/proxy modes skip it) only orders the
        // candidates; a 256 KB ranged GET against the real asset decides who goes first.
        var geo = Router.GeoAsync(cfg, ct).GetAwaiter().GetResult();
        var plan = Router.PlanFor(cfg, geo);
        Log.Info($"下载通道: {plan.Label}");
        if (plan.Reason.Length > 0) Log.Info($"选路依据: {plan.Reason}");

        var ranked = Router.RankForAsync(plan, cfg, manifest.Url, ct).GetAwaiter().GetResult();

        foreach (var target in ranked.Targets(manifest.Url))
        {
            var candidate = target.Candidate;
            var label = candidate.Label;
            try
            {
                Log.Info($"下载服务端 {manifest.Version}（{label}）: {target.Url}");
                var progress = Http.Percent("  下载中");
                Http.DownloadAsync(target.Url, zip, ct, progress).GetAwaiter().GetResult();

                if (!string.IsNullOrWhiteSpace(manifest.Sha256))
                {
                    var actual = Http.Sha256Of(zip);
                    if (!string.Equals(actual, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        // bytes from this channel are wrong: keep nothing, try the next candidate
                        Http.DiscardPartial(zip);
                        throw new InvalidOperationException($"sha256 不匹配（期望 {manifest.Sha256}，实际 {actual}）");
                    }
                }

                // The old server may still hold files open (a game killed in a previous run);
                // the swap would then fail on a locked file. Ending it here is the difference
                // between "update applied" and "update failed, try again next launch".
                ServerRunner.KillStale();

                var installedEntryPath = InstallPackage(zip, manifest);
                entry = Path.GetFileName(installedEntryPath);

                WriteState(new State { Version = manifest.Version, Entry = entry });
                RemoveLegacyVersionDirs();
                try { File.Delete(zip); } catch { }

                Log.Info($"服务端安装完成: {manifest.Version}（{Paths.ServerDir}）");
                return (Paths.ServerDir, entry);
            }
            catch (OperationCanceledException)
            {
                // the whole launch is out of time; burning the remaining candidates helps nobody
                throw;
            }
            catch (Exception ex)
            {
                Log.Warn($"通道失败（{label}）: {ex.Message}");
                Router.ReportFailure(candidate.Prefix);
            }
        }

        Log.Error("所有下载通道都未能取得服务端包");
        return null;
    }

    // ---------------------------------------------------------------- install / swap / rollback

    /// <summary>
    /// Unpacks <paramref name="zip"/> into <c>server\.staging</c> and swaps it in place, keeping
    /// <see cref="PreservedNames"/>. Returns the entry point's full path; throws (after restoring
    /// the previous tree) when the new package has no entry point.
    /// </summary>
    private static string InstallPackage(string zip, ServerManifest manifest)
    {
        var root = Paths.ServerDir;
        var staging = Path.Combine(root, StagingName);
        var backup = Path.Combine(root, BackupName);

        TryDelete(staging);
        TryDelete(backup);
        Directory.CreateDirectory(staging);
        ZipFile.ExtractToDirectory(zip, staging, overwriteFiles: true);

        var entry = ResolveEntry(staging, manifest);
        if (entry is null)
        {
            // Nothing was swapped yet; drop the staging tree so the next launch does not have to.
            TryDelete(staging);
            throw new InvalidOperationException(
                $"服务端包里没有入口程序（清单 entry={manifest.Entry}，包内也没有 {DefaultEntry}）");
        }

        // Files currently in server\ are parked first: if moving the new tree in fails, the old
        // one goes back and the player still has a working server.
        var parked = new List<string>();
        var installed = new List<string>();
        Directory.CreateDirectory(backup);
        try
        {
            foreach (var item in Directory.EnumerateFileSystemEntries(root))
            {
                var name = Path.GetFileName(item);
                if (IsReservedName(name) || IsPreservedName(name)) continue;

                var target = Path.Combine(backup, name);
                MoveEntry(item, target);
                parked.Add(name);
            }

            foreach (var item in Directory.EnumerateFileSystemEntries(staging))
            {
                var name = Path.GetFileName(item);
                var target = Path.Combine(root, name);

                if (IsPreservedName(name))
                {
                    // The package ships plugins\ (empty, with a README): fill in files the
                    // player's directory does not have yet, never overwrite what is there.
                    MergeMissing(item, target);
                    continue;
                }

                MoveEntry(item, target);
                installed.Add(name);
            }

            var entryPath = Path.Combine(root, entry);
            if (!File.Exists(entryPath))
                throw new InvalidOperationException($"安装后的服务端缺少入口 {entryPath}");

            TryDelete(backup);
            return entryPath;
        }
        catch
        {
            Log.Warn("服务端更新失败，正在恢复旧版本文件");
            foreach (var name in installed)
            {
                try { TryDelete(Path.Combine(root, name)); } catch { }
            }

            foreach (var name in parked)
            {
                try
                {
                    var from = Path.Combine(backup, name);
                    if (Directory.Exists(from) || File.Exists(from)) MoveEntry(from, Path.Combine(root, name));
                }
                catch (Exception ex)
                {
                    Log.Error($"恢复 {name} 失败（旧文件仍在 {backup}）: {ex.Message}");
                }
            }

            throw;
        }
        finally
        {
            TryDelete(staging);
            if (!Directory.Exists(backup) || Directory.GetFileSystemEntries(backup).Length == 0) TryDelete(backup);
        }
    }

    /// <summary>The entry point of an extracted package: the manifest's name, else its marker, else the default.</summary>
    private static string? ResolveEntry(string extractedRoot, ServerManifest manifest)
    {
        foreach (var candidate in new[] { manifest.Entry, DefaultEntry })
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(Path.Combine(extractedRoot, candidate)))
                return candidate;
        }

        try
        {
            var markerPath = Path.Combine(extractedRoot, VersionMarker);
            if (File.Exists(markerPath))
            {
                var marker = JsonSerializer.Deserialize<VersionMarkerFile>(File.ReadAllText(markerPath), ServerManifest.JsonOptions);
                if (!string.IsNullOrWhiteSpace(marker?.Entry) && File.Exists(Path.Combine(extractedRoot, marker.Entry)))
                    return marker.Entry;
            }
        }
        catch
        {
            // an unreadable marker only costs the fallback, never the install
        }

        return null;
    }

    /// <summary>
    /// A crashed update leaves either a staging tree or a partially swapped server. Staging is
    /// always disposable; a backup means old files were already parked, so it must be put back
    /// when the current tree has no entry point.
    /// </summary>
    private static void RecoverInterruptedUpdate()
    {
        var root = Paths.ServerDir;
        var staging = Path.Combine(root, StagingName);
        var backup = Path.Combine(root, BackupName);

        try
        {
            TryDelete(staging);

            if (!Directory.Exists(backup)) return;

            var state = ReadState();
            if (File.Exists(Path.Combine(root, EntryFor(state))))
            {
                TryDelete(backup);
                return;
            }

            Log.Warn("上次更新中断，恢复旧版本文件");
            foreach (var item in Directory.EnumerateFileSystemEntries(backup))
            {
                var target = Path.Combine(root, Path.GetFileName(item));
                if (Directory.Exists(target) || File.Exists(target)) continue;
                MoveEntry(item, target);
            }

            TryDelete(backup);
        }
        catch (Exception ex)
        {
            Log.Warn($"清理上次更新的残留文件失败: {ex.Message}");
        }
    }

    /// <summary>
    /// Earlier builds kept one directory per version (<c>server\0.1.5\</c>) and deleted the
    /// others on every update. Move that layout into the flat one, so an existing install keeps
    /// its account database, its plugins and its version record.
    /// </summary>
    private static void NormalizeLegacyLayout()
    {
        var root = Paths.ServerDir;
        try
        {
            if (!Directory.Exists(root)) return;

            var state = ReadState();
            if (File.Exists(Path.Combine(root, EntryFor(state))))
            {
                RemoveLegacyVersionDirs();
                return;
            }

            var candidates = Directory.GetDirectories(root)
                .Where(dir => !IsReservedName(Path.GetFileName(dir)) && !IsPreservedName(Path.GetFileName(dir)))
                .Where(dir => File.Exists(Path.Combine(dir, DefaultEntry)) || File.Exists(Path.Combine(dir, EntryFor(state))))
                .OrderByDescending(dir => LegacyRank(dir, state?.Version))
                .ToList();

            if (candidates.Count == 0) return;

            // The account database is the one thing a migration must never drop: pull it out to
            // PortableLethe\data before any legacy directory is deleted (the guard in
            // RemoveLegacyVersionDirs then no longer has to keep a stale directory alive).
            ServerRunner.MigrateSharedDatabase();
            var databaseMigrated = File.Exists(ServerRunner.SharedDatabasePath);

            var source = candidates[0];
            Log.Info($"服务端改用平铺布局：把 {Path.GetFileName(source)}\\ 的文件移到 {root}");

            foreach (var item in Directory.EnumerateFileSystemEntries(source))
            {
                var name = Path.GetFileName(item);
                var target = Path.Combine(root, name);

                if (IsPreservedName(name))
                {
                    // plugins\ (mods), data\ (runtime state) and logs\ belong to the player: move
                    // them up instead of leaving them in a directory that is about to go.
                    MovePreserved(item, target, databaseMigrated);
                    continue;
                }

                if (Directory.Exists(target) || File.Exists(target))
                {
                    Log.Warn($"迁移旧服务端目录时跳过 {name}：目标已存在 {target}");
                    continue;
                }

                MoveEntry(item, target);
            }

            if (!Directory.EnumerateFileSystemEntries(source).Any()) TryDelete(source);
            else Log.Warn($"旧服务端目录 {Path.GetFileName(source)}\\ 里还有未能合并的文件，已保留");

            RemoveLegacyVersionDirs();
        }
        catch (Exception ex)
        {
            Log.Warn($"旧服务端目录迁移失败（本次继续按平铺布局尝试）: {ex.Message}");
        }
    }

    /// <summary>
    /// Moves a player-owned directory (plugins\, data\, logs\) into the flat root. Existing files
    /// win - a migration must not overwrite what the player already has - and the account
    /// database copy is dropped once <see cref="ServerRunner.SharedDatabasePath"/> holds it.
    /// </summary>
    private static void MovePreserved(string source, string target, bool databaseMigrated)
    {
        if (File.Exists(source))
        {
            var name = Path.GetFileName(source);
            if (databaseMigrated && IsAccountDatabase(name))
            {
                TryDelete(source);
                return;
            }

            if (File.Exists(target))
            {
                Log.Warn($"迁移时保留两侧同名文件 {name}（目标已存在，旧副本留在原目录）");
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(source, target);
            return;
        }

        Directory.CreateDirectory(target);
        foreach (var item in Directory.EnumerateFileSystemEntries(source))
            MovePreserved(item, Path.Combine(target, Path.GetFileName(item)), databaseMigrated);

        if (!Directory.EnumerateFileSystemEntries(source).Any()) TryDelete(source);
    }

    private static bool IsAccountDatabase(string name) =>
        name.StartsWith("openlethe.db", StringComparison.OrdinalIgnoreCase)
        && (name.Length == "openlethe.db".Length || name["openlethe.db".Length] == '-');

    private static int LegacyRank(string dir, string? wantedVersion)
    {
        var name = Path.GetFileName(dir);
        if (!string.IsNullOrWhiteSpace(wantedVersion) && name.Equals(wantedVersion, StringComparison.OrdinalIgnoreCase))
            return int.MaxValue;

        return Version.TryParse(name, out var v)
            ? Math.Max(v.Major, 0) * 1_000_000 + Math.Max(v.Minor, 0) * 10_000 + Math.Max(v.Build, 0) * 100 + Math.Max(v.Revision, 0)
            : 0;
    }

    /// <summary>Deletes <c>server\&lt;版本&gt;\</c> directories left by the versioned layout.</summary>
    private static void RemoveLegacyVersionDirs()
    {
        try
        {
            foreach (var dir in Directory.GetDirectories(Paths.ServerDir))
            {
                var name = Path.GetFileName(dir);
                if (IsReservedName(name) || IsPreservedName(name)) continue;

                // Only a directory that looks like an installed package is a legacy version dir;
                // anything else (runtimes\, a player's own folder) is left alone.
                if (!File.Exists(Path.Combine(dir, DefaultEntry))
                    && !File.Exists(Path.Combine(dir, "OpenLethe.Server.dll")))
                    continue;

                // An older build kept the account database inside its own directory. Deleting
                // that directory before the database has been moved out would destroy the
                // player's save, so a directory that still holds one is left alone.
                if (File.Exists(Path.Combine(dir, "data", "openlethe.db"))
                    && !File.Exists(ServerRunner.SharedDatabasePath))
                {
                    Log.Warn($"保留旧服务端目录 {name}：里面的账号数据库还没迁移到 {ServerRunner.SharedDatabasePath}");
                    continue;
                }

                Directory.Delete(dir, true);
                Log.Info($"已删除旧版本目录 {name}（现在只有 server\\ 一个安装位置）");
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"清理旧服务端版本目录失败: {ex.Message}");
        }
    }

    /// <summary>
    /// Copies entries of <paramref name="source"/> into <paramref name="target"/> that the target
    /// does not have yet. Never overwrites: a preserved directory is the player's.
    /// </summary>
    private static void MergeMissing(string source, string target)
    {
        if (File.Exists(source))
        {
            if (!File.Exists(target)) CopyFile(source, target);
            return;
        }

        Directory.CreateDirectory(target);
        foreach (var item in Directory.EnumerateFileSystemEntries(source)) MergeMissing(item, Path.Combine(target, Path.GetFileName(item)));
    }

    private static void CopyFile(string source, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(source, target, overwrite: false);
    }

    private static void MoveEntry(string source, string target)
    {
        if (Directory.Exists(source))
        {
            if (Directory.Exists(target))
            {
                // merge, so a preserved directory is never replaced wholesale
                foreach (var item in Directory.EnumerateFileSystemEntries(source))
                    MoveEntry(item, Path.Combine(target, Path.GetFileName(item)));
                Directory.Delete(source, recursive: true);
                return;
            }

            Directory.Move(source, target);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Move(source, target);
    }

    private static bool IsPreservedName(string name) =>
        PreservedNames.Any(p => p.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static bool IsReservedName(string name) =>
        name.Equals(StagingName, StringComparison.OrdinalIgnoreCase)
        || name.Equals(BackupName, StringComparison.OrdinalIgnoreCase);

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            else if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // best effort: a leftover .staging/.old is cleaned on the next launch
        }
    }

    private static string EntryFor(State? state) =>
        string.IsNullOrWhiteSpace(state?.Entry) ? DefaultEntry : state!.Entry;

    private static void WriteState(State state) =>
        File.WriteAllText(StateFile, JsonSerializer.Serialize(state, ServerManifest.JsonOptions));

    /// <summary>
    /// Reads the version from the marker inside <c>server\</c>. Only used when state\server.json
    /// is missing, which is the case after unzipping a package by hand.
    /// </summary>
    private static State? AdoptFromVersionMarker()
    {
        try
        {
            var path = Path.Combine(Paths.ServerDir, VersionMarker);
            if (!File.Exists(path)) return null;

            var marker = JsonSerializer.Deserialize<VersionMarkerFile>(File.ReadAllText(path), ServerManifest.JsonOptions);
            if (marker is null || string.IsNullOrWhiteSpace(marker.Version)) return null;

            return new State
            {
                Version = marker.Version.Trim(),
                Entry = string.IsNullOrWhiteSpace(marker.Entry) ? DefaultEntry : marker.Entry,
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Fetches the manifest from the first channel that answers, and remembers that channel for
    /// the next launches (six hours). Order comes from <see cref="Router.ManifestCandidates"/>:
    /// direct first in auto mode, but a channel that worked last time keeps its place at the
    /// front — on a mainland network that means one mirror request instead of a direct stall.
    /// </summary>
    private static (ServerManifest? manifest, string channel) FetchManifestWithFallback(
        LauncherConfig cfg, CancellationToken ct)
    {
        var candidates = Router.ManifestCandidates(cfg, Router.LastGoodManifestPrefix(cfg));
        var errors = new List<string>();

        foreach (var candidate in candidates)
        {
            var url = candidate.Wrap(cfg.ServerManifestUrl);
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                // a slow or blocked manifest costs a few seconds, never the launch
                cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(cfg.ManifestAttemptSeconds, 1, 60)));
                Log.Info($"读取服务端清单（{candidate.Label}）: {url}");
                var json = Http.GetStringAsync(url, cts.Token).GetAwaiter().GetResult();
                var manifest = JsonSerializer.Deserialize<ServerManifest>(json, ServerManifest.JsonOptions);
                if (manifest is null)
                {
                    errors.Add($"{url}: 清单为空");
                    continue;
                }

                Router.NoteManifestSuccess(cfg, candidate.Prefix);
                return (manifest, candidate.Label);
            }
            catch (Exception ex)
            {
                errors.Add($"{url}: {ex.Message}");
                Log.Warn($"读取服务端清单失败（{candidate.Label}）: {ex.Message}");
            }
        }

        if (errors.Count > 0) Log.Warn("清单候选全部失败: " + string.Join(" | ", errors));
        return (null, "");
    }

    /// <summary>
    /// Compares two release versions the way the updater must: positive when <paramref
    /// name="candidate"/> is newer than <paramref name="installed"/>. Unparsable versions
    /// answer 0 ("not newer") so a typo in a manifest can never replace a working install.
    /// </summary>
    public static int CompareVersions(string candidate, string installed)
    {
        if (Version.TryParse((candidate ?? "").Trim(), out var c)
            && Version.TryParse((installed ?? "").Trim(), out var i))
            return c.CompareTo(i);

        Log.Warn($"服务端版本号无法比较（清单 \"{candidate}\" / 本机 \"{installed}\"），按「不更新」处理");
        return 0;
    }

    private static State? ReadState()
    {
        try
        {
            if (!File.Exists(StateFile)) return null;
            return JsonSerializer.Deserialize<State>(File.ReadAllText(StateFile), ServerManifest.JsonOptions);
        }
        catch
        {
            return null;
        }
    }
}
