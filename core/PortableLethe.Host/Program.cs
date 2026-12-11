using System.Diagnostics;
using System.Text;
using PortableLethe.Core;

namespace PortableLethe.Host;

/// <summary>
/// Runs the local OpenLethe server <b>without the game</b>, for the launcher's
/// "存档面板" (save dashboard) window: the panel is the server's own front end, but the
/// framework normally starts the server from the preloader patcher, i.e. only while the game
/// boots. Editing a save therefore required launching the game first.
///
/// This host is that missing entry point. It reuses <see cref="ServerRunner"/> verbatim
/// (FindFreePort, the pid file, the kill-on-close job object, the shared account database,
/// the /health wait) instead of duplicating the launch recipe, so a standalone server and an
/// in-game one are indistinguishable to everything downstream.
///
/// One server at a time is the whole point, and it is enforced in three places:
///  - this host refuses to start when a game process is running (the game has its own server),
///  - <see cref="ServerRunner.EnsureRunning"/> kills whatever the pid file points at, so a
///    leftover server can never be adopted by mistake,
///  - the launcher closes this window (and waits for it) before it starts a private-server
///    launch, so the two never overlap in time.
///
/// The window is native (doorstop/src/windows/limbus_dashboard.c) and cannot call .NET, so
/// progress is published through <c>PortableLethe\state\dashboard-host.txt</c> - a line-based
/// file the window polls. The authoritative "is it up" answer stays the server's /health.
///
/// The file carries reason <b>codes</b> rather than sentences: the window localizes them
/// (zh-Hans / en-US, plus any override pack), which a Chinese string written here could not
/// do. <c>detail</c> is the only free text and is shown dimmed, exceptions included.
/// </summary>
public static class Program
{
    private const string StatusFileName = "dashboard-host.txt";
    private const string MutexName = @"Local\PortableLethe.DashboardHost";

    /// <summary>Set by the parent watchdog; makes the wait loop and the boot pipeline stop.</summary>
    private static volatile bool _stopping;

    private static readonly CancellationTokenSource Cts = new(TimeSpan.FromMinutes(15));

    public static int Main(string[] args)
    {
        var gameDir = ResolveGameDir(args);
        if (gameDir is null)
        {
            // nowhere to write a status file that the window could read: this is a build error
            return 90;
        }

        Paths.Initialize(gameDir);
        Log.Initialize(Path.Combine(Paths.LogsDir, "dashboard-host.log"));
        Log.Info("========== 存档面板服务端（独立运行） ==========");

        using var mutex = new Mutex(true, MutexName, out var fresh);
        if (!fresh)
        {
            // A second window would race the first one for the port and the account database.
            Status(Ds.Starting, reason: "duplicate");
            Log.Warn("已有面板宿主实例，本次退出");
            return 2;
        }

        var parentId = ArgInt(args, "--parent");
        if (parentId is { } pid) StartParentWatchdog(pid);

        /* No "is the game running?" gate here, deliberately. The launcher page IS the game
         * process (winhttp.dll is loaded into LimbusCompany.exe), so that question is always
         * answered "yes" while the settings dialog is up - a first version refused to start for
         * exactly that reason. Whether a second server may exist is decided by sequencing, not
         * by process names:
         *   - the window is closed (and this host killed) by the start page before it answers
         *     "private", so the two never overlap;
         *   - ServerRunner.EnsureRunning kills whatever the pid file points at, so at the moment
         *     this host runs (before the game boots) that can only be a leftover. */

        var cfg = LauncherConfig.Load();
        if (cfg.SkipServerStart)
        {
            Status(Ds.Error, reason: "skip-server");
            Log.Warn("SkipServerStart=true，面板不启动服务端");
            return 3;
        }

        try
        {
            return Run(cfg);
        }
        catch (OperationCanceledException)
        {
            Log.Info("宿主被要求停止");
            return Stop();
        }
        catch (Exception ex)
        {
            Log.Error("面板服务端启动失败", ex);
            Status(Ds.Error, reason: "exception", detail: ex.Message);
            ServerRunner.KillStale();
            return 5;
        }
    }

    private static int Run(LauncherConfig cfg)
    {
        Status(Ds.Starting, stage: "runtime");
        var runtime = RuntimeInstaller.Ensure(cfg, Cts.Token);
        if (runtime is null)
        {
            Status(Ds.Error, reason: "no-runtime");
            return 6;
        }

        Status(Ds.Starting, stage: "server");
        var server = ServerUpdater.Ensure(cfg, Cts.Token);
        if (server is null)
        {
            Status(Ds.Error, reason: "no-server");
            return 7;
        }

        var port = StartServer(server.Value.dir, server.Value.entry, cfg, runtime);
        if (port is null)
        {
            Status(Ds.Error, reason: "no-health", detail: "PortableLethe\\logs\\server.log");
            return 8;
        }

        var url = ServerRunner.DashboardUrl(port.Value);
        Log.Info($"存档面板已就绪: {url}");
        Status(Ds.Ready, url: url);

        WaitUntilStopped(port.Value, url);
        return Stop();
    }

    /// <summary>
    /// Starts the server and waits for /health, mirroring the server's own startup phase into the
    /// window while it boots.
    ///
    /// The wait can honestly take a minute - after a game patch the server rewrites every static
    /// table before Kestrel binds, so /health stays silent that whole time - and the window can
    /// only show what this process writes. Without the mirror it shows one unchanged sentence for
    /// the entire unpack, which the user reads as a hang (and closing the window then kills the
    /// unpack, so the next attempt starts over).
    /// </summary>
    private static int? StartServer(string dir, string entry, LauncherConfig cfg, string? runtime)
    {
        var progress = ServerProgressRelay.Start(Paths.StateDir,
            (stage, detail) => Status(Ds.Starting, stage: stage, detail: detail));
        try
        {
            // Dashboard purpose: the server skips the startup asset prefetch, because nothing in a
            // save-editor session is going to ask for the Addressables catalog or the patch manifests.
            return ServerRunner.EnsureRunning(dir, entry, cfg, runtime, Cts.Token, ServerPurpose.Dashboard);
        }
        finally
        {
            // Stopped BEFORE the caller publishes ready/error, so a late relay write cannot win.
            progress.Stop();
        }
    }

    /// <summary>
    /// Stays alive until the window goes away. A server that dies on its own is reported and
    /// never restarted: restarting would fight the launcher's "one server" rule, and a panel
    /// that silently re-spawns a server is indistinguishable from a leftover process.
    /// </summary>
    private static void WaitUntilStopped(int port, string url)
    {
        var misses = 0;
        while (!_stopping)
        {
            if (Cts.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(2))) break;
            if (_stopping) break;

            if (ServerRunner.IsHealthy(port))
            {
                misses = 0;
                continue;
            }

            // /health has a 2 s budget on its own, so three misses is ~10 s of silence
            if (++misses >= 3)
            {
                Log.Error("服务端不再应答 /health，宿主动退出");
                Status(Ds.Error, url: url, reason: "server-exited", detail: "PortableLethe\\logs\\server.log");
                return;
            }
        }
    }

    private static int Stop()
    {
        Status(Ds.Stopped);
        try { ServerRunner.KillStale(); } catch { /* nothing left to kill */ }
        Log.Info("========== 面板服务端已停止 ==========");
        return 0;
    }

    /// <summary>The window is the parent; when it dies (even by TerminateProcess) this fires.</summary>
    private static void StartParentWatchdog(int parentId)
    {
        var thread = new Thread(() =>
        {
            try
            {
                using var parent = Process.GetProcessById(parentId);
                parent.WaitForExit();
            }
            catch
            {
                // already gone: fall through to the stop request
            }

            // cancelling wakes the boot pipeline's own waits (downloads, /health polling)
            try { Cts.Cancel(); } catch { }
            _stopping = true;
        })
        {
            IsBackground = true,
            Name = "parent-watchdog",
        };
        thread.Start();
    }

    private static void Status(string state, string url = "", string stage = "", string reason = "",
                               string detail = "")
    {
        try
        {
            var text = new StringBuilder()
                .Append("state=").Append(state).Append('\n')
                .Append("url=").Append(url).Append('\n')
                .Append("stage=").Append(stage).Append('\n')
                .Append("reason=").Append(reason).Append('\n')
                .Append("detail=").Append(OneLine(detail)).Append('\n')
                .ToString();
            File.WriteAllText(Path.Combine(Paths.StateDir, StatusFileName), text, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            // the file is the window's only progress channel; a failure is worth a log line
            Log.Warn($"写入 host 状态失败: {ex.Message}");
        }
    }

    /// <summary>Values are line-based, so a newline inside one would break the reader.</summary>
    private static string OneLine(string text) =>
        string.IsNullOrEmpty(text) ? "" : text.Replace('\r', ' ').Replace('\n', ' ');

    /// <summary>The literal state words the window understands; one place to change them.</summary>
    private static class Ds
    {
        public const string Starting = "starting";
        public const string Ready = "ready";
        public const string Error = "error";
        public const string Stopped = "stopped";
    }

    /// <summary>
    /// The host lives in <c>&lt;game&gt;\PortableLethe\host\</c>. Walking up for the game
    /// executable (rather than trusting <see cref="Environment.ProcessPath"/>, which points at
    /// this very directory) keeps <c>Paths.GameDir</c> correct for every other component.
    /// </summary>
    private static string? ResolveGameDir(string[] args)
    {
        var explicitDir = ArgValue(args, "--game");
        if (!string.IsNullOrWhiteSpace(explicitDir) && Directory.Exists(explicitDir)) return explicitDir;

        DirectoryInfo? dir;
        try { dir = new DirectoryInfo(AppContext.BaseDirectory); }
        catch { return null; }

        for (var depth = 0; dir is not null && depth < 5; depth++, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LimbusCompany.exe")) ||
                File.Exists(Path.Combine(dir.FullName, "winhttp.dll")))
            {
                return dir.FullName;
            }
        }

        return null;
    }

    private static string? ArgValue(string[] args, string name)
    {
        for (var i = 0; i + 1 < args.Length; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        }

        return null;
    }

    private static int? ArgInt(string[] args, string name) =>
        int.TryParse(ArgValue(args, name), out var value) ? value : null;
}
