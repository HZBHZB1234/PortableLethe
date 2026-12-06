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
///
/// Every network step walks the candidate list from <see cref="RoutePlan"/> instead of betting
/// the launch on one channel: the manifest is fetched through the first prefix that answers,
/// and the package itself is fetched after a capability probe has proved which candidate really
/// delivers bytes. A truncated transfer keeps its <c>.part</c>, so the next attempt (even on a
/// different candidate) resumes by range instead of starting over.
/// </summary>
public static class ServerUpdater
{
    private static string StateFile => Path.Combine(Paths.StateDir, "server.json");

    public sealed class State
    {
        public string Version { get; set; } = "";
        public string Entry { get; set; } = "OpenLethe.Server.exe";
    }

    public static (string dir, string entry)? Ensure(LauncherConfig cfg, CancellationToken ct)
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

        // Stage 1: the manifest. Tiny object, and most launches need no update at all, so this is
        // plain configuration order (direct -> prefixes) with no country lookup and no probing.
        var (manifest, manifestChannel) = FetchManifestWithFallback(cfg, ct);
        if (manifest is null)
        {
            if (haveInstalled)
            {
                Log.Warn($"获取服务端清单失败，沿用已安装版本 {state!.Version}");
                return (installedDir!, state!.Entry);
            }

            Log.Error("获取服务端清单失败，且本机没有已安装版本");
            return null;
        }

        if (string.IsNullOrWhiteSpace(manifest.Url))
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
                Log.Info($"服务端已是最新: {state.Version}（清单经 {manifestChannel}）");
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
