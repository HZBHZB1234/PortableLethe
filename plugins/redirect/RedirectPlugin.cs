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
/// </summary>
[BepInPlugin(Guid, "PortableLethe Redirect", Version)]
public sealed class RedirectPlugin : BasePlugin
{
    public const string Guid = "portablelethe.redirect";
    public const string Version = "0.2.1";

    private static Harmony _harmony;

    public override void Load()
    {
        var port = ServerPort.Resolve();
        UrlPatch.Port = port;
        UrlPatch.BlockUnknownHosts = PluginConfig.BlockUnknownHosts;
        UrlPatch.AssetBundleProxy = PluginConfig.AssetBundleProxy;

        _harmony = new Harmony(Guid);
        _harmony.PatchAll(typeof(UrlPatch));

        // Lethe fetches its CDN password over HttpClient, so the SendWebRequest prefix above
        // never sees it - this is the only remaining request that would leave the machine.
        LetheCdnPasswordPatch.TryApply(_harmony);
        AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;

        RedirectLog.Info($"[redirect] 就绪：游戏请求留在本机 http://127.0.0.1:{port}"
                    + $"（客户端版本 {GameVersion.Text}，"
                    + $"其它外网请求：{(UrlPatch.BlockUnknownHosts ? "阻断" : "放行")}，"
                    + $"资源代理：{(UrlPatch.AssetBundleProxy ? "开" : "关")}）");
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

    internal static void TryApply(Harmony harmony)
    {
        if (_applied) return;

        try
        {
            // The shipped Lethe.dll is a merged assembly ("Merged"), so it is found by the type it
            // declares rather than by file name; AccessTools does the assembly scan (and caches it).
            var type = AccessTools.TypeByName("Lethe.Patches.Http");

            var target = type?.GetMethod("GetCdnPassword",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Static);
            if (target is null) return;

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
    private static readonly Lazy<(bool blockUnknownHosts, bool assetBundleProxy)> Values =
        new(Load, LazyThreadSafetyMode.ExecutionAndPublication);

    public static bool BlockUnknownHosts => Values.Value.blockUnknownHosts;

    public static bool AssetBundleProxy => Values.Value.assetBundleProxy;

    private static (bool blockUnknownHosts, bool assetBundleProxy) Load()
    {
        var result = (blockUnknownHosts: true, assetBundleProxy: true);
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
        }
        catch (Exception)
        {
            // unreadable or malformed: the defaults above are what the launcher itself would use
        }

        return result;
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
