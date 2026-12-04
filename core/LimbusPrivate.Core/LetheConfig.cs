using System.Text;

namespace LimbusPrivate.Core;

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
            Log.Info($"Lethe.cfg 指向本机服务端: {serverRoot}（登录方式: {(haveToken ? "本地令牌" : "浏览器")}）");
        }
        catch (Exception ex)
        {
            Log.Warn($"写入 Lethe.cfg 失败（插件可能连向官服）: {ex.Message}");
        }
    }

    private static void SetKey(List<string> lines, string key, string value)
    {
        var prefix = key + " =";
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].TrimStart().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = $"{key} = {value}";
                return;
            }
        }

        var section = lines.FindIndex(l => l.Trim().Equals(Section, StringComparison.OrdinalIgnoreCase));
        lines.Insert(section < 0 ? 0 : section + 1, $"{key} = {value}");
    }
}
