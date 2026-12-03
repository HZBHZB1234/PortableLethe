using System.Net;
using System.Text.Json;

namespace LimbusPrivate.Core;

/// <summary>
/// Keeps the few common mods (Lethe.dll and friends) in sync with the Lethe cloud.
/// Uses ETag so an unchanged mod costs one conditional request. Runs before the
/// chainloader scans BepInEx/plugins, so an updated mod is loaded this launch.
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

    public static void Ensure(LauncherConfig cfg, CancellationToken ct)
    {
        if (cfg.Mods.Count == 0) return;
        Directory.CreateDirectory(Paths.PluginsDir);

        var state = ReadState();
        var dirty = false;

        foreach (var name in cfg.Mods)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            var url = cfg.ModsBaseUrl.TrimEnd('/') + "/" + name;
            var target = Path.Combine(Paths.PluginsDir, name);

            state.TryGetValue(name, out var known);
            try
            {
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
                var tmp = target + ".tmp";
                File.WriteAllBytes(tmp, bytes);
                ReplaceFile(tmp, target);

                var newTag = response.Headers.ETag?.Tag;
                state[name] = new Entry { ETag = newTag, Size = bytes.Length, At = DateTime.UtcNow };
                dirty = true;
                Log.Info($"模组已更新: {name} ({bytes.Length / 1024} KB)");
            }
            catch (Exception ex)
            {
                // a missing/offline cloud must never stop the launch
                Log.Warn($"模组同步失败 {name}: {ex.Message}");
            }
        }

        if (dirty) WriteState(state);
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
