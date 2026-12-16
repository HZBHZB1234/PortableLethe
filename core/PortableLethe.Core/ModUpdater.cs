using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace PortableLethe.Core;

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
#if !COMMUNITY
        var forceDiscord = cfg.DebugForceDiscordMods ||
                           Environment.GetEnvironmentVariable("LIMBUS_FORCE_DISCORD") == "1";
#endif

        /* What this run is actually going to look at. A policy that skips a mod (untracked, or
         * hold with the file already there) must not inflate the [i/N] counter: N is what the
         * player is waiting for, not the length of the configured list. */
        var names = cfg.Mods.Where(name => !string.IsNullOrWhiteSpace(name)).ToList();
        var planned = names.Where(name => WillCheck(cfg, name)).ToList();
        if (planned.Count > 0)
            Log.Info($"模组同步：{planned.Count} 个（{string.Join(", ", planned)}）");

        var index = 0;
        var latest = 0;
        var updated = 0;
        var failed = 0;

        foreach (var name in names)
        {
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
            var label = $"模组 [{++index}/{planned.Count}] {name}";
            Log.Info($"{label}：检查更新…");

            try
            {
#if !COMMUNITY
                if (forceDiscord)
                {
                    if (!TryDiscordChannel(cfg, name, target, ct, label))
                        throw new IOException("Discord 通道下载失败");
                    state[name] = new Entry { At = DateTime.UtcNow, Size = new FileInfo(target).Length };
                    dirty = true;
                    updated++;
                    continue;
                }
#endif

                var url = cfg.ModsBaseUrl.TrimEnd('/') + "/" + name;
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (known?.ETag is { Length: > 0 } etag && File.Exists(target))
                    request.Headers.TryAddWithoutValidation("If-None-Match", etag);

                using var response = Http.Client
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    .GetAwaiter().GetResult();

                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    latest++;
                    Log.Info($"{label}：已是最新");
                    continue;
                }

                response.EnsureSuccessStatusCode();

                var total = response.Content.Headers.ContentLength ?? -1;
                Log.Info(total > 0
                    ? $"{label}：需要下载（{Http.Size(total)}）"
                    : $"{label}：需要下载（大小未知）");

                var watch = Stopwatch.StartNew();
                var tmp = target + ".tmp";
                long bytes;
                try
                {
                    var progress = Http.ByteProgress($"{label}：下载中", total);
                    bytes = Http.SaveContentAsync(response, tmp, progress, ct).GetAwaiter().GetResult();
                    if (bytes == 0) throw new IOException("下载到 0 字节");
                    ReplaceFile(tmp, target);
                }
                catch
                {
                    try { File.Delete(tmp); } catch { }
                    throw;
                }
                watch.Stop();

                state[name] = new Entry
                {
                    ETag = response.Headers.ETag?.Tag,
                    Size = bytes,
                    At = DateTime.UtcNow,
                };
                dirty = true;
                updated++;
                Log.Info($"{label}：完成（{Http.Size(bytes)}，用时 {watch.Elapsed.TotalSeconds:0.0} s）{policySuffix}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // the launch is out of time (Boot's 15 minutes): stop instead of trying the
                // remaining mods with a token that is already cancelled
                throw;
            }
            catch (Exception ex)
            {
                Log.Warn($"{label}：同步失败（{ex.Message}）");

#if !COMMUNITY
                if (!forceDiscord && TryDiscordChannel(cfg, name, target, ct, label))
                {
                    state[name] = new Entry { At = DateTime.UtcNow, Size = new FileInfo(target).Length };
                    dirty = true;
                    updated++;
                    continue;
                }
#endif
                failed++;
            }
        }

        if (dirty) WriteState(state);
        CollectMissing(cfg, result);
        Log.Info($"模组同步完成：已是最新 {latest}，已更新 {updated}，失败 {failed}"
                 + (result.Missing.Count > 0 ? $"，仍缺失：{string.Join(", ", result.Missing)}" : ""));
        return result;
    }

    /// <summary>Whether a mod takes one of the [i/N] slots, i.e. whether any work happens for it.</summary>
    private static bool WillCheck(LauncherConfig cfg, string name)
    {
        var policy = cfg.PolicyOf(name);
        if (policy == LauncherConfig.PolicyUntracked) return false;
        if (policy == LauncherConfig.PolicyHold && File.Exists(Path.Combine(Paths.PluginsDir, name))) return false;
        return true;
    }

    /// <summary>
    /// The cloud answers with a 307 to a signed Discord URL. Resolve that redirect ourselves and
    /// fetch it through the empty-SNI channel.
    /// </summary>
#if !COMMUNITY
    private static bool TryDiscordChannel(LauncherConfig cfg, string name, string target, CancellationToken ct,
                                          string label)
    {
        try
        {
            var modsUrl = cfg.ModsBaseUrl.TrimEnd('/') + "/" + name;
            Log.Info($"{label}：尝试 Discord 直连通道");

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
                Log.Warn($"{label}：云端未返回跳转地址（HTTP {(int)response.StatusCode}）");
                return false;
            }

            var signed = location.IsAbsoluteUri ? location : new Uri(new Uri(modsUrl), location);
            if (!DiscordCdn.Accepts(signed.ToString()))
            {
                Log.Warn($"{label}：跳转目标不是 Discord CDN ({signed.Host})");
                return false;
            }

            var staging = target + ".dcpart";
            if (!DiscordCdn.TryDownload(signed.ToString(), staging, message => Log.Info(message), label))
            {
                try { File.Delete(staging); } catch { }
                return false;
            }

            ReplaceFile(staging, target);
            Log.Info($"{label}：完成（Discord 通道，{Http.Size(new FileInfo(target).Length)}）");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"{label}：Discord 通道失败（{ex.Message}）");
            return false;
        }
    }
#endif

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
