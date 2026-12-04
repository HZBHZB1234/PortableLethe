using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using UnityEngine.Networking;

namespace LimbusPrivate.Redirect;

/// <summary>
/// Points the game's own API traffic at the local private server.
///
/// Lethe rewrites a request's host but keeps the original port (443), so a server that only
/// binds one port never sees those requests; binding 80/443 in turn collides with whatever
/// else owns them (game accelerators, IIS, ...). Rewriting host AND port here means the local
/// server only ever has to listen on the single configured port.
///
/// Only the Project Moon API hosts are touched: CDN/asset hosts are left alone (the local
/// server does not carry bundles), and the service keeps its own URLs.
/// </summary>
[BepInPlugin(Guid, "LimbusPrivate Redirect", Version)]
public sealed class RedirectPlugin : BasePlugin
{
    public const string Guid = "limbusprivate.redirect";
    public const string Version = "0.1.0";

    public override void Load()
    {
        var port = ServerPort.Resolve();
        UrlPatch.Port = port;

        var harmony = new Harmony(Guid);
        harmony.PatchAll(typeof(UrlPatch));

        Log.LogInfo($"[redirect] 就绪：游戏 API 请求将改写到 http://127.0.0.1:{port}");
    }
}

/// <summary>Finds the port the launcher actually bound (it can differ from the configured one).</summary>
internal static class ServerPort
{
    private static readonly Regex ServerRootLine =
        new(@"(?m)^\s*ServerRoot\s*=\s*(\S+)", RegexOptions.Compiled);

    public static int Resolve()
    {
        var fromEnv = Parse(Environment.GetEnvironmentVariable("LIMBUSPRIVATE_SERVER_ROOT"));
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

    /// <summary>Project Moon's API hosts. The `-2` variants are the newer names.</summary>
    private static readonly string[] ApiHostSuffixes =
    {
        "limbuscompanyapi.com",
        "limbuscompanyapi-2.com",
    };

    private static readonly HashSet<string> Logged = new();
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

            var rewrite = IsApiHost(uri.Host) || IsLoopbackOnWrongPort(uri);
            if (!rewrite) return;

            var target = $"http://127.0.0.1:{Port}{uri.PathAndQuery}";
            if (string.Equals(target, url, StringComparison.Ordinal)) return;

            __instance.url = target;
            Note(url, target);
        }
        catch (Exception ex)
        {
            if (_quiet) return;
            _quiet = true;
            BepInEx.Logging.Logger.CreateLogSource("LimbusPrivate.Redirect")
                .LogWarning($"[redirect] 改写失败（之后不再重复记录）: {ex.Message}");
        }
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

    /// <summary>Lethe's own rewrite can land on the right host with a stale port (443/8080).</summary>
    private static bool IsLoopbackOnWrongPort(Uri uri) =>
        uri.Port != Port &&
        (uri.Host.Equals("127.0.0.1", StringComparison.Ordinal) ||
         uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));

    private static void Note(string from, string to)
    {
        if (Logged.Count > 200 || !Logged.Add(to))
            return;

        BepInEx.Logging.Logger.CreateLogSource("LimbusPrivate.Redirect")
            .LogInfo($"[redirect] {from} -> {to}");
    }
}
