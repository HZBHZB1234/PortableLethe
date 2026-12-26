// PortableLethe.Shim — first managed assembly loaded by the doorstop.
//
// Contract with UnityDoorstop:
//   target_assembly = BepInEx\core\PortableLethe.Shim.dll
//   Doorstop.Entrypoint.Start() is invoked through CoreCLR.
//
// It heals the IL2CPP metadata artifact (only when the page selected a
// BepInEx launch), then forwards to the real BepInEx entrypoint in
// BepInEx\core\BepInEx.Unity.IL2CPP.dll. Any failure that leaves no usable
// metadata stops the BepInEx branch only; the game process itself is not
// terminated here.
using System;
using System.IO;
using System.Reflection;
using PortableLethe.Shim.Metadata;

namespace Doorstop
{
    public static class Entrypoint
    {
        public static void Start()
        {
            Trace.Write("Start() entered, pid=" + System.Diagnostics.Process.GetCurrentProcess().Id);

            try
            {
                ShimBoot.Run();
            }
            catch (Exception e)
            {
                ShimBoot.TraceAndLog("ShimBoot.Run failed: " + e);
            }
        }
    }

    internal static class Trace
    {
        private static readonly object Gate = new object();

        public static void Write(string msg)
        {
            string line = DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg + Environment.NewLine;
            TryAppend(Path.Combine(Path.GetTempPath(), "portablelethe-shim-trace.log"), line);
            string root = ShimBoot.TryGetGameRoot();
            if (root == null) return;
            try
            {
                string dir = Path.Combine(root, "PortableLethe", "logs");
                if (!Directory.Exists(dir)) return; // doorstop/start page creates it
                TryAppend(Path.Combine(dir, "shim.log"), line);
            }
            catch (Exception) { }
        }

        private static void TryAppend(string path, string line)
        {
            try
            {
                lock (Gate)
                {
                    string dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) return;
                    File.AppendAllText(path, line, new System.Text.UTF8Encoding(false));
                }
            }
            catch (Exception) { }
        }
    }

    internal static class ShimBoot
    {
        private static string _gameRoot;
        private static string _coreDir;

        public static string TryGetGameRoot()
        {
            if (_gameRoot != null) return _gameRoot;
            try
            {
                string proc = Environment.GetEnvironmentVariable("DOORSTOP_PROCESS_PATH");
                if (!string.IsNullOrEmpty(proc))
                {
                    string d = Path.GetDirectoryName(proc);
                    if (!string.IsNullOrEmpty(d) && Directory.Exists(d) &&
                        File.Exists(Path.Combine(d, "GameAssembly.dll")))
                    {
                        _gameRoot = d;
                        return _gameRoot;
                    }
                }
            }
            catch (Exception) { }

            try
            {
                string exe = Environment.ProcessPath;
                string d = Path.GetDirectoryName(exe);
                if (!string.IsNullOrEmpty(d) && Directory.Exists(d)) { _gameRoot = d; return _gameRoot; }
            }
            catch (Exception) { }

            try
            {
                string self = typeof(ShimBoot).Assembly.Location;
                var di = new DirectoryInfo(Path.GetDirectoryName(self));
                // ...\BepInEx\core\PortableLethe.Shim.dll -> two levels up
                if (di.Parent != null && di.Parent.Parent != null)
                {
                    _gameRoot = di.Parent.Parent.FullName;
                    return _gameRoot;
                }
            }
            catch (Exception) { }

            try { _gameRoot = Environment.CurrentDirectory; } catch (Exception) { }
            return _gameRoot;
        }

        public static string ResolveCoreDir(string gameRoot)
        {
            if (_coreDir != null) return _coreDir;
            var candidates = new System.Collections.Generic.List<string>();
            try
            {
                string self = typeof(ShimBoot).Assembly.Location;
                if (!string.IsNullOrEmpty(self)) candidates.Add(Path.GetDirectoryName(self));
            }
            catch (Exception) { }
            try
            {
                string dll = Environment.GetEnvironmentVariable("DOORSTOP_INVOKE_DLL_PATH");
                if (!string.IsNullOrEmpty(dll))
                {
                    string p = Path.IsPathRooted(dll) ? dll : Path.Combine(gameRoot ?? "", dll);
                    if (File.Exists(p)) candidates.Add(Path.GetDirectoryName(p));
                }
            }
            catch (Exception) { }
            try { candidates.Add(Path.Combine(gameRoot ?? "", "BepInEx", "core")); } catch (Exception) { }
            try
            {
                string paths = Environment.GetEnvironmentVariable("DOORSTOP_DLL_SEARCH_DIRS");
                if (!string.IsNullOrEmpty(paths))
                    foreach (var part in paths.Split(Path.PathSeparator))
                        if (!string.IsNullOrEmpty(part)) candidates.Add(part);
            }
            catch (Exception) { }

            foreach (var c in candidates)
            {
                if (string.IsNullOrEmpty(c)) continue;
                if (Directory.Exists(c) && File.Exists(Path.Combine(c, "BepInEx.Unity.IL2CPP.dll")))
                {
                    _coreDir = c;
                    return _coreDir;
                }
            }
            _coreDir = candidates.Count > 0 ? candidates[0] : Path.Combine(gameRoot ?? "", "BepInEx", "core");
            return _coreDir;
        }

        public static void Run()
        {
            string gameRoot = TryGetGameRoot();
            string mode = Environment.GetEnvironmentVariable("PORTABLELETH_LAUNCH_MODE");
            if (MappingBoot.Profile(mode) == "vanilla") return;
            string coreDir = ResolveCoreDir(gameRoot);
            Trace.Write("gameRoot=" + gameRoot + " | coreDir=" + coreDir
                        + " | BaseDirectory=" + Safe(() => AppDomain.CurrentDomain.BaseDirectory)
                        + " | CWD=" + Safe(() => Environment.CurrentDirectory));
            Trace.Write("env DOORSTOP_INVOKE_DLL_PATH=" + Safe(() => Environment.GetEnvironmentVariable("DOORSTOP_INVOKE_DLL_PATH"))
                        + " | DOORSTOP_PROCESS_PATH=" + Safe(() => Environment.GetEnvironmentVariable("DOORSTOP_PROCESS_PATH"))
                        + " | APP_PATHS=" + Safe(() => Environment.GetEnvironmentVariable("APP_PATHS"))
                        + " | LAUNCH_MODE=" + Safe(() => Environment.GetEnvironmentVariable("PORTABLELETH_LAUNCH_MODE")));

            if (string.IsNullOrEmpty(gameRoot))
            {
                TraceAndLog("cannot determine game root; skipping metadata heal and BepInEx branch");
                return;
            }

            var p = CachePaths.Detect(gameRoot);
            try
            {
                Directory.CreateDirectory(p.LogDir);
                Directory.CreateDirectory(p.StateDir);
                Directory.CreateDirectory(p.ConfigDir);
            }
            catch (Exception e) { TraceAndLog("cannot create shim directories: " + e); }

            using var progress = new StartupProgress(gameRoot);
            try
            {
                PrepareAndForward(p, progress, mode, gameRoot, coreDir);
            }
            catch (Exception ex)
            {
                progress.Fail(ex.Message);
                throw;
            }
        }

        private static void PrepareAndForward(CachePaths p, StartupProgress progress, string mode, string gameRoot, string coreDir)
        {
            MetadataCache.Config.WriteDefault(p.ConfigFile);

            Action<string> log = s =>
            {
                try { Console.WriteLine("[PortableLethe.Shim] " + s); } catch (Exception) { }
                MetadataCache.Log(p, s);
                progress.Report(s);
            };

            log("=== PortableLethe metadata heal start ===");
            log("gameRoot: " + gameRoot);
            log("BepInEx: " + p.BepInExDir);
            log("encrypted metadata: " + (p.EncryptedMetadata ?? "(not found)"));

            EnsureResult r = MetadataCache.EnsureFresh(p, log, Trace.Write);
            if (r.Ok)
                log(string.Format("result: {0} (skipped={1}, {2}s)", r.Reason, r.Skipped, r.ElapsedSec));
            else
                log("result: failed -> " + r.Reason);

            string why;
            bool valid = MetadataCache.ExistingArtifactUsable(p, out why);
            if (!valid)
            {
                progress.Fail("Metadata: " + r.Reason + " (" + why + ")");
                TraceAndLog("no usable decrypted metadata for this GameAssembly (" + why + "); BepInEx branch skipped");
                return;
            }
            if (!r.Ok)
                log("using the previous artifact for this GameAssembly with a warning: " + p.Artifact);

            MappingBoot.Prepare(p, r, mode, log);
            log("=== PortableLethe metadata and mapping ready, forwarding to BepInEx ===");
            progress.Handoff();
            ForwardToBepInEx(gameRoot, coreDir);
        }

        public static void ForwardToBepInEx(string gameRoot, string coreDir)
        {
            string target = Path.Combine(coreDir, "BepInEx.Unity.IL2CPP.dll");
            Trace.Write("forward target: " + target + " (exists=" + File.Exists(target) + ")");
            if (!File.Exists(target))
                throw new FileNotFoundException("BepInEx entry assembly not found: " + target);

            Assembly asm = Assembly.LoadFrom(target);
            Type t = asm.GetType("Doorstop.Entrypoint");
            if (t == null)
                throw new MissingMemberException("BepInEx.Unity.IL2CPP has no Doorstop.Entrypoint");
            MethodInfo m = t.GetMethod("Start", BindingFlags.Public | BindingFlags.Static);
            if (m == null)
                throw new MissingMemberException("BepInEx entrypoint Doorstop.Entrypoint.Start() missing");
            Trace.Write("calling BepInEx entrypoint ...");
            m.Invoke(null, null);
            Trace.Write("BepInEx entrypoint returned");
        }

        public static void TraceAndLog(string msg)
        {
            Trace.Write("!! " + msg);
            try
            {
                string gameRoot = TryGetGameRoot();
                if (gameRoot == null) return;
                var p = CachePaths.Detect(gameRoot);
                string dir = Path.GetDirectoryName(p.ErrorLog);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                MetadataCache.LogError(p, msg);
            }
            catch (Exception) { }
        }

        private static string Safe(Func<string> f)
        {
            try { return f() ?? "(null)"; } catch (Exception e) { return "(err:" + e.GetType().Name + ")"; }
        }
    }
}
