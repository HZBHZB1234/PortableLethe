using System.Text;

namespace PortableLethe.Core;

/// <summary>
/// Points the Lethe client plugin at our local server before BepInEx loads plugins.
/// Runs inside the preloader patcher, which is earlier than any plugin's ConfigFile
/// is constructed, so the edited values are what the plugin reads this launch.
/// </summary>
public static class LetheConfig
{
    private const string Section = "[General]";

    /// <summary>
    /// <paramref name="haveToken"/> tells Lethe where the credential comes from: with a token in
    /// LETHE_TOKEN the browser login is skipped; without one we ask it to run the browser flow
    /// against ServerRoot (the only other way to sign in on a private server).
    /// </summary>
    public static void Ensure(int port, bool haveToken)
    {
        var path = Path.Combine(Paths.BepInExDir, "config", "Lethe.cfg");
        var serverRoot = ServerRunner.BaseUrl(port);

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var lines = File.Exists(path)
                ? File.ReadAllLines(path, Encoding.UTF8).ToList()
                : new List<string> { Section };

            if (!lines.Any(l => l.Trim().Equals(Section, StringComparison.OrdinalIgnoreCase)))
                lines.Insert(0, Section);

            SetKey(lines, "ServerRoot", serverRoot);
            SetKey(lines, "IgnoreLauncherToken", haveToken ? "false" : "true");

            File.WriteAllLines(path, lines, new UTF8Encoding(false));

            /* The redirect plugin used to have to parse Lethe.cfg to learn the port the server
             * really bound (the configured one is only a preference - FindFreePort may have moved
             * it). Publishing the same value as a variable of this process keeps the plugin
             * independent of another mod's config file. */
            Environment.SetEnvironmentVariable("PORTABLELETHE_SERVER_ROOT", serverRoot);

            Log.Info($"Lethe.cfg 指向本机服务端: {serverRoot}（登录方式: {(haveToken ? "本地令牌" : "浏览器")}）");
        }
        catch (Exception ex)
        {
            Log.Warn($"写入 Lethe.cfg 失败（插件可能连向官服）: {ex.Message}");
        }
    }

    private static void SetKey(List<string> lines, string key, string value)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (!IsKey(lines[i], key)) continue;
            lines[i] = $"{key} = {value}";
            return;
        }

        var section = lines.FindIndex(l => l.Trim().Equals(Section, StringComparison.OrdinalIgnoreCase));
        lines.Insert(section < 0 ? 0 : section + 1, $"{key} = {value}");
    }

    /// <summary>
    /// True when the line assigns <paramref name="key"/>. BepInEx writes `key = value`, but a
    /// hand-edited file may have any spacing around the '=', and matching only one spelling used to
    /// append a second copy of the key instead of replacing it.
    /// </summary>
    private static bool IsKey(string line, string key)
    {
        var text = line.TrimStart();
        if (text.Length == 0 || text[0] is '#' or ';' or '[') return false;

        var equals = text.IndexOf('=');
        if (equals < 0) return false;

        return text[..equals].Trim().Equals(key, StringComparison.OrdinalIgnoreCase);
    }
}
