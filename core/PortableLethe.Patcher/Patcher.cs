using BepInEx.Preloader.Core.Patching;
using CoreLog = PortableLethe.Core.Log;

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
            PortableLethe.Core.Boot.Run();
        }
        catch (Exception ex)
        {
            CoreLog.Error("Boot.Run 抛出未处理异常", ex);
        }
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
