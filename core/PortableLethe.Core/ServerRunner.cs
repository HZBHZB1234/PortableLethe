using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace PortableLethe.Core;

/// <summary>
/// Starts (and reuses) the local OpenLethe server and waits until /health answers.
/// The server is framework-dependent: DOTNET_ROOT points at PortableLethe/runtime.
/// </summary>
public static class ServerRunner
{
    private static string PidFile => Path.Combine(Paths.StateDir, "server.pid");

    // ---- job object: the server must die with the game, even on a force-kill ----
    // Without this a killed game (or a Steam "stop") leaves the server running, which
    // makes Steam refuse the next launch with AppError_16 until the orphan is removed.
    private const uint JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    private static IntPtr _job;

    [StructLayout(LayoutKind.Sequential)]
    private struct JobBasicLimit
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobIoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobExtendedLimit
    {
        public JobBasicLimit BasicLimitInformation;
        public JobIoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(IntPtr job, uint infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    /// <summary>Job whose handle is closed with this process — the children die with us.</summary>
    private static IntPtr EnsureJob()
    {
        if (_job != IntPtr.Zero) return _job;
        try
        {
            var job = CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return IntPtr.Zero;

            var info = new JobExtendedLimit
            {
                BasicLimitInformation = new JobBasicLimit { LimitFlags = JobObjectLimitKillOnJobClose },
            };

            var size = Marshal.SizeOf<JobExtendedLimit>();
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, buffer, false);
                if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, buffer, (uint)size))
                {
                    Log.Warn("SetInformationJobObject 失败，服务端可能残留");
                    return IntPtr.Zero;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            _job = job;
            return job;
        }
        catch (Exception ex)
        {
            Log.Warn($"创建 job 失败: {ex.Message}");
            return IntPtr.Zero;
        }
    }

    public static string BaseUrl(int port) => $"http://127.0.0.1:{port}";

    /// <summary>
    /// The save editor's address. Everything that offers the panel (the in-game hotkey, the
    /// standalone host window, the docs) reads this one URL: the port the server really bound can
    /// differ from the configured one, so no caller may recompute it from launcher.json.
    /// </summary>
    public static string DashboardUrl(int port) => BaseUrl(port) + "/dashboard";

    /// <summary>
    /// A Windows <c>.url</c> shortcut to the panel, rewritten on every successful server start.
    /// It is a real shortcut on purpose: double-clicking it opens the browser, and it can be
    /// pinned to the desktop or taskbar without the framework having to know about either. The
    /// content is ASCII, so the format does not need a BOM or a code page.
    /// </summary>
    public static string DashboardShortcutPath => Path.Combine(Paths.StateDir, "dashboard.url");

    /// <summary>Records where the panel can be reached this session. Never fatal.</summary>
    public static void WriteDashboardShortcut(int port)
    {
        var url = DashboardUrl(port);
        try
        {
            var body = "[InternetShortcut]\r\nURL=" + url + "\r\n";
            File.WriteAllText(DashboardShortcutPath, body, Encoding.ASCII);
            Log.Info($"存档面板: {url}（快捷方式 {DashboardShortcutPath}）");
        }
        catch (Exception ex)
        {
            // the panel is still reachable; only the convenience file is missing
            Log.Warn($"写入面板快捷方式失败（面板仍在 {url}）: {ex.Message}");
        }
    }

    /// <summary>
    /// Account data lives here - outside <c>server\</c> - so a server package update cannot take
    /// it with it. Older builds kept it inside the (now gone) version directory, which is what
    /// used to wipe the account - and make the tutorial start over - on every update.
    /// </summary>
    public static string SharedDatabasePath => Path.Combine(Paths.Root, "data", "openlethe.db");

    /// <summary>
    /// One-time move of an account database left behind by an older build, which kept it next to
    /// the server binary (<c>server\&lt;version&gt;\data\openlethe.db</c>, or <c>server\data\</c>
    /// after the flat layout). The newest copy wins; WAL/SHM must travel with it, or SQLite would
    /// replay a truncated log against a different file.
    /// </summary>
    public static void MigrateSharedDatabase()
    {
        try
        {
            var shared = SharedDatabasePath;
            if (File.Exists(shared) || !Directory.Exists(Paths.ServerDir)) return;

            // server\data\ (flat layout leftovers) first, then every legacy version directory.
            var candidates = new List<string> { Path.Combine(Paths.ServerDir, "data", "openlethe.db") };
            candidates.AddRange(Directory.GetDirectories(Paths.ServerDir)
                .Where(dir => !Path.GetFileName(dir).StartsWith(".", StringComparison.Ordinal))
                .Select(dir => Path.Combine(dir, "data", "openlethe.db")));

            var legacy = candidates
                .Where(File.Exists)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (legacy is null) return;

            Directory.CreateDirectory(Path.GetDirectoryName(shared)!);
            File.Copy(legacy, shared);
            foreach (var suffix in new[] { "-wal", "-shm" })
            {
                if (File.Exists(legacy + suffix))
                    File.Copy(legacy + suffix, shared + suffix, overwrite: true);
            }

            Log.Info($"账号数据库已迁移到 {shared}（原本在服务端目录里）");
        }
        catch (Exception ex)
        {
            // never fatal: a failed move only means this launch starts from a fresh account
            Log.Warn($"迁移旧账号数据库失败（服务端仍会启动）: {ex.Message}");
        }
    }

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

    /// <summary>
    /// First port at or after <paramref name="preferred"/> that we can actually bind.
    /// Any other process may answer /health on our configured port (another game instance,
    /// an unrelated dev server), so an occupant is never trusted: we look for a free one.
    /// </summary>
    public static int? FindFreePort(int preferred, int attempts = 20)
    {
        for (var offset = 0; offset < attempts; offset++)
        {
            var port = preferred + offset;
            try
            {
                var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
                listener.Start();
                listener.Stop();
                return port;
            }
            catch
            {
                // in use, try the next one
            }
        }

        return null;
    }

    /// <summary>Ensures a healthy server is listening; returns the port it listens on.</summary>
    /// <param name="purpose">
    /// Told to the server as <c>PORTABLELETHE_SERVER_PURPOSE</c>: a game launch warms the catalog and
    /// patch manifests at startup, a dashboard-only session does not (nothing would ask for them).
    /// </param>
    public static int? EnsureRunning(string serverDir, string entry, LauncherConfig cfg, string? runtimeDir,
                                     CancellationToken ct, ServerPurpose purpose = ServerPurpose.Game)
    {
        // deterministic: never reuse a server started by an earlier session (its package
        // may have been replaced since); restarting costs ~1s and removes a whole class
        // of stale-state bugs
        KillStale();

        // now that nothing holds the old file: pull an older build's account database out of the
        // versioned directory before the updater deletes that directory
        MigrateSharedDatabase();

        var port = FindFreePort(cfg.ServerPort);
        if (port is null)
        {
            Log.Error($"端口 {cfg.ServerPort}~{cfg.ServerPort + 19} 都被占用，无法启动本地服务端");
            return null;
        }

        if (port != cfg.ServerPort)
            Log.Warn($"端口 {cfg.ServerPort} 被占用，改用 {port}");

        var entryPath = Path.Combine(serverDir, entry);
        if (!File.Exists(entryPath))
        {
            Log.Error($"服务端可执行文件不存在: {entryPath}");
            return null;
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
        psi.Environment["ASPNETCORE_URLS"] = BaseUrl(port.Value);
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        psi.Environment["STATIC_DATA_DIR"] = Paths.StaticDir;
        psi.Environment["PORTABLELETHE_ROOT"] = Paths.Root;
        // Why this process exists: a game launch warms the Addressables catalog and the two patch
        // manifests at startup, a dashboard-only host does not (see AssetPrefetch).
        psi.Environment[ServerPurposeText.EnvVar] = purpose.ToWire();
        psi.Environment["MOD_FILES_DIR"] = Paths.PluginsDir;
        // The account database must outlive the server package. The server's default puts it
        // under its own (versioned) directory, so every package update used to start from an
        // empty account - which the player experiences as "my progress and the tutorial reset".
        psi.Environment["DbPath"] = SharedDatabasePath;
        psi.Environment["AssetCatalogSource"] = cfg.AssetCatalogSource;
        // the server resolves the static-data bundle from the local Unity cache, so it
        // needs to know where the game lives
        psi.Environment["LIMBUS_GAME_DIR"] = Paths.GameDir;
        // assets the machine does not carry: "cdn" streams them from the official CDN,
        // "local" refuses - the start page exposes both.
        psi.Environment["AssetFetchMode"] = cfg.AssetFetchMode;
        if (!string.IsNullOrWhiteSpace(cfg.AssetCdnBase))
            psi.Environment["AssetCdnBase"] = cfg.AssetCdnBase;
        if (!string.IsNullOrWhiteSpace(cfg.AssetCdnMap))
            psi.Environment["AssetCdnMap"] = cfg.AssetCdnMap;
        if (!string.IsNullOrWhiteSpace(cfg.AssetCdnHeader))
            psi.Environment["AssetCdnHeader"] = cfg.AssetCdnHeader;
        if (!string.IsNullOrEmpty(runtimeDir))
        {
            /* DOTNET_ROOT alone is not enough on modern hosts: since .NET 9 the host prefers the
             * architecture-specific variable, so a machine with DOTNET_ROOT_X64 set (any SDK or
             * agent-injected environment) made the apphost ignore our portable runtime, resolve
             * the system install instead and die with 0x80008096 "You must install or update
             * .NET" — while the pinned 9.0.x sat right there. Set both, plus the legacy (x86) key. */
            psi.Environment["DOTNET_ROOT"] = runtimeDir;
            psi.Environment["DOTNET_ROOT(x86)"] = runtimeDir;
            var archVariable = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch
            {
                System.Runtime.InteropServices.Architecture.X64 => "DOTNET_ROOT_X64",
                System.Runtime.InteropServices.Architecture.X86 => "DOTNET_ROOT_X86",
                System.Runtime.InteropServices.Architecture.Arm64 => "DOTNET_ROOT_ARM64",
                _ => null,
            };
            if (archVariable is not null) psi.Environment[archVariable] = runtimeDir;
            Log.Info($"服务端 DOTNET_ROOT: {runtimeDir}");
        }
        else
        {
            Log.Warn("没有本地运行时目录，服务端将回落到系统 .NET（要求机器上装有 ASP.NET Core 9）");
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
            return null;
        }

        try { File.WriteAllText(PidFile, process.Id.ToString()); } catch { }

        // tie the server's lifetime to this process: a force-killed game must not leave it behind
        var job = EnsureJob();
        if (job != IntPtr.Zero)
        {
            try
            {
                if (!AssignProcessToJobObject(job, process.Handle))
                    Log.Warn("AssignProcessToJobObject 失败，服务端可能残留");
            }
            catch (Exception ex)
            {
                Log.Warn($"绑定 job 失败: {ex.Message}");
            }
        }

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
                return null;
            }

            if (IsHealthy(port.Value))
            {
                Log.Info($"服务端已就绪: {BaseUrl(port.Value)}");
                // the panel's address is published only once the server really answers, so no
                // entry point can hand the user a URL that was never live
                WriteDashboardShortcut(port.Value);
                return port;
            }

            if (DateTime.UtcNow >= nextReport)
            {
                nextReport = DateTime.UtcNow.AddSeconds(5);
                Log.Info("等待服务端 /health …");
            }

            try { Task.Delay(500, ct).Wait(ct); } catch (OperationCanceledException) { break; }
        }

        Log.Error($"等待服务端就绪超时（{cfg.HealthTimeoutSeconds}s）");
        return null;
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
