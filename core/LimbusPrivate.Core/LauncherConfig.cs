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
