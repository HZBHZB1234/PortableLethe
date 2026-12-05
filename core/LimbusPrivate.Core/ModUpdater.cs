using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LimbusPrivate.Core;

/// <summary>What the mod sync produced, so the caller can decide whether to launch at all.</summary>
public sealed class ModSyncResult
{
    /// <summary>Required mods that are still absent after the sync attempt.</summary>
    public List<string> Missing { get; } = new();

    public bool Ok => Missing.Count == 0;
}

/// <summary>
/// Keeps the few common mods (Lethe.dll and friends) in sync with the Lethe cloud.
/// Uses ETag so an unchanged mod costs one conditional request. Runs before the
/// chainloader scans BepInEx/plugins, so an updated mod is loaded this launch.
///
/// The cloud redirects to a signed Discord attachment URL, which is unreachable from mainland
/// China; that case falls through to <see cref="DiscordCdn"/> (empty-SNI anycast fetch).
/// </summary>
public static class ModUpdater
{
    private sealed class Entry
    {
        public string? ETag { get; set; }
        public long Size { get; set; }
        public DateTime At { get; set; }
    }

    private static string StateFile => Path.Combine(Paths.StateDir, "mods.json");

    public static ModSyncResult Ensure(LauncherConfig cfg, CancellationToken ct)
    {
        var result = new ModSyncResult();
        if (cfg.Mods.Count == 0)
        {
            CollectMissing(cfg, result);
            return result;
        }

        Directory.CreateDirectory(Paths.PluginsDir);

        var state = ReadState();
        var dirty = false;
        var forceDiscord = cfg.DebugForceDiscordMods ||
                           Environment.GetEnvironmentVariable("LIMBUS_FORCE_DISCORD") == "1";

        foreach (var name in cfg.Mods)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;

            var target = Path.Combine(Paths.PluginsDir, name);
            state.TryGetValue(name, out var known);

            // Per-mod policy: "untracked" means the framework must not check, fetch or replace
            // this file at all; "hold" pins whatever is installed and only fetches once when the
            // file is missing (so a fresh install does not end up without it).
            var policy = cfg.PolicyOf(name);
            if (policy == LauncherConfig.PolicyUntracked)
            {
                Log.Info($"模组策略：{name} 不追踪（框架不检查、不下载）");
                continue;
            }

            if (policy == LauncherConfig.PolicyHold && File.Exists(target))
            {
                Log.Info($"模组策略：{name} 保持持有（保留当前文件，不检查更新）");
                continue;
            }

            var policySuffix = policy == LauncherConfig.PolicyHold ? "（首次获取）" : "";

            try
            {
                if (forceDiscord)
                {
                    if (!TryDiscordChannel(cfg, name, target, ct))
                        throw new IOException("Discord 通道下载失败");
                    state[name] = new Entry { At = DateTime.UtcNow, Size = new FileInfo(target).Length };
                    dirty = true;
                    continue;
                }

                var url = cfg.ModsBaseUrl.TrimEnd('/') + "/" + name;
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (known?.ETag is { Length: > 0 } etag && File.Exists(target))
                    request.Headers.TryAddWithoutValidation("If-None-Match", etag);

                using var response = Http.Client
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    .GetAwaiter().GetResult();

                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    Log.Info($"模组已是最新: {name}");
                    continue;
                }

                response.EnsureSuccessStatusCode();

                var bytes = response.Content.ReadAsByteArrayAsync(ct).GetAwaiter().GetResult();
                if (bytes.Length == 0) throw new IOException("下载到 0 字节");

                var tmp = target + ".tmp";
                File.WriteAllBytes(tmp, bytes);
                ReplaceFile(tmp, target);

                state[name] = new Entry
                {
                    ETag = response.Headers.ETag?.Tag,
                    Size = bytes.Length,
                    At = DateTime.UtcNow,
                };
                dirty = true;
                Log.Info($"模组已更新: {name} ({bytes.Length / 1024} KB){policySuffix}");
            }
            catch (Exception ex)
            {
                Log.Warn($"模组同步失败 {name}: {ex.Message}");

                if (forceDiscord) continue;
                if (TryDiscordChannel(cfg, name, target, ct))
                {
                    state[name] = new Entry { At = DateTime.UtcNow, Size = new FileInfo(target).Length };
                    dirty = true;
                }
            }
        }

        if (dirty) WriteState(state);
        CollectMissing(cfg, result);
        return result;
    }

    /// <summary>
    /// The cloud answers with a 307 to a signed Discord URL. Resolve that redirect ourselves and
    /// fetch it through the empty-SNI channel.
    /// </summary>
    private static bool TryDiscordChannel(LauncherConfig cfg, string name, string target, CancellationToken ct)
    {
        try
        {
            var modsUrl = cfg.ModsBaseUrl.TrimEnd('/') + "/" + name;
            Log.Info($"尝试 Discord 直连通道: {name}");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(25));

            using var request = new HttpRequestMessage(HttpMethod.Get, modsUrl);
            request.Headers.Range = new RangeHeaderValue(0, 0);

            using var response = Http.NoRedirect
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .GetAwaiter().GetResult();

            var location = response.Headers.Location;
            if (location is null)
            {
                Log.Warn($"[discord] {name}: 云端未返回跳转地址（HTTP {(int)response.StatusCode}）");
                return false;
            }

            var signed = location.IsAbsoluteUri ? location : new Uri(new Uri(modsUrl), location);
            if (!DiscordCdn.Accepts(signed.ToString()))
            {
                Log.Warn($"[discord] {name}: 跳转目标不是 Discord CDN ({signed.Host})");
                return false;
            }

            var staging = target + ".dcpart";
            if (!DiscordCdn.TryDownload(signed.ToString(), staging, message => Log.Info(message)))
            {
                try { File.Delete(staging); } catch { }
                return false;
            }

            ReplaceFile(staging, target);
            Log.Info($"模组已更新（Discord 通道）: {name} ({new FileInfo(target).Length / 1024} KB)");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"[discord] {name}: 通道失败 {ex.Message}");
            return false;
        }
    }

    private static void CollectMissing(LauncherConfig cfg, ModSyncResult result)
    {
        foreach (var name in cfg.RequiredMods)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (!File.Exists(Path.Combine(Paths.PluginsDir, name))) result.Missing.Add(name);
        }
    }

    private static void ReplaceFile(string source, string target)
    {
        if (File.Exists(target))
        {
            var backup = target + ".old";
            try { File.Delete(backup); } catch { }
            try { File.Move(target, backup); } catch { }
            File.Move(source, target);
            try { File.Delete(backup); } catch { }
        }
        else
        {
            File.Move(source, target);
        }
    }

    private static Dictionary<string, Entry> ReadState()
    {
        try
        {
            if (File.Exists(StateFile))
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, Entry>>(
                    File.ReadAllText(StateFile), ServerManifest.JsonOptions);
                if (parsed is not null) return parsed;
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"模组状态读取失败: {ex.Message}");
        }

        return new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
    }

    private static void WriteState(Dictionary<string, Entry> state)
    {
        try { File.WriteAllText(StateFile, JsonSerializer.Serialize(state, ServerManifest.JsonOptions)); }
        catch (Exception ex) { Log.Warn($"模组状态写入失败: {ex.Message}"); }
    }
}
