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
/// Keeps the server package in sync with our own release manifest and returns the
/// directory the runner should start.
/// </summary>
public static class ServerUpdater
{
    private static string StateFile => Path.Combine(Paths.StateDir, "server.json");

    public sealed class State
    {
        public string Version { get; set; } = "";
        public string Entry { get; set; } = "OpenLethe.Server.exe";
    }

    public static (string dir, string entry)? Ensure(LauncherConfig cfg, Route route, CancellationToken ct)
    {
        var state = ReadState();
        var installedDir = state is null ? null : Path.Combine(Paths.ServerDir, state.Version);
        var installedEntry = installedDir is null ? null : Path.Combine(installedDir, state!.Entry);
        var haveInstalled = installedEntry is not null && File.Exists(installedEntry);

        if (!cfg.ServerAutoUpdate)
        {
            if (haveInstalled)
            {
                Log.Info($"服务端自动更新已关闭（ServerUpdateMode=off），沿用已安装版本 {state!.Version}");
                return (installedDir!, state!.Entry);
            }

            Log.Error("服务端自动更新已关闭（ServerUpdateMode=off），且本机没有已安装的服务端；" +
                      $"请把它放到 {Paths.ServerDir}\\<版本>\\ 或把 ServerUpdateMode 改回 on");
            return null;
        }

        // Always ask for the manifest, synchronously: an update has to apply to THIS launch, so a
        // stale package can never be the one that gets started. The request has its own short
        // timeout, so a slow or offline network costs seconds at worst.
        ServerManifest? manifest = null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // short fuse: a slow or blocked manifest costs a few seconds, never the launch
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            manifest = FetchManifest(cfg, route, cts.Token);
        }
        catch (Exception ex)
        {
            if (haveInstalled)
            {
                Log.Warn($"获取服务端清单失败，沿用已安装版本 {state!.Version}: {ex.Message}");
                return (installedDir!, state!.Entry);
            }

            Log.Error("获取服务端清单失败", ex);
            return null;
        }

        if (manifest is null || string.IsNullOrWhiteSpace(manifest.Url))
        {
            if (haveInstalled)
            {
                Log.Warn("服务端清单无效（缺少 url），沿用已安装版本");
                return (installedDir!, state!.Entry);
            }

            Log.Error("服务端清单无效（缺少 url）");
            return null;
        }

        if (haveInstalled)
        {
            var cmp = CompareVersions(manifest.Version, state!.Version);
            if (cmp == 0)
            {
                Log.Info($"服务端已是最新: {state.Version}");
                CleanupOldVersions(state.Version);
                return (installedDir!, state.Entry);
            }

            if (cmp < 0)
            {
                /* The manifest is not newer. Updating would be a downgrade (this is how 0.1.3
                 * became 0.1.2 when releases/latest still pointed at the previous release). */
                Log.Info($"清单版本 {manifest.Version} 低于本机 {state.Version}，跳过（自动更新只升不降）");
                CleanupOldVersions(state.Version);
                return (installedDir!, state.Entry);
            }

            Log.Info($"发现服务端新版本 {manifest.Version}（当前 {state.Version}），现在更新");
        }

        var dir = Path.Combine(Paths.ServerDir, manifest.Version);
        var entry = Path.Combine(dir, manifest.Entry);
        var zip = Path.Combine(Paths.StateDir, $"server-{manifest.Version}.zip");

        try
        {
            var url = route.Wrap(manifest.Url);
            Log.Info($"下载服务端 {manifest.Version}: {url}");
            var progress = Http.Percent("  下载中");
            Http.DownloadAsync(url, zip, ct, progress).GetAwaiter().GetResult();

            if (!string.IsNullOrWhiteSpace(manifest.Sha256))
            {
                var actual = Http.Sha256Of(zip);
                if (!string.Equals(actual, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"sha256 不匹配（期望 {manifest.Sha256}，实际 {actual}）");
            }

            var staging = dir + ".new";
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            Directory.CreateDirectory(staging);
            ZipFile.ExtractToDirectory(zip, staging, overwriteFiles: true);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.Move(staging, dir);

            WriteState(new State { Version = manifest.Version, Entry = manifest.Entry });
            CleanupOldVersions(manifest.Version);
            try { File.Delete(zip); } catch { }

            Log.Info($"服务端安装完成: {manifest.Version}");
            return (dir, manifest.Entry);
        }
        catch (Exception ex)
        {
            Log.Error("服务端更新失败", ex);
            return null;
        }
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

    private static ServerManifest? FetchManifest(LauncherConfig cfg, Route route, CancellationToken ct) {
        var url = route.Wrap(cfg.ServerManifestUrl);
        Log.Info($"读取服务端清单: {url}");
        var json = Http.GetStringAsync(url, ct).GetAwaiter().GetResult();
        return JsonSerializer.Deserialize<ServerManifest>(json, ServerManifest.JsonOptions);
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

    private static void WriteState(State state) =>
        File.WriteAllText(StateFile, JsonSerializer.Serialize(state, ServerManifest.JsonOptions));

    private static void CleanupOldVersions(string keep)
    {
        try
        {
            foreach (var dir in Directory.GetDirectories(Paths.ServerDir))
            {
                var name = Path.GetFileName(dir);
                if (name == keep || name.EndsWith(".new", StringComparison.OrdinalIgnoreCase)) continue;

                // An older build kept the account database inside its own directory. Deleting
                // that directory before the database has been moved out would destroy the
                // player's save, so a directory that still holds one is left alone until the
                // next launch after a successful migration.
                if (File.Exists(Path.Combine(dir, "data", "openlethe.db"))
                    && !File.Exists(ServerRunner.SharedDatabasePath))
                {
                    Log.Warn($"保留旧服务端目录 {name}：里面的账号数据库还没迁移到 {ServerRunner.SharedDatabasePath}");
                    continue;
                }

                Directory.Delete(dir, true);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"清理旧服务端版本失败: {ex.Message}");
        }
    }
}
