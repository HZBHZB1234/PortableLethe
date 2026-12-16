using BepInEx.Preloader.Core.Patching;
using CoreLog = PortableLethe.Core.Log;
using CoreLaunchMode = PortableLethe.Core.LaunchMode;

namespace PortableLethe.Patcher;

/// <summary>
/// Thin BepInEx preloader patcher: it exists only to give <see cref="PortableLethe.Core.Boot"/>
/// a place to run where the BepInEx console is already visible and no plugin has
/// been loaded yet (so freshly updated mods are used by this launch).
/// </summary>
[PatcherPluginInfo("portablelethe.core", "PortableLethe Core", "0.1.0")]
public sealed class PortableLethePatcher : BasePatcher
{
    public override void Initialize()
    {
        CoreLog.Sink = RouteToConsole;
        CoreLog.Info("patcher 已加载");

        try
        {
#if !COMMUNITY
            /* Official + mods: the private pipeline must not run at all, and BepInEx has to be
             * pointed at PortableLethe\official instead of BepInEx\plugins. Not compiled into the
             * community artifact: no launcher there can ask for that launch. */
            if (CoreLaunchMode.IsOfficial)
            {
                CoreLog.Info($"启动模式: {CoreLaunchMode.Describe}（{CoreLaunchMode.EnvVar}）");
                OfficialMode.Run();
                return;
            }
#endif

            PortableLethe.Core.Boot.Run();
        }
        catch (Exception ex)
        {
#if !COMMUNITY
            /* A failure on an official launch must stop it: continuing would let BepInEx load the
             * private mods (Lethe, the local redirect) into the official client. */
            if (CoreLaunchMode.IsOfficial)
                PortableLethe.Core.Fatal.Stop(
                    "PortableLethe：官服模组模式启动失败",
                    $"官服 + 模组模式下抛出了未处理的异常：\n{ex.GetType().Name}: {ex.Message}\n\n" +
                    "为避免把私服模组加载进官服，本次启动已终止。");
#endif

            CoreLog.Error("Boot.Run 抛出未处理异常", ex);
        }
    }

    /// <summary>Last managed point before BepInEx builds its chainloader: prove where plugins come from.</summary>
    public override void Finalizer()
    {
#if COMMUNITY
        // Nothing to verify: this artifact has no plugin-directory switch at all.
        return;
#else
        if (!CoreLaunchMode.IsOfficial) return;

        try
        {
            OfficialMode.Verify();
        }
        catch (Exception ex)
        {
            CoreLog.Error("官服模组模式：校验插件目录时抛出异常", ex);
        }
#endif
    }

    /// <summary>Routes by the level the core logged at, so BepInEx decides the colour/prefix.</summary>
    private void RouteToConsole(PortableLethe.Core.LogLevel level, string line)
    {
        switch (level)
        {
            case PortableLethe.Core.LogLevel.Error:
                Log.LogError(line);
                break;
            case PortableLethe.Core.LogLevel.Warn:
                Log.LogWarning(line);
                break;
            default:
                Log.LogInfo(line);
                break;
        }
    }
}
