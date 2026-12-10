namespace PortableLethe.Core;

/// <summary>
/// Resolves every path the framework touches. The game directory is the process
/// executable's directory (doorstop fixes CWD to it, but we never rely on CWD).
/// </summary>
public static class Paths
{
    public static string GameDir { get; private set; } = "";
    public static string Root => Path.Combine(GameDir, "PortableLethe");
    public static string StateDir => Path.Combine(Root, "state");
    public static string LogsDir => Path.Combine(Root, "logs");
    public static string RuntimeDir => Path.Combine(Root, "runtime");
    public static string ServerDir => Path.Combine(Root, "server");
    public static string StaticDir => Path.Combine(Root, "static");
    public static string BepInExDir => Path.Combine(GameDir, "BepInEx");
    public static string PluginsDir => Path.Combine(BepInExDir, "plugins");

    /// <summary>
    /// Official-client plugin directory. Only the "official + mods" launch reads it: BepInEx's
    /// plugin discovery is pointed here instead of <see cref="PluginsDir"/>, so the private
    /// mods (Lethe.dll, the redirect plugin) are never scanned on an official launch.
    /// </summary>
    public static string OfficialPluginsDir => Path.Combine(Root, "official");

    public static string ConfigPath => Path.Combine(Root, "launcher.json");

    public static void Initialize(string? gameDir = null)
    {
        Resolve(gameDir);
        EnsurePrivateDirs();
    }

    /// <summary>
    /// Resolves <see cref="GameDir"/> only, without creating anything. Used by launches that
    /// must not grow the private-server skeleton (official + mods: no server, runtime or
    /// static-data directories are ever used there).
    /// </summary>
    public static void Resolve(string? gameDir = null) => GameDir = gameDir ?? ResolveGameDir();

    /// <summary>Directories the private-server pipeline owns; created on a private launch.</summary>
    public static void EnsurePrivateDirs()
    {
        foreach (var dir in new[] { Root, StateDir, LogsDir, ServerDir, RuntimeDir, StaticDir })
            Directory.CreateDirectory(dir);
    }

    private static string ResolveGameDir()
    {
        // doorstop exports the game executable path before anything managed runs
        var processPath = Environment.GetEnvironmentVariable("DOORSTOP_PROCESS_PATH");
        if (!string.IsNullOrWhiteSpace(processPath))
        {
            var dir = Path.GetDirectoryName(processPath);
            if (!string.IsNullOrEmpty(dir)) return dir;
        }

        var exe = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exe)) return Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory;

        return AppContext.BaseDirectory;
    }
}
