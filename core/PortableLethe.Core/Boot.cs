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
        Paths.Initialize();
        Log.Initialize(Path.Combine(Paths.LogsDir, "boot.log"));

        Log.Info("========== PortableLethe 启动前流程 ==========");
        Log.Info($"游戏目录: {Paths.GameDir}");

        var cfg = LauncherConfig.Load();

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        try
        {
            RunAsync(cfg, cts.Token).GetAwaiter().GetResult();
            Log.Info("========== 启动前流程完成 ==========");
        }
        catch (OperationCanceledException)
        {
            Log.Error("启动前流程超时");
        }
        catch (Exception ex)
        {
            // never block the game: a failed boot still runs (server side features
            // simply will not be available this launch)
            Log.Error("启动前流程失败（游戏仍将继续启动）", ex);
        }
    }

    private static async Task RunAsync(LauncherConfig cfg, CancellationToken ct)
    {
        var route = await Router.ResolveAsync(cfg, ct).ConfigureAwait(false);
        Log.Info($"下载通道: {route.Label}");

        var runtimeDir = RuntimeInstaller.Ensure(cfg, route, ct);

        var server = ServerUpdater.Ensure(cfg, route, ct);
        if (server is null)
        {
            Log.Error("服务端不可用，跳过启动；模组仍会同步");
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
        var port = ServerRunner.EnsureRunning(s.dir, s.entry, cfg, runtimeDir, ct);
        if (port is null)
        {
            LetheConfig.Ensure(cfg.ServerPort, haveToken: false);
            Log.Error("服务端未能就绪，游戏可以启动但无法登录私服");
            return;
        }

        // a token in LETHE_TOKEN is what keeps Lethe from opening a browser window
        var token = LetheAuth.FetchToken(port.Value);
        LetheConfig.Ensure(port.Value, haveToken: token is not null);
    }
}
