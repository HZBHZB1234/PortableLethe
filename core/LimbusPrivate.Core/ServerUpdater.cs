using System.IO.Compression;
using System.Text.Json;

namespace LimbusPrivate.Core;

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
        if (state is not null)
        {
            var installed = Path.Combine(Paths.ServerDir, state.Version);
            var entryPath = Path.Combine(installed, state.Entry);
            if (File.Exists(entryPath))
            {
                Log.Info($"服务端已就绪: {state.Version}");
                TryFetchManifestInBackground(cfg, route, ct);
                return (installed, state.Entry);
            }
        }

        ServerManifest? manifest;
        try
        {
            manifest = FetchManifest(cfg, route, ct);
        }
        catch (Exception ex)
        {
            Log.Error("获取服务端清单失败", ex);
            return null;
        }

        if (manifest is null || string.IsNullOrWhiteSpace(manifest.Url))
        {
            Log.Error("服务端清单无效（缺少 url）");
            return null;
        }

        if (state is not null && state.Version == manifest.Version)
        {
            Log.Warn($"服务端状态与清单一致但文件缺失，重新安装 {manifest.Version}");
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

    private static ServerManifest? FetchManifest(LauncherConfig cfg, Route route, CancellationToken ct)
    {
        var url = route.Wrap(cfg.ServerManifestUrl);
        Log.Info($"读取服务端清单: {url}");
        var json = Http.GetStringAsync(url, ct).GetAwaiter().GetResult();
        return JsonSerializer.Deserialize<ServerManifest>(json, ServerManifest.JsonOptions);
    }

    /// <summary>Checks for a newer release without blocking startup.</summary>
    private static void TryFetchManifestInBackground(LauncherConfig cfg, Route route, CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var json = await Http.GetStringAsync(route.Wrap(cfg.ServerManifestUrl), ct).ConfigureAwait(false);
                var manifest = JsonSerializer.Deserialize<ServerManifest>(json, ServerManifest.JsonOptions);
                var current = ReadState();
                if (manifest is not null && current is not null && manifest.Version != current.Version)
                    Log.Info($"发现服务端新版本 {manifest.Version}（当前 {current.Version}），下次启动更新");
            }
            catch
            {
                // offline is fine
            }
        }, ct);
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
                Directory.Delete(dir, true);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"清理旧服务端版本失败: {ex.Message}");
        }
    }
}
