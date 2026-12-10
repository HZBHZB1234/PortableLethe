using BepInEx;
using BepInEx.Unity.IL2CPP;

namespace PortableLethe.OfficialProbe;

/// <summary>
/// Test fixture for the "official + mods" launch (see docs/02-使用说明.md). Drop the built
/// OfficialProbe.dll into <c>PortableLethe\official\</c> and this line in
/// <c>BepInEx\LogOutput.log</c> is the proof:
///
///   Loading [Official Probe 1.0.0]
///   [official-probe] loaded from ...\PortableLethe\official
///
/// If the same launch also loads Lethe or PortableLethe.Redirect, the plugin-directory switch
/// failed - that is exactly what the probe is here to catch.
/// </summary>
[BepInPlugin(Guid, "Official Probe", "1.0.0")]
public sealed class OfficialProbe : BasePlugin
{
    public const string Guid = "portablelethe.officialprobe";

    public override void Load()
    {
        var directory = Path.GetDirectoryName(typeof(OfficialProbe).Assembly.Location);
        Log.LogInfo($"[official-probe] loaded from {directory}");
        Log.LogInfo($"[official-probe] PORTABLELETH_LAUNCH_MODE=" +
                    $"{Environment.GetEnvironmentVariable("PORTABLELETH_LAUNCH_MODE") ?? "(unset)"}");
    }
}
