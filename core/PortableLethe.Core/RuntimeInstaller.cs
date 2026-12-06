using System.IO.Compression;

namespace PortableLethe.Core;

/// <summary>
/// Installs the ASP.NET Core runtime the server needs, next to the framework
/// (PortableLethe/runtime) so nothing is installed machine-wide and no admin
/// rights are required. The server itself is framework-dependent on purpose.
/// </summary>
public static class RuntimeInstaller
{
    private static string MarkerFile => Path.Combine(Paths.RuntimeDir, ".limbus-runtime");

    public static string? Ensure(LauncherConfig cfg, CancellationToken ct)
    {
        if (IsInstalled(cfg.RuntimeVersion))
        {
            Log.Info($"运行时已就绪: .NET {cfg.RuntimeVersion}");
            return Paths.RuntimeDir;
        }

        var errors = new List<string>();
        foreach (var template in cfg.RuntimeUrls)
        {
            var url = template.Replace("{version}", cfg.RuntimeVersion, StringComparison.OrdinalIgnoreCase);
            var zip = Path.Combine(Paths.StateDir, $"aspnetcore-{cfg.RuntimeVersion}.zip");
            try
            {
                Log.Info($"下载 .NET 运行时 {cfg.RuntimeVersion}: {url}");
                var progress = Http.Percent("  下载中");
                Http.DownloadAsync(url, zip, ct, progress).GetAwaiter().GetResult();
                Extract(zip, Paths.RuntimeDir);
                File.WriteAllText(MarkerFile, cfg.RuntimeVersion);
                try { File.Delete(zip); } catch { }
                Log.Info($"运行时安装完成: {Paths.RuntimeDir}");
                return Paths.RuntimeDir;
            }
            catch (Exception ex)
            {
                errors.Add($"{url}: {ex.Message}");
                Log.Warn($"运行时下载失败，尝试下一个源: {ex.Message}");
            }
        }

        Log.Error("运行时安装失败（服务端将无法启动）:\n  " + string.Join("\n  ", errors));
        return null;
    }

    /// <summary>
    /// True only when the tree can actually launch a framework-dependent app: the host, the
    /// runtime and the ASP.NET Core shared framework all present at the pinned version. A marker
    /// plus <c>dotnet.exe</c> is not enough — a half-extracted tree looked "installed" and the
    /// server then died with "you must install .NET" (0x80008096) while the framework sat in the
    /// system install at a different major.
    /// </summary>
    private static bool IsInstalled(string version)
    {
        try
        {
            if (!File.Exists(Path.Combine(Paths.RuntimeDir, "dotnet.exe"))) return false;
            if (!File.Exists(Path.Combine(Paths.RuntimeDir, "host", "fxr", version, "hostfxr.dll")))
                return false;
            if (!File.Exists(Path.Combine(Paths.RuntimeDir, "shared", "Microsoft.NETCore.App", version,
                                          "hostpolicy.dll")))
                return false;
            if (!Directory.Exists(Path.Combine(Paths.RuntimeDir, "shared", "Microsoft.AspNetCore.App", version)))
                return false;
            return File.Exists(MarkerFile) &&
                   File.ReadAllText(MarkerFile).Trim() == version;
        }
        catch
        {
            return false;
        }
    }

    private static void Extract(string zip, string target)
    {
        var staging = target + ".new";
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
        Directory.CreateDirectory(staging);
        ZipFile.ExtractToDirectory(zip, staging, overwriteFiles: true);

        // replace the live runtime directory (no process is using it: the server
        // is started only after this step)
        if (Directory.Exists(target))
        {
            var old = target + ".old";
            if (Directory.Exists(old)) Directory.Delete(old, true);
            Directory.Move(target, old);
            Directory.Move(staging, target);
            try { Directory.Delete(old, true); } catch { }
        }
        else
        {
            Directory.Move(staging, target);
        }
    }
}
