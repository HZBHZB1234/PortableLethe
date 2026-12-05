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

    private void RouteToConsole(string line)
    {
        if (line.Contains("[ERROR]")) Log.LogError(line);
        else if (line.Contains("[WARN ]")) Log.LogWarning(line);
        else Log.LogInfo(line);
    }
}
