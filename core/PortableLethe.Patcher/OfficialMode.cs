using System.Reflection;
using BepPaths = BepInEx.Paths;
using CoreLog = PortableLethe.Core.Log;
using CorePaths = PortableLethe.Core.Paths;

namespace PortableLethe.Patcher;

// The community artifact has no launcher, therefore no "official + mods" launch can exist for it.
// The branch is not compiled in at all - the artifact is supposed to have no official path in its
// bytes, and "present but unreachable" would not be the same promise.
#if !COMMUNITY

/// <summary>
/// The "official client + mods" launch: BepInEx comes up exactly as on a private launch, but its
/// plugin directory is <c>&lt;game&gt;\PortableLethe\official</c> instead of <c>BepInEx\plugins</c>,
/// and none of the private-server pipeline runs.
///
/// That is what makes the two mod sets independent: <c>Lethe.dll</c> and
/// <c>PortableLethe.Redirect.dll</c> live in <c>BepInEx\plugins</c>, which is never scanned on
/// this launch, so no mod has to defend itself and nothing has to be renamed or moved around.
///
/// Why the swap works from a preloader patcher (checked against BepInEx 6.0.0-be.793, the build
/// the framework pack ships):
///   1. <c>UnityPreloaderRunner.PreloaderMain</c> calls <c>Paths.SetExecutablePath(process, root)</c>
///      first, so <c>BepInEx\plugins</c> is already resolved when this patcher runs;
///   2. the patcher stage (<c>AssemblyPatcher.PatchAndLoad</c>: Initialize -> ... -> Finalizer)
///      finishes before <c>Preloader.Run</c> does <c>Chainloader.Initialize()</c>, and that call
///      passes no executable path, so it does not re-derive <c>Paths.PluginPath</c>;
///   3. plugin discovery only happens later, at the first scene change
///      (<c>IL2CPPChainloader.Execute</c> -> <c>DiscoverPlugins</c> ->
///      <c>DiscoverPluginsFrom(Paths.PluginPath)</c>).
/// <c>BaseChainloader.Initialize</c> also creates the directory when it is missing, so an
/// installation upgraded from an older pack gets it for free.
/// </summary>
internal static class OfficialMode
{
    /// <summary>Runs the official+mods branch: skip the private pipeline, move plugin discovery.</summary>
    public static void Run()
    {
        CorePaths.Resolve();
        Directory.CreateDirectory(CorePaths.LogsDir);
        CoreLog.Initialize(Path.Combine(CorePaths.LogsDir, "official.log"));

        CoreLog.Info("========== 官服 + 模组模式 ==========");
        CoreLog.Info($"游戏目录: {CorePaths.GameDir}");
        CoreLog.Info($"模组目录: {CorePaths.OfficialPluginsDir}");
        CoreLog.Info("私服流水线已跳过：不安装运行时、不更新/启动服务端、不同步模组、不改写请求");

        try
        {
            Directory.CreateDirectory(CorePaths.OfficialPluginsDir);
            PointPluginDiscoveryAt(CorePaths.OfficialPluginsDir);
        }
        catch (Exception ex)
        {
            /* Fail closed, deliberately. Carrying on would leave BepInEx pointed at
             * BepInEx\plugins, i.e. Lethe + the local redirect would be loaded into the official
             * client - far worse than not starting. Fatal.Stop shows a box and ends the process. */
            PortableLethe.Core.Fatal.Stop(
                "PortableLethe：官服模组模式不可用",
                "无法把 BepInEx 的插件目录切换到：\n" +
                $"  {CorePaths.OfficialPluginsDir}\n\n" +
                $"原因：{ex.Message}\n\n" +
                "为避免把私服模组加载进官服，本次启动已终止。\n" +
                "「原版进入」和「私服模式」不受影响。");
        }

        CoreLog.Info($"BepInEx 插件目录已切换: {BepPaths.PluginPath}" +
                     $"（{CountDlls(CorePaths.OfficialPluginsDir)} 个 dll）");
    }

    /// <summary>
    /// Called from the patcher finalizer, i.e. the last managed point before BepInEx creates its
    /// chainloader: re-asserts the path if anything moved it and prints what will be scanned.
    /// </summary>
    public static void Verify()
    {
        var wanted = CorePaths.OfficialPluginsDir;
        if (!SamePath(BepPaths.PluginPath, wanted))
        {
            CoreLog.Warn($"插件目录被重置为 {BepPaths.PluginPath}，重新指向 {wanted}");
            try
            {
                PointPluginDiscoveryAt(wanted);
            }
            catch (Exception ex)
            {
                PortableLethe.Core.Fatal.Stop(
                    "PortableLethe：官服模组模式不可用",
                    $"无法把 BepInEx 的插件目录切换到：\n  {wanted}\n\n原因：{ex.Message}\n\n" +
                    "为避免把私服模组加载进官服，本次启动已终止。");
            }
        }

        CoreLog.Info($"preloader 结束，BepInEx 将扫描: {BepPaths.PluginPath}" +
                     $"（{CountDlls(wanted)} 个 dll）");
    }

    /// <summary>
    /// The one supported mechanism: write the path BepInEx itself publishes for plugin discovery
    /// (<c>BepInEx.Paths.PluginPath</c>, public getter / non-public setter) and read it back.
    /// No redirects, no directory renames, no patching of the chainloader.
    /// </summary>
    private static void PointPluginDiscoveryAt(string dir)
    {
        var property = typeof(BepPaths).GetProperty(
                           nameof(BepPaths.PluginPath),
                           BindingFlags.Public | BindingFlags.Static)
                       ?? throw new InvalidOperationException(
                           "找不到 BepInEx.Paths.PluginPath（BepInEx 版本与框架不匹配）");

        if (property.GetSetMethod(nonPublic: true) is null)
            throw new InvalidOperationException(
                "BepInEx.Paths.PluginPath 没有可写入口（BepInEx 版本与框架不匹配）");

        property.SetValue(null, dir);

        if (!SamePath(BepPaths.PluginPath, dir))
            throw new InvalidOperationException(
                $"插件目录回读不一致：写入 {dir}，读到 {BepPaths.PluginPath}");
    }

    private static bool SamePath(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        try
        {
            return string.Equals(
                Path.GetFullPath(a).TrimEnd('\\', '/'),
                Path.GetFullPath(b).TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static int CountDlls(string dir)
    {
        try
        {
            return Directory.Exists(dir)
                ? Directory.GetFiles(dir, "*.dll", SearchOption.TopDirectoryOnly).Length
                : 0;
        }
        catch
        {
            return 0;
        }
    }
}

#endif
