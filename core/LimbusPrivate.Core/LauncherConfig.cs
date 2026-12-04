using System.Text.Json;
using System.Text.Json.Serialization;

namespace LimbusPrivate.Core;

/// <summary>
/// User-facing settings, stored next to the framework in LimbusPrivate/launcher.json.
/// Every field has a working default so a missing/invalid file is not fatal.
/// </summary>
public sealed class LauncherConfig
{
    /// <summary>Loopback port the local server listens on.</summary>
    public int ServerPort { get; set; } = 5180;

    /// <summary>Manifest describing the server package (our own release).</summary>
    public string ServerManifestUrl { get; set; } =
        "https://github.com/HZBHZB1234/OpenLethe/releases/latest/download/server-manifest.json";

    /// <summary>Base URL for the few common mods pulled from the Lethe cloud.</summary>
    public string ModsBaseUrl { get; set; } = "https://api.lethelc.site/";

    /// <summary>Mod file names to keep in sync. Empty file name disables sync.</summary>
    public List<string> Mods { get; set; } = new() { "Lethe.dll", "ModularSkillScripts.dll", "motions.dll" };

    /// <summary>
    /// Diagnostic switch: force the Discord empty-SNI channel even when the normal path works.
    /// Used to verify that channel on a machine that already has a proxy.
    /// </summary>
    public bool DebugForceDiscordMods { get; set; }

    /// <summary>
    /// Mods without which a private-server launch is pointless. If one of these is still
    /// missing after the sync attempt, the launch is refused with a message instead of
    /// dropping the player into a game that cannot log in.
    /// </summary>
    public List<string> RequiredMods { get; set; } = new() { "Lethe.dll" };

    /// <summary>auto | proxy | direct</summary>
    public string AccelMode { get; set; } = "auto";

    /// <summary>Prefixes tried in order when acceleration is used.</summary>
    public List<string> AccelPrefixes { get; set; } = new() { "https://gh-proxy.org/", "https://ghfast.top/" };

    /// <summary>ASP.NET Core runtime used by the server (framework-dependent publish).</summary>
    public string RuntimeVersion { get; set; } = "9.0.11";

    public List<string> RuntimeUrls { get; set; } = new()
    {
        "https://dotnetcli.azureedge.net/dotnet/aspnetcore/Runtime/{version}/aspnetcore-runtime-{version}-win-x64.zip",
        "https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/{version}/aspnetcore-runtime-{version}-win-x64.zip",
    };

    /// <summary>How long to wait for the server to answer /health.</summary>
    public int HealthTimeoutSeconds { get; set; } = 120;

    /// <summary>
    /// What the local server does when the game asks for an asset this machine does not have:
    /// "cdn" (default) fetches it from the official CDN and streams it through, "local" answers
    /// 404 so nothing but the mod list ever leaves the machine.
    /// </summary>
    public string AssetFetchMode { get; set; } = "cdn";

    /// <summary>
    /// Where a missing asset is fetched from in "cdn" mode. Point it at a mirror when the
    /// official CDN is unreachable.
    /// </summary>
    public string AssetCdnBase { get; set; } = "https://download.limbuscompanycdn.org";

    /// <summary>
    /// Value sent as X-Requested-With when fetching a missing asset: the CDN answers 403 to
    /// anything else, and checks it exactly. Only needs touching if the gate value rotates
    /// (the server logs the hint when it sees a 403).
    /// </summary>
    public string AssetCdnHeader { get; set; } = "this_is_header_value";

    /// <summary>
    /// What the local server answers for the Addressables catalog:
    /// "bundled" (default) replays the copy the Steam install carries, which makes the client
    /// consider itself up to date; "cdn" hands out the CDN's newest catalog so the client offers
    /// the content update. "cdn" needs the network and is ignored in AssetFetchMode=local.
    /// </summary>
    public string AssetCatalogSource { get; set; } = "bundled";

    /// <summary>
    /// Whether the redirect plugin routes bundle requests to the local server at all. True keeps
    /// them off third-party mirrors (Lethe rewrites the CDN hosts) and lets the server add the
    /// CDN's gate header on a miss; false leaves bundle URLs exactly as the catalog wrote them.
    /// </summary>
    public bool AssetBundleProxy { get; set; } = true;

    /// <summary>
    /// Whether the in-game redirect plugin aborts requests to hosts it does not know about.
    /// True keeps the game off the wider internet; false lets everything through.
    /// </summary>
    public bool BlockUnknownHosts { get; set; } = true;

    /// <summary>Hook mods may need the server to be up first; keep false unless debugging.</summary>
    public bool SkipServerStart { get; set; }

    [JsonIgnore] public string? LoadedFrom { get; private set; }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static LauncherConfig Load()
    {
        try
        {
            if (File.Exists(Paths.ConfigPath))
            {
                var cfg = JsonSerializer.Deserialize<LauncherConfig>(
                              File.ReadAllText(Paths.ConfigPath), JsonOptions) ?? new LauncherConfig();
                cfg.LoadedFrom = Paths.ConfigPath;
                return cfg;
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"launcher.json 解析失败，使用默认配置: {ex.Message}");
        }

        var fresh = new LauncherConfig { LoadedFrom = Paths.ConfigPath };
        fresh.Save();
        return fresh;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Paths.Root);
            File.WriteAllText(Paths.ConfigPath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception ex)
        {
            Log.Warn($"写入 launcher.json 失败: {ex.Message}");
        }
    }

    public static JsonSerializerOptions SerializerOptions => JsonOptions;
}
