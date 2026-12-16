using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using UnityEngine.Networking;

namespace PortableLethe.Redirect;

/// <summary>
/// One log source for everything this plugin and its patches say. It used to be
/// <c>Logger.CreateLogSource(...)</c> at every call site, and that API appends a new source to the
/// process-wide <c>Logger.Sources</c> each time — with up to a few hundred rewrite lines per launch
/// that is an unbounded list for the rest of the session.
/// </summary>
internal static class RedirectLog
{
    private static readonly BepInEx.Logging.ManualLogSource Source =
        BepInEx.Logging.Logger.CreateLogSource("PortableLethe.Redirect");

    public static void Info(string line) => Source.LogInfo(line);

    public static void Warning(string line) => Source.LogWarning(line);
}

/// <summary>
/// Keeps the game's own traffic on this machine.
///
/// Lethe rewrites a request's host but keeps the original port (443), so a server that only
/// binds one port never sees those requests; binding 80/443 in turn collides with whatever
/// else owns them (game accelerators, IIS, ...). Rewriting host AND port here means the local
/// server only ever has to listen on the single configured port.
///
/// Every rule matches both the original project-moon host and the host Lethe rewrote it to,
/// because Harmony does not promise which of the two prefixes runs first. The three buckets:
///
///   serverinfo list  -> /serverinfos, with the client's version attached (Lethe forwards it
///                       to a third-party JSON whose version list lags behind the game)
///   API / CDN        -> the local server: API paths verbatim, assets under /portablelethe/aa
///   anything else    -> aborted (launcher.json: BlockUnknownHosts), so the game never reaches
///                       third-party services on its own
///
/// It also answers a question the URL rewriting cannot reach: the client treats
/// <c>Application.internetReachability == NotReachable</c> as a hard failure while checking the
/// text/audio patch manifests, before it sends anything. A private-server launch only needs this
/// machine, so that property is fixed at "local area network" (launcher.json:
/// ForceLocalReachability, default on) - otherwise a machine with its network interface down
/// cannot reach the title screen no matter what the local server answers.
/// </summary>
[BepInPlugin(Guid, "PortableLethe Redirect", Version)]
public sealed class RedirectPlugin : BasePlugin
{
    public const string Guid = "portablelethe.redirect";
    public const string Version = "0.4.0";

    private static Harmony _harmony;

#if !COMMUNITY
    /// <summary>Set by the doorstop when the start page picked "official + mods" (see PortableLethe.Core.LaunchMode).</summary>
    private static bool IsOfficialLaunch() =>
        string.Equals(Environment.GetEnvironmentVariable("PORTABLELETH_LAUNCH_MODE")?.Trim(),
                      "official", StringComparison.OrdinalIgnoreCase);
#endif

    public override void Load()
    {
#if !COMMUNITY
        /* Belt and braces: this plugin belongs to BepInEx\plugins, which an official+mods launch
         * never scans. If someone copies it into PortableLethe\official (or the plugin directory
         * switch ever fails in a way that still gets us here), doing nothing is the only safe
         * answer - rewriting the official client's traffic to 127.0.0.1 would break the login. */
        if (IsOfficialLaunch())
        {
            RedirectLog.Warning(
                "[redirect] 官服 + 模组模式：本插件不适用于官服，已停用（它应该放在 BepInEx\\plugins\\）");
            return;
        }
#endif

        var port = ServerPort.Resolve();
        UrlPatch.Port = port;
        UrlPatch.BlockUnknownHosts = PluginConfig.BlockUnknownHosts;
        UrlPatch.AssetBundleProxy = PluginConfig.AssetBundleProxy;

        _harmony = new Harmony(Guid);
        _harmony.PatchAll(typeof(UrlPatch));

        // Lethe fetches its CDN password over HttpClient, so the SendWebRequest prefix above
        // never sees it - this is the only remaining request that would leave the machine.
        LetheCdnPasswordPatch.TryApply(_harmony);

        // The reachability question is asked before any request exists, so it cannot be
        // redirected: it has to be answered.
        if (PluginConfig.ForceLocalReachability) ReachabilityPatch.TryApply(_harmony);

        AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;

        RedirectLog.Info($"[redirect] 就绪：游戏请求留在本机 http://127.0.0.1:{port}"
                    + $"（客户端版本 {GameVersion.Text}，"
                    + $"其它外网请求：{(UrlPatch.BlockUnknownHosts ? "阻断" : "放行")}，"
                    + $"资源代理：{(UrlPatch.AssetBundleProxy ? "开" : "关")}，"
                    + $"网络可达性：{(PluginConfig.ForceLocalReachability ? "固定为局域网" : "跟随系统")}）");
#if COMMUNITY
        RedirectLog.Info("[redirect] 社区版：不改写官服以外的任何目标，未知主机一律阻断，资源只走本机私服");
#endif

        // The panel needs a way in from inside the game: the server is only alive while this
        // process is, so alt-tabbing to a browser is the whole workflow. Failure is only a log
        // line - the launcher's settings dialog can still open the panel without the game.
        DashboardHotkey.Install(this);
    }

    /// <summary>Lethe is downloaded at runtime, so it can also appear after this plugin loads.</summary>
    private static void OnAssemblyLoad(object sender, AssemblyLoadEventArgs args) =>
        LetheCdnPasswordPatch.TryApply(_harmony);
}

/// <summary>
/// Stops Lethe from calling `files.lethelc.site/header-password` (it caches the answer in a
/// static field, so it costs one request per launch - one too many when the goal is "the game
/// talks to nothing but this machine"). The header it feeds is irrelevant locally: our server
/// ignores it, and the value is only needed when a request actually reaches a Lethe mirror.
///
/// Applied by reflection because Lethe is downloaded at runtime and may load after us.
/// </summary>
internal static class LetheCdnPasswordPatch
{
    /// <summary>What that endpoint returns today; mirrors still accept it if one is ever used.</summary>
    private const string KnownValue = "this_is_header_value";

    private static bool _applied;
    private static bool _reported;
    private static bool _missingReported;

    internal static void TryApply(Harmony harmony)
    {
        if (_applied) return;

        try
        {
            // The shipped Lethe.dll is a merged assembly ("Merged"), so it is found by the type it
            // declares rather than by file name; AccessTools does the assembly scan (and caches it).
            var type = AccessTools.TypeByName("Lethe.Patches.Http");
            if (type is null) return; // Lethe may load after us: the AssemblyLoad hook retries

            var target = type.GetMethod("GetCdnPassword",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Static);
            if (target is null)
            {
                if (_missingReported) return;
                _missingReported = true;
                RedirectLog.Warning("[redirect] Lethe.Patches.Http 里没有 GetCdnPassword："
                    + "断网时 Lethe 可能对每个请求同步等待外网并抛异常（换 Lethe 版本后请复查这里）");
                return;
            }

            var prefix = typeof(LetheCdnPasswordPatch).GetMethod(nameof(Prefix),
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

            harmony.Patch(target, prefix: new HarmonyMethod(prefix));
            _applied = true;

            RedirectLog.Info("[redirect] 已停用 Lethe 的 CDN 密码请求（不再访问 files.lethelc.site）");
        }
        catch (Exception ex)
        {
            if (_reported) return;
            _reported = true;
            RedirectLog.Warning($"[redirect] 未能停用 Lethe 的 CDN 密码请求（不影响使用）: {ex.Message}");
        }
    }

    private static bool Prefix(ref string __result)
    {
        __result = KnownValue;
        return false;
    }
}

/// <summary>
/// Answers <c>Application.internetReachability</c> with "local area network" for a private-server
/// launch.
///
/// Why this cannot be solved by redirecting a URL: the client's text/audio patch flow
/// (TextAssetPatchManager) checks reachability *before* it sends anything, and treats
/// NotReachable as a failed check with a popup that has no cancel button - the "network is
/// unstable" screen. A machine with its network interface down therefore never reaches the login
/// scene, even though every request it would make is answered by 127.0.0.1. Reporting the local
/// area network is the truthful answer for this launch: the machine is reachable, just not the
/// internet.
///
/// Off means the client's own answer is left alone (launcher.json: ForceLocalReachability).
/// </summary>
internal static class ReachabilityPatch
{
    private static bool _reported;

    internal static void TryApply(Harmony harmony)
    {
        try
        {
            // `Application` is Unity's, i.e. part of the IL2CPP game assembly: patch the getter
            // rather than each of the client's check sites, which live inside coroutine state
            // machines and would have to be found one by one.
            var target = AccessTools.Method(typeof(UnityEngine.Application), "get_internetReachability");
            if (target is null)
            {
                Report("客户端没有 get_internetReachability，未固定网络可达性");
                return;
            }

            var prefix = new HarmonyMethod(typeof(ReachabilityPatch).GetMethod(
                nameof(Prefix), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static));
            harmony.Patch(target, prefix: prefix);

            RedirectLog.Info("[redirect] 已将网络可达性固定为局域网："
                           + "断网时客户端不再因 NotReachable 判网络故障（ForceLocalReachability=false 可关闭）");
        }
        catch (Exception ex)
        {
            Report("未能固定网络可达性（离线时可能停在「网络状态不稳定」），" + ex.Message);
        }
    }

    private static bool Prefix(ref UnityEngine.NetworkReachability __result)
    {
        __result = UnityEngine.NetworkReachability.ReachableViaLocalAreaNetwork;
        return false;
    }

    private static void Report(string message)
    {
        if (_reported) return;
        _reported = true;
        RedirectLog.Warning("[redirect] " + message);
    }
}

/// <summary>The client's own version, exactly as the game reports it to the serverinfo list.</summary>
internal static class GameVersion
{
    private static string _text;

    public static string Text
    {
        get
        {
            if (_text is not null) return _text;

            try
            {
                _text = UnityEngine.Application.version ?? "";
            }
            catch (Exception)
            {
                _text = "";
            }

            return _text;
        }
    }
}

/// <summary>
/// The two switches the start page owns, read straight from PortableLethe/launcher.json so a
/// manual launch (no launcher) still honours them. Missing/corrupt file = defaults.
///
/// Parsed, not pattern-matched: the start page writes this file with yyjson and the managed core
/// rewrites it with the same keys, so a quoted "BlockUnknownHosts" inside some other value used to
/// answer for the real key (that failure mode is what the 0.1.12 launcher.json incident was).
/// </summary>
internal static class PluginConfig
{
    /// <summary>Read once: the file is final before the game process starts.</summary>
    private static readonly Lazy<(bool blockUnknownHosts, bool assetBundleProxy, bool forceLocalReachability,
            string dashboardHotkey)> Values =
        new(Load, LazyThreadSafetyMode.ExecutionAndPublication);

    public static bool BlockUnknownHosts => Values.Value.blockUnknownHosts;

    public static bool AssetBundleProxy => Values.Value.assetBundleProxy;

    /// <summary>Default on: a private-server launch only needs this machine.</summary>
    public static bool ForceLocalReachability => Values.Value.forceLocalReachability;

    /// <summary>Hotkey that opens the save editor in game; empty disables it.</summary>
    public static string DashboardHotkey => Values.Value.dashboardHotkey;

    private static (bool blockUnknownHosts, bool assetBundleProxy, bool forceLocalReachability,
        string dashboardHotkey) Load()
    {
        var result = (blockUnknownHosts: true, assetBundleProxy: true, forceLocalReachability: true,
            dashboardHotkey: "ctrl+9");
        try
        {
            var path = Path.Combine(Paths.GameRootPath, "PortableLethe", "launcher.json");
            if (!File.Exists(path)) return result;

            using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return result;

            if (TryBool(doc.RootElement, "BlockUnknownHosts", out var block)) result.blockUnknownHosts = block;
            if (TryBool(doc.RootElement, "AssetBundleProxy", out var proxy)) result.assetBundleProxy = proxy;
            if (TryBool(doc.RootElement, "ForceLocalReachability", out var reachability))
                result.forceLocalReachability = reachability;
            /* A present-but-empty string is a deliberate "off", so the value is taken as-is
             * (an absent key keeps the default instead). */
            if (TryString(doc.RootElement, "DashboardHotkey", out var hotkey))
                result.dashboardHotkey = hotkey.Trim();
        }
        catch (Exception)
        {
            // unreadable or malformed: the defaults above are what the launcher itself would use
        }

#if COMMUNITY
        /* These two have no business being switchable in the community build. Letting an unknown
         * host through, or letting bundle requests bypass the local server, is precisely the path
         * that ends at Project Moon's CDN - the one thing this artifact promises not to have. The
         * rest of the file (reachability, hotkey) is still honoured. */
        result.blockUnknownHosts = true;
        result.assetBundleProxy = true;
#endif

        return result;
    }

    /// <summary>Case-insensitive lookup, matching LauncherConfig's own reader.</summary>
    private static bool TryString(JsonElement root, string name, out string value)
    {
        value = "";
        foreach (var property in root.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (property.Value.ValueKind != JsonValueKind.String) return false;
            value = property.Value.GetString() ?? "";
            return true;
        }

        return false;
    }

    /// <summary>Case-insensitive lookup, matching LauncherConfig's own reader.</summary>
    private static bool TryBool(JsonElement root, string name, out bool value)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                value = property.Value.GetBoolean();
                return true;
            }

            break;
        }

        value = false;
        return false;
    }
}

/// <summary>Finds the port the launcher actually bound (it can differ from the configured one).</summary>
internal static class ServerPort
{
    private static readonly Regex ServerRootLine =
        new(@"(?m)^\s*ServerRoot\s*=\s*(\S+)", RegexOptions.Compiled);

    public static int Resolve()
    {
        var fromEnv = Parse(Environment.GetEnvironmentVariable("PORTABLELETHE_SERVER_ROOT"));
        if (fromEnv is { } envPort) return envPort;

        try
        {
            // the launcher writes the ACTUAL port here before BepInEx loads plugins
            var config = Path.Combine(Paths.ConfigPath, "Lethe.cfg");
            if (File.Exists(config))
            {
                var match = ServerRootLine.Match(File.ReadAllText(config));
                var configPort = match.Success ? Parse(match.Groups[1].Value) : (int?)null;
                if (configPort.HasValue) return configPort.Value;
            }
        }
        catch
        {
            // fall through to the default
        }

        return 5180;
    }

    private static int? Parse(string serverRoot)
    {
        if (string.IsNullOrWhiteSpace(serverRoot)) return null;
        return Uri.TryCreate(serverRoot.Trim(), UriKind.Absolute, out var uri) && uri.Port > 0
            ? uri.Port
            : null;
    }
}

internal static class UrlPatch
{
    internal static int Port = 5180;
    internal static bool BlockUnknownHosts = true;
    internal static bool AssetBundleProxy = true;

    /// <summary>Project Moon's API hosts. The `-2` variants are the newer names.</summary>
    private static readonly string[] ApiHostSuffixes =
    {
        "limbuscompanyapi.com",
        "limbuscompanyapi-2.com",
    };

    /// <summary>Hosts whose paths address the Addressables content (catalog + bundles).</summary>
    private static readonly string[] CdnHostSuffixes =
    {
        "limbuscompanycdn.org",
        "cloudfront.net",
    };

    /// <summary>The host the local server replays against when nothing else is known.</summary>
    private const string DefaultCdnHost = "download.limbuscompanycdn.org";

    private static readonly HashSet<string> Logged = new();
    private static readonly HashSet<string> Blocked = new();
    private static readonly HashSet<string> Bypassed = new();
    private static readonly Regex BundleHex = new("[0-9a-fA-F]{32}", RegexOptions.Compiled);
    private static bool _quiet;

    [HarmonyPatch(typeof(UnityWebRequest), "SendWebRequest")]
    [HarmonyPrefix]
    private static void Rewrite(UnityWebRequest __instance)
    {
        try
        {
            var url = __instance.url;
            if (string.IsNullOrEmpty(url)) return;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;

            string target;
            // Uri.IsLoopback, not a hand-written 127.0.0.1/localhost test: the game can also reach
            // us as ::1 / 127.0.0.2, and those used to fall through to the "unknown host" branch,
            // which aborts the request instead of pointing it at the right port.
            if (uri.IsLoopback)
            {
                // Lethe already rewrote this one to the configured server, but it keeps the
                // original port - and our own routes are on that same loopback.
                if (uri.Port == Port) return;

                target = $"http://127.0.0.1:{Port}{uri.PathAndQuery}";
            }
            else if (IsServerInfosRequest(uri))
            {
                target = ServerInfosUrl();
            }
            else if (IsApiHost(uri.Host) || uri.Host.Equals("api.lethelc.site", StringComparison.OrdinalIgnoreCase))
            {
                target = $"http://127.0.0.1:{Port}{uri.PathAndQuery}";
            }
            else if (IsCdnHost(uri.Host) || uri.Host.Equals("assets.lethelc.site", StringComparison.OrdinalIgnoreCase))
            {
                if (!UrlPatch.AssetBundleProxy && IsBundlePath(uri.AbsolutePath))
                {
                    NoteOnce(Bypassed, $"[redirect] 放行资源请求 {uri.Host}{uri.AbsolutePath}");
                    return;
                }

                // The CDN is not one bucket: Addressables content is on `download.`, the FMOD
                // patch manifest on `downloadfmod.`, the localize patch manifest on
                // `downloadcommon.`. Keeping the host in the local path is what lets the server
                // replay the request at the bucket it actually came from.
                target = $"http://127.0.0.1:{Port}/portablelethe/aa/{CdnOrigin(uri.Host)}{uri.AbsolutePath}{uri.Query}";
            }
            else if (BlockUnknownHosts)
            {
                Block(__instance, uri);
                return;
            }
            else
            {
                NoteOnce(Blocked, $"[redirect] 放行未知主机 {uri.Host}");
                return;
            }

            if (string.Equals(target, url, StringComparison.Ordinal)) return;

            __instance.url = target;
            Note(url, target);
        }
        catch (Exception ex)
        {
            if (_quiet) return;
            _quiet = true;
            RedirectLog.Warning($"[redirect] 改写失败（之后不再重复记录）: {ex.Message}");
        }
    }

    private static void Block(UnityWebRequest request, Uri uri)
    {
        try
        {
            request.Abort();
        }
        catch (Exception)
        {
            // nothing to do: the request simply is not sent
        }

        NoteOnce(Blocked, $"[redirect] 已阻断 {uri.Host}{uri.AbsolutePath}");
    }

    /// <summary>
    /// Both shapes of the serverinfo request, because either one may be the first this prefix
    /// sees: the game asks the notice host for `/serverinfos_*`, and Lethe's own prefix turns
    /// that into a raw.githubusercontent path ending in `/serverinfos.json`. Matching both is
    /// what makes the rewrite independent of which prefix Harmony happens to run first - and
    /// the target deliberately does NOT start with `/serverinfos_`, or Lethe would hijack it
    /// back to GitHub.
    /// </summary>
    private static bool IsServerInfosRequest(Uri uri)
    {
        var path = uri.AbsolutePath;
        return path.StartsWith("/serverinfos_", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/serverinfos.json", StringComparison.OrdinalIgnoreCase);
    }

    private static string ServerInfosUrl()
    {
        var version = GameVersion.Text.Trim();
        var query = version.Length == 0 ? "" : "?v=" + Uri.EscapeDataString(version);
        return $"http://127.0.0.1:{Port}/serverinfos{query}";
    }

    private static bool IsApiHost(string host)
    {
        foreach (var suffix in ApiHostSuffixes)
        {
            if (host.Equals(suffix, StringComparison.OrdinalIgnoreCase)) return true;
            if (host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private static bool IsCdnHost(string host)
    {
        foreach (var suffix in CdnHostSuffixes)
        {
            if (host.Equals(suffix, StringComparison.OrdinalIgnoreCase)) return true;
            if (host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>
    /// The bucket the local server should fetch from. Lethe's own mirror is a stand-in for the
    /// main bucket, so it maps back to it; every other accepted CDN host is kept verbatim so a
    /// patch manifest request never silently turns into a 404 on the wrong bucket.
    /// </summary>
    private static string CdnOrigin(string host) =>
        host.Equals("assets.lethelc.site", StringComparison.OrdinalIgnoreCase)
            ? DefaultCdnHost
            : host.ToLowerInvariant();

    /// <summary>
    /// A bundle as Addressables names it (`&lt;name&gt;_&lt;32hex&gt;.bundle`), which is what
    /// `AssetBundleProxy=false` is allowed to leave alone. The catalog and any data-patch file
    /// still go to the local server, because those decide whether the client thinks it is up
    /// to date at all.
    /// </summary>
    private static bool IsBundlePath(string absolutePath)
    {
        var name = Path.GetFileName(absolutePath);
        return name.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase)
            || BundleHex.IsMatch(name);
    }

    private static void Note(string from, string to)
    {
        if (Logged.Count > 200 || !Logged.Add(to))
            return;

        RedirectLog.Info($"[redirect] {from} -> {to}");
    }

    private static void NoteOnce(HashSet<string> seen, string line)
    {
        if (seen.Count > 100 || !seen.Add(line))
            return;

        RedirectLog.Info(line);
    }
}
