using System.Text.Json;
using System.Text.Json.Serialization;

namespace PortableLethe.Core;

/// <summary>
/// User-facing settings, stored next to the framework in PortableLethe/launcher.json.
/// Every field has a working default so a missing/invalid file is not fatal.
/// </summary>
public sealed class LauncherConfig
{
    /// <summary>Check and download the newest version on every launch (the default).</summary>
    public const string PolicyAuto = "auto";

    /// <summary>Keep whatever is installed; only fetch once if the file is missing.</summary>
    public const string PolicyHold = "hold";

    /// <summary>The framework does not check, fetch or replace this file at all.</summary>
    public const string PolicyUntracked = "untracked";

    /// <summary>Mods that may never be untracked: without them a private-server launch is pointless.</summary>
    private static readonly string[] AlwaysTracked = { "Lethe.dll" };

    /// <summary>Loopback port the local server listens on.</summary>
    public int ServerPort { get; set; } = 5180;

    /// <summary>
    /// Manifest describing the framework (launcher) package itself. Also used by the native
    /// start page, which does the version check/download/extraction on its own.
    /// </summary>
#if COMMUNITY
    /// <remarks>
    /// Empty: this artifact has no native launcher to update, and no self-update path at all.
    /// Keeping the URL out of the binary is also what makes the egress audit meaningful.
    /// </remarks>
    public string FrameworkManifestUrl { get; set; } = "";
#else
    public string FrameworkManifestUrl { get; set; } =
        "https://github.com/HZBHZB1234/PortableLethe/releases/latest/download/framework-manifest.json";
#endif

    /// <summary>
    /// "on" (default) or "off": whether the start page checks for a newer framework at launch.
    /// "off" means the page does not touch the network at all; the settings dialog can still
    /// check manually.
    /// </summary>
    public string FrameworkUpdateMode { get; set; } = "on";

    /// <summary>
    /// UI language of the native start page: "auto" (default, follows the system UI language)
    /// or a concrete tag such as "zh-Hans" / "en-US" / any tag with a
    /// PortableLethe\i18n\&lt;tag&gt;.json override file.
    /// </summary>
    public string Language { get; set; } = "auto";

    /// <summary>Manifest describing the server package (our own release).</summary>
    public string ServerManifestUrl { get; set; } =
        "https://github.com/HZBHZB1234/OpenLethe/releases/latest/download/server-manifest.json";

    /// <summary>
    /// "on" (default) or "off": whether the server package is updated from the manifest.
    /// "on" only ever moves forward — a manifest version that is not strictly newer is
    /// skipped, so a stale release can never replace a newer installed build.
    /// </summary>
    public string ServerUpdateMode { get; set; } = "on";

    /// <summary>Anything but "off" means the updater may run.</summary>
    [JsonIgnore]
    public bool ServerAutoUpdate =>
        !string.Equals((ServerUpdateMode ?? "").Trim(), "off", StringComparison.OrdinalIgnoreCase);

    /// <summary>Base URL for the few common mods pulled from the Lethe cloud.</summary>
#if COMMUNITY
    /// <remarks>
    /// Empty here, and not read by any path this build compiles: the artifact carries no mod
    /// cloud at all, so a reviewer scanning it finds only the asset mirror and the release hosts.
    /// </remarks>
    public string ModsBaseUrl { get; set; } = "";
#else
    public string ModsBaseUrl { get; set; } = "https://api.lethelc.site/";
#endif

    /// <summary>Mod file names to keep in sync. Empty file name disables sync.</summary>
#if COMMUNITY
    /// <remarks>
    /// Always empty here: the community artifact does no mod sync at all. The client it is
    /// installed into is the Lethe client, whose own updater owns those files - and replacing
    /// Lethe.dll from here would invalidate the reflection the redirect plugin patches
    /// (it matches one exact Lethe build).
    /// </remarks>
    public List<string> Mods { get; set; } = new();
#else
    public List<string> Mods { get; set; } = new() { "Lethe.dll", "ModularSkillScripts.dll", "motions.dll" };
#endif

    /// <summary>
    /// Diagnostic switch: force the Discord empty-SNI channel even when the normal path works.
    /// Used to verify that channel on a machine that already has a proxy.
    /// </summary>
    public bool DebugForceDiscordMods { get; set; }

    /// <summary>
    /// Hotkey that opens the save editor while the game runs, e.g. <c>ctrl+9</c>
    /// (<c>ctrl</c>/<c>alt</c>/<c>shift</c> + <c>F1-F12</c>/<c>A-Z</c>/<c>0-9</c>). An empty
    /// value disables it; the launcher's settings dialog opens the same panel without the game.
    /// This class only keeps the key in the file (and in a freshly created one): the reader is
    /// the redirect plugin, which cannot reference this assembly - so the key name is a contract.
    /// </summary>
    public string DashboardHotkey { get; set; } = "ctrl+9";

    /// <summary>
    /// Mods without which a private-server launch is pointless. If one of these is still
    /// missing after the sync attempt, the launch is refused with a message instead of
    /// dropping the player into a game that cannot log in.
    /// </summary>
#if COMMUNITY
    /// <remarks>Empty here: nothing is required from the network, and nothing is downloaded.</remarks>
    public List<string> RequiredMods { get; set; } = new();
#else
    public List<string> RequiredMods { get; set; } = new() { "Lethe.dll" };
#endif

    /// <summary>auto | proxy | direct</summary>
    public string AccelMode { get; set; } = "auto";

    /// <summary>Prefixes tried in order when acceleration is used.</summary>
    public List<string> AccelPrefixes { get; set; } = new() { "https://gh-proxy.org/", "https://ghfast.top/" };

    /// <summary>
    /// Where the egress country is looked up. All are asked at once and the first usable answer
    /// wins — a single source is enough. The list mixes one domestic endpoint (reachable exactly
    /// when the overseas ones are not) with several overseas ones; when a source reports an IP
    /// but no country, the embedded CN route table decides. This only orders candidates: a wrong
    /// or missing answer costs a few seconds, never a launch.
    /// </summary>
#if COMMUNITY
    /// <remarks>
    /// Empty in the community build: those six endpoints are third-party telemetry this artifact
    /// has no reason to contact. The order then falls back to "mirror first, direct as backup"
    /// (Router.PlanFor treats an unknown verdict as China-like), which is the safe direction here.
    /// </remarks>
    public List<string> GeoEndpoints { get; set; } = new();
#else
    public List<string> GeoEndpoints { get; set; } = new()
    {
        "https://myip.ipip.net",
        "https://www.cloudflare.com/cdn-cgi/trace",
        "https://api.country.is/",
        "https://ipinfo.io/country",
        "https://ipwho.is/",
        "https://api.ip.sb/geoip",
    };
#endif

    /// <summary>Per-source budget for the country lookup; sources run concurrently.</summary>
    public int GeoTimeoutSeconds { get; set; } = 4;

    /// <summary>
    /// Bytes fetched per candidate when proving that a channel really delivers (a ranged GET of
    /// the actual release asset). 256 KB on purpose: a connection that is reset mid-transfer
    /// hands out the first few tens of kilobytes happily and then crawls — a 64 KB probe called
    /// exactly that "fine" (measured: 64 KB at 27 KB/s, 256 KB at 2 KB/s, same URL, same minute).
    /// </summary>
    public int ProbeBytes { get; set; } = 256 * 1024;

    /// <summary>Budget for each capability probe. A candidate slower than this is not usable.</summary>
    public int ProbeDeadlineSeconds { get; set; } = 8;

    /// <summary>
    /// How long the egress-country lookup is reused. Six hours: the answer only orders
    /// candidates, it changes rarely, and it is fetched lazily — only when a download is really
    /// going to happen (see Router). The same window covers the "which channel served the
    /// manifest last time" memory, so a mainland machine stops paying a direct-connection stall
    /// on every launch.
    /// </summary>
    public int GeoCacheMinutes { get; set; } = 360;

    /// <summary>
    /// How long a capability-probe result for a given asset is reused. Short on purpose: it is
    /// evidence about the current network, and any download failure wipes it anyway.
    /// </summary>
    public int ProbeCacheMinutes { get; set; } = 30;

    /// <summary>
    /// Per-attempt budget for the (tiny) server manifest. 8 s because a blackholed connection
    /// still has to time out before the next candidate gets its turn.
    /// </summary>
    public int ManifestAttemptSeconds { get; set; } = 8;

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
    /// 404 so nothing but the mod list ever leaves the machine, and "private" only ever talks to
    /// the configured private mirror (`AssetCdnBase` / `AssetCdnMap`) and answers 404 rather than
    /// falling back to Project Moon. The community build defaults to "private"; see docs/10.
    /// </summary>
#if COMMUNITY
    public string AssetFetchMode { get; set; } = "private";
#else
    public string AssetFetchMode { get; set; } = "cdn";
#endif

    /// <summary>
    /// Where a missing asset is fetched from in "cdn" mode. Point it at a mirror when the
    /// official CDN is unreachable. In "private" mode this IS the upstream (and must not be an
    /// official host, or the server refuses to start).
    /// </summary>
#if COMMUNITY
    public string AssetCdnBase { get; set; } = "https://assets.lethelc.site";
#else
    public string AssetCdnBase { get; set; } = "https://download.limbuscompanycdn.org";
#endif

    /// <summary>
    /// Per-bucket upstream overrides for "private" mode: `host=base;host=base`. The community
    /// mirror carries the Addressables bucket only, so the two patch-manifest buckets can be
    /// pointed elsewhere (or served from `state\aacache\files`). Empty = every bucket uses
    /// <see cref="AssetCdnBase"/>.
    /// </summary>
    public string AssetCdnMap { get; set; } = "";

    /// <summary>
    /// Value sent as X-Requested-With when fetching a missing asset: the CDN answers 403 to
    /// anything else, and checks it exactly. Only needs touching if the gate value rotates
    /// (the server logs the hint when it sees a 403).
    /// </summary>
    public string AssetCdnHeader { get; set; } = "this_is_header_value";

    /// <summary>
    /// What the local server answers for the Addressables catalog: "cdn" (default) replays the
    /// CDN's copy - the same bytes vanilla receives, so the client's content check matches the
    /// bundle cache it was filled from; "bundled" replays the copy the Steam install carries,
    /// which is the offline answer (a failed CDN fetch falls back to it anyway). Ignored in
    /// AssetFetchMode=local, which always replays the bundled copy.
    /// </summary>
    public string AssetCatalogSource { get; set; } = "cdn";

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

    /// <summary>
    /// Keys this class does not model - including the per-mod policy keys
    /// (<c>ModPolicy.&lt;file name&gt;</c>). Kept so a save does not drop what the start page
    /// wrote, and so the mod list stays data rather than code.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement> Extra { get; set; } = new();

    /// <summary>
    /// The update policy for one mod file: <see cref="PolicyAuto"/>, <see cref="PolicyHold"/> or
    /// <see cref="PolicyUntracked"/>.
    ///
    /// Two rules override what the file says, because breaking them leaves the launch broken:
    /// a required mod may never be untracked (it would then be missing and the launch refused),
    /// and `Lethe.dll` is required by definition (the client cannot log in without it). Both are
    /// coerced to auto and reported, rather than silently ignored.
    /// </summary>
    public string PolicyOf(string mod)
    {
        var key = "ModPolicy." + mod;
        var policy = Extra is not null && Extra.TryGetValue(key, out var value)
                     && value.ValueKind == JsonValueKind.String
            ? (value.GetString() ?? "").Trim().ToLowerInvariant()
            : PolicyAuto;

        if (policy is not (PolicyAuto or PolicyHold or PolicyUntracked))
        {
            Log.Warn($"模组策略 {mod}=\"{policy}\" 不是 auto/hold/untracked，按 auto 处理");
            return PolicyAuto;
        }

        if (policy == PolicyUntracked && IsAlwaysTracked(mod))
        {
            Log.Warn($"模组 {mod} 是必需模组，不能设为不追踪，按 auto 处理");
            return PolicyAuto;
        }

        return policy;
    }

    /// <summary>Stores a policy in memory; the caller decides when to <see cref="Save"/>.</summary>
    public void SetPolicy(string mod, string policy)
    {
        Extra["ModPolicy." + mod] = JsonSerializer.SerializeToElement(
            policy == PolicyUntracked && IsAlwaysTracked(mod) ? PolicyAuto : policy);
    }

    private bool IsAlwaysTracked(string mod) =>
        AlwaysTracked.Any(m => string.Equals(m, mod, StringComparison.OrdinalIgnoreCase))
        || (RequiredMods ?? new()).Any(m => string.Equals(m, mod, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Rewrites every policy key of a tracked mod to its effective value, so a hand-edited file
    /// (garbage value, or an untracked required mod) is corrected on disk at the next save
    /// instead of being coerced forever at read time.
    /// </summary>
    private void NormalizePolicies()
    {
        foreach (var mod in Mods ?? new())
        {
            if (string.IsNullOrWhiteSpace(mod)) continue;
            SetPolicy(mod, PolicyOf(mod));
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static LauncherConfig Load()
    {
        if (!File.Exists(Paths.ConfigPath))
        {
            var created = new LauncherConfig { LoadedFrom = Paths.ConfigPath };
            created.Save();
            return created;
        }

        try
        {
            var cfg = JsonSerializer.Deserialize<LauncherConfig>(
                          File.ReadAllText(Paths.ConfigPath), JsonOptions)
                      ?? throw new JsonException("反序列化结果为空");
            cfg.LoadedFrom = Paths.ConfigPath;
            cfg.NormalizePolicies();
            return cfg;
        }
        catch (Exception ex)
        {
            /* A file that cannot be parsed must never cost the user their settings, so it is
             * backed up and left alone: this run continues on in-memory defaults and nothing is
             * written back. (The native settings dialog used to write JSON without the comma
             * before an appended key, which is exactly how a good file turned into this.) */
            var backup = BackupBrokenConfig();
            Log.Warn($"launcher.json 解析失败，本次使用默认配置（原文件未改动）: {ex.Message}");
            if (ex is JsonException json) Log.Warn(DescribeBadLine(json));
            if (backup is not null) Log.Warn($"原文件已备份为 {backup}");
            return new LauncherConfig();
        }
    }

    /// <summary>Copies the unparsable file next to itself; returns the backup path.</summary>
    private static string? BackupBrokenConfig()
    {
        try
        {
            var backup = Paths.ConfigPath + ".bad-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            File.Copy(Paths.ConfigPath, backup, overwrite: true);
            return backup;
        }
        catch (Exception ex)
        {
            Log.Warn($"备份 launcher.json 失败: {ex.Message}");
            return null;
        }
    }

    /// <summary>Points at the offending line and shows its text with a caret.</summary>
    private static string DescribeBadLine(JsonException ex)
    {
        try
        {
            var lines = File.ReadAllLines(Paths.ConfigPath);
            var index = (int)(ex.LineNumber ?? 0); /* 0-based */
            if (index < 0 || index >= lines.Length) return "（出错行超出文件范围）";

            var text = lines[index];
            var sb = new System.Text.StringBuilder();
            sb.Append($"第 {index + 1} 行: {text}");

            var column = (int)(ex.BytePositionInLine ?? 0);
            if (column >= 0 && column <= text.Length)
                sb.Append("\n").Append(new string(' ', column)).Append('^');
            return sb.ToString();
        }
        catch
        {
            return "（无法读取出错行）";
        }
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
