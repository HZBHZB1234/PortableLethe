using System.Diagnostics;

namespace LimbusPrivate.Core;

/// <summary>
/// Starts (and reuses) the local OpenLethe server and waits until /health answers.
/// The server is framework-dependent: DOTNET_ROOT points at LimbusPrivate/runtime.
/// </summary>
public static class ServerRunner
{
    private static string PidFile => Path.Combine(Paths.StateDir, "server.pid");

    public static string BaseUrl(int port) => $"http://127.0.0.1:{port}";

    public static bool IsHealthy(int port)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var response = Http.Client
                .GetAsync(BaseUrl(port) + "/health", cts.Token)
                .GetAwaiter().GetResult();
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Ensures a healthy server is listening; returns false when it cannot start.</summary>
    public static bool EnsureRunning(string serverDir, string entry, LauncherConfig cfg, string? runtimeDir,
                                     CancellationToken ct)
    {
        var port = cfg.ServerPort;

        // deterministic: never reuse a server started by an earlier session (its package
        // may have been replaced since); restarting costs ~1s and removes a whole class
        // of stale-state bugs
        KillStale();

        if (IsHealthy(port))
        {
            // a foreign process is already listening on our port: assume it is fine and
            // do not fight over it, but say so loudly
            Log.Warn($"端口 {port} 已被其它进程占用并响应 /health，沿用该服务端");
            return true;
        }

        var entryPath = Path.Combine(serverDir, entry);
        if (!File.Exists(entryPath))
        {
            Log.Error($"服务端可执行文件不存在: {entryPath}");
            return false;
        }

        var logPath = Path.Combine(Paths.LogsDir, "server.log");
        var psi = new ProcessStartInfo
        {
            FileName = entryPath,
            WorkingDirectory = serverDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["ASPNETCORE_URLS"] = BaseUrl(port);
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        psi.Environment["STATIC_DATA_DIR"] = Paths.StaticDir;
        psi.Environment["LIMBUSPRIVATE_ROOT"] = Paths.Root;
        psi.Environment["MOD_FILES_DIR"] = Paths.PluginsDir;
        // the server resolves the static-data bundle from the local Unity cache, so it
        // needs to know where the game lives
        psi.Environment["LIMBUS_GAME_DIR"] = Paths.GameDir;
        if (!string.IsNullOrEmpty(runtimeDir))
        {
            psi.Environment["DOTNET_ROOT"] = runtimeDir;
            psi.Environment["DOTNET_ROOT(x86)"] = runtimeDir;
        }

        Log.Info($"启动服务端: {entryPath} (port {port})");
        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start 返回 null");
        }
        catch (Exception ex)
        {
            Log.Error("启动服务端失败", ex);
            return false;
        }

        try { File.WriteAllText(PidFile, process.Id.ToString()); } catch { }

        var writer = new StreamWriter(logPath, append: false) { AutoFlush = true };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) writer.WriteLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) writer.WriteLine("[stderr] " + e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var deadline = DateTime.UtcNow.AddSeconds(cfg.HealthTimeoutSeconds);
        var nextReport = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited)
            {
                Log.Error($"服务端在就绪前退出，退出码 {process.ExitCode}；最近日志:");
                foreach (var line in Tail(logPath, 15)) Log.Error("  " + line);
                return false;
            }

            if (IsHealthy(port))
            {
                Log.Info($"服务端已就绪: {BaseUrl(port)}");
                return true;
            }

            if (DateTime.UtcNow >= nextReport)
            {
                nextReport = DateTime.UtcNow.AddSeconds(5);
                Log.Info("等待服务端 /health …");
            }

            try { Task.Delay(500, ct).Wait(ct); } catch (OperationCanceledException) { break; }
        }

        Log.Error($"等待服务端就绪超时（{cfg.HealthTimeoutSeconds}s）");
        return false;
    }

    public static void KillStale()
    {
        try
        {
            if (!File.Exists(PidFile)) return;
            if (!int.TryParse(File.ReadAllText(PidFile).Trim(), out var pid)) return;
            var process = Process.GetProcessById(pid);
            if (process.HasExited) return;
            Log.Info($"结束上次残留的服务端进程 {pid}");
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
        catch (ArgumentException)
        {
            // already gone
        }
        catch (Exception ex)
        {
            Log.Warn($"清理残留服务端失败: {ex.Message}");
        }
        finally
        {
            try { File.Delete(PidFile); } catch { }
        }
    }

    private static IEnumerable<string> Tail(string path, int count)
    {
        try
        {
            if (!File.Exists(path)) return Array.Empty<string>();
            return File.ReadAllLines(path).TakeLast(count).ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }
}
