namespace PortableLethe.Core;

/// <summary>
/// Entry point of the pre-launch pipeline. Called from the BepInEx preloader
/// patcher: BepInEx (and its console) is already up, plugins are not loaded yet,
/// so mods replaced here are picked up by this very launch.
/// </summary>
public static class Boot
{
    public static void Run()
    {
        /* Official + mods: nothing of the private pipeline may run (no runtime install, no
         * server update/start, no mod sync, no Lethe.cfg rewrite). The patcher handles that
         * launch itself - it is the only side that can move BepInEx's plugin directory - so
         * this is a guard, not the entry point.
         *
         * Not compiled into the community artifact: there is no launcher there to ask for an
         * official launch, and leaving the guard in would mean shipping a branch that skips this
         * pipeline on the strength of an environment variable. */
#if !COMMUNITY
        if (LaunchMode.IsOfficial)
        {
            Log.Info("官服 + 模组模式：跳过私服流水线（由 patcher 处理）");
            return;
        }
#endif

        Paths.Initialize();
        Log.Initialize(Path.Combine(Paths.LogsDir, "boot.log"));

        Log.Info("========== PortableLethe 启动前流程 ==========");
        Log.Info($"游戏目录: {Paths.GameDir}");

        var cfg = LauncherConfig.Load();

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        try
        {
            RunPipeline(cfg, cts.Token);
            Log.Info("========== 启动前流程完成 ==========");
        }
        catch (OperationCanceledException)
        {
            Log.Error("启动前流程超时");
            Fatal.Stop("PortableLethe 启动超时",
                "启动前流程在 15 分钟内没有完成。\n\n" +
                "国内网络常见原因：GitHub 直连被重置 —— 打开右上「设置」把「加速模式」改成「强制加速」再试。\n" +
                "详细原因见日志：\n  " + Path.Combine(Paths.LogsDir, "boot.log"));
        }
        catch (Exception ex)
        {
            // never block the game: a failed boot still runs (server side features
            // simply will not be available this launch)
            Log.Error("启动前流程失败（游戏仍将继续启动）", ex);
        }
    }

    private static void RunPipeline(LauncherConfig cfg, CancellationToken ct)
    {
        /* No route resolution here on purpose. The manifest is a couple hundred bytes and most
         * launches need no update, so the egress lookup and the capability probing happen inside
         * ServerUpdater.Ensure only when an update is really going to be downloaded. A normal
         * launch therefore costs one request and no probing at all. */
        var runtimeDir = RuntimeInstaller.Ensure(cfg, ct);

        var server = ServerUpdater.Ensure(cfg, ct);
        if (server is null)
        {
            /* Refusing here is deliberate. The old code logged one line and carried on, which
             * wrote Lethe.cfg pointing at a local port nothing was listening on: the player got
             * into the game and could never log in — the least diagnosable of all outcomes. */
            Fatal.Stop("PortableLethe 无法启动私服",
                "服务端没有就绪：本机没有可用版本，而且所有下载通道都没能取到服务端包。\n\n" +
                "怎么办：\n" +
                "1) 打开右上「设置」，把「加速模式」改成「强制加速」，再启动一次；\n" +
                $"2) 或者手动把服务端包解压到：\n   {Paths.ServerDir}\\\n" +
                "3) 详细原因（每个通道卡在哪一步）见日志：\n" +
                $"   {Path.Combine(Paths.LogsDir, "boot.log")}");
        }

        // one line that makes the per-mod policy visible in the log before anything is fetched
        var policies = string.Join(", ", cfg.Mods
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => $"{m}={cfg.PolicyOf(m)}"));
        if (policies.Length > 0) Log.Info($"模组策略: {policies}");

        var mods = ModUpdater.Ensure(cfg, ct);
        if (!mods.Ok)
        {
            // Without these the private server cannot be used at all: refuse the launch with a
            // message instead of dropping the player into a game that will not log in.
            var missing = string.Join(", ", mods.Missing);
            var tried = cfg.ModsBaseUrl.TrimEnd('/');
            Fatal.Stop(
                "PortableLethe 无法启动私服",
                $"缺少必需模组：{missing}\n\n" +
                $"尝试过的地址：{tried}\n" +
                $"也可以手动把它们放到：\n{Paths.PluginsDir}\n\n" +
                $"如果是网络原因（国内直连 Discord 受限），请在本窗口确认后重试；\n" +
                $"详细原因见日志：\n{Path.Combine(Paths.LogsDir, "boot.log")}");
        }

        if (cfg.SkipServerStart || server is not { } s)
        {
            if (cfg.SkipServerStart) Log.Warn("配置 SkipServerStart=true，跳过启动服务端");
            // plugins still need a ServerRoot; point them at the configured port
            LetheConfig.Ensure(cfg.ServerPort, haveToken: false);
            return;
        }

        // never leave the server behind when the game exits normally
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { ServerRunner.KillStale(); } catch { }
        };

        // start first: the actual port may differ from the configured one when it is taken,
        // and Lethe must be told the port we really listen on (written before plugin load)
        // Game purpose (the default, spelled out): the server warms the catalog and the two patch
        // manifests before the client asks, which is several seconds off the "Starting Game" page.
        var port = ServerRunner.EnsureRunning(s.dir, s.entry, cfg, runtimeDir, ct, ServerPurpose.Game);
        if (port is null)
        {
            Log.Error("服务端未能就绪");
            Fatal.Stop("PortableLethe 无法启动私服",
                "服务端进程没有在限定时间内就绪（/health 没有应答）。\n\n" +
                $"1) 打开日志确认原因：\n   {Path.Combine(Paths.LogsDir, "server.log")}\n" +
                $"2) 端口 {cfg.ServerPort} 可能被其它程序占用，可在「设置」里换一个\n" +
                "3) 也可能是 .NET 运行时没装好，删掉下面的目录后重试：\n" +
                $"   {Paths.RuntimeDir}");
        }

        // a token in LETHE_TOKEN is what keeps Lethe from opening a browser window
        var token = LetheAuth.FetchToken(port.Value);
        LetheConfig.Ensure(port.Value, haveToken: token is not null);

#if COMMUNITY
        /* The community build promises the game never asks Project Moon for anything. The client
         * passes `AssetFetchMode=private`, but a shared, auto-updated server package may be older
         * than that value - and the old code would fall back to the official CDN for the two
         * patch-manifest buckets. So the answer is verified, last, after the server is known to
         * be healthy and before BepInEx scans plugins. */
        ServerPolicy.RequirePrivateAssets(port.Value);
#endif
    }
}
