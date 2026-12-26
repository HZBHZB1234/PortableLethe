using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using PortableLethe.Shim.Metadata;
using PortableLethe.Mapping;

namespace Doorstop
{
    // No references to the mapping worker or Cecil in Doorstop's CoreCLR.
    // Keep the lease for the process lifetime. The interop resolver may lazily
    // open files well after BepInEx's entry point returns.
    public static class MappingBoot
    {
        public const string ManagedPath = "{BepInEx}/../PortableLethe/state/mapping";
        private static FileStream lease;

        public static string Profile(string mode)
        {
            switch ((mode ?? "").Trim().ToLowerInvariant())
            {
                case "official": return "official";
                case "vanilla": return "vanilla";
                default: return "private";
            }
        }

        public static bool CheckConfig(CachePaths paths, string[] arguments)
        {
            var flag = Path.Combine(paths.ConfigDir, "mapping.enabled");
            var config = Path.Combine(paths.BepInExDir, "config", "BepInEx.cfg");
            var enabled = File.Exists(flag);
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool il2cpp = false, duplicate = false;
            if (File.Exists(config))
            {
                foreach (var line in File.ReadLines(config))
                {
                    var text = line.Trim();
                    if (text.StartsWith("[") && text.EndsWith("]"))
                    {
                        il2cpp = text == "[IL2CPP]";
                        continue;
                    }
                    if (!il2cpp || text.StartsWith("#") || text.StartsWith(";")) continue;
                    int sep = text.IndexOf('=');
                    if (sep <= 0) continue;
                    var key = text.Substring(0, sep).Trim();
                    if (!seen.Add(key)) duplicate = true;
                    values[key] = text.Substring(sep + 1).Trim();
                }
            }
            values.TryGetValue("IL2CPPInteropAssembliesPath", out var path);
            if (!enabled)
            {
                if (path != null && string.Equals(path.Replace(Path.DirectorySeparatorChar, '/'), ManagedPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Managed interop path without mapping.enabled");
                return false;
            }
            if (File.ReadAllText(flag).Trim() != "v1" || duplicate || path != ManagedPath)
                throw new InvalidDataException("Incomplete or ambiguous managed mapping configuration");
            void Require(string key, string value)
            {
                if (!values.TryGetValue(key, out var actual) || !string.Equals(actual, value, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Managed configuration conflict: " + key);
            }
            Require("UpdateInteropAssemblies", "false");
            Require("ScanMethodRefs", "true");
            if (!values.TryGetValue("GlobalMetadataPath", out var metadataPath) || metadataPath != "{BepInEx}/decrypted-metadata.dat")
                throw new InvalidDataException("Managed configuration conflict: GlobalMetadataPath");
            Require("UnhollowerDeobfuscationRegex", "");
            foreach (var arg in arguments)
                if (arg.StartsWith("--unhollowed-path", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Interop path override conflicts with managed mode");
            return true;
        }

        public static void Prepare(CachePaths paths, EnsureResult metadata, string mode, Action<string> log)
        {
            if (!CheckConfig(paths, Environment.GetCommandLineArgs())) return;
            if (Profile(mode) == "vanilla" || string.IsNullOrEmpty(metadata.GaSha256) ||
                string.IsNullOrEmpty(metadata.ArtifactSha256))
                throw new InvalidDataException("No verified mapping scope");

            var state = Directory.CreateDirectory(Path.Combine(paths.StateDir, "mapping")).FullName;
            if (lease != null) throw new InvalidOperationException("Mapping already prepared");
            lease = File.Open(Path.Combine(state, "launch.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            try
            {
                var runtime = Path.Combine(paths.RootDir, "runtime");
                var worker = Path.Combine(paths.RootDir, "mapping", "PortableLethe.Mapping.Worker.dll");
                if (!File.Exists(worker)) throw new FileNotFoundException("Missing mapping worker", worker);
                var start = new ProcessStartInfo(Path.Combine(runtime, "dotnet.exe"))
                {
                    WorkingDirectory = state, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                start.Environment["PL_PROGRESS"] = "1";
                start.StandardOutputEncoding = System.Text.Encoding.UTF8;
                start.StandardErrorEncoding = System.Text.Encoding.UTF8;
                start.Environment["DOTNET_ROOT"] = runtime;
                start.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
                var request = Path.Combine(paths.ConfigDir, "mapping.rollback");
                string expected = Profile(mode) + " " + metadata.GaSha256;
                bool rollback = File.Exists(request) && File.ReadAllText(request).Trim() == expected;
                if (!rollback && File.Exists(request)) log("Ignoring rollback request for another mode or build");
                if (!rollback && ReadyState.Matches(paths.GameRoot, Profile(mode), metadata.GaSha256, metadata.ArtifactSha256))
                {
                    log("Mapping ready: " + Profile(mode) + " (fast path)");
                    return;
                }
                foreach (var arg in new[] { "--roll-forward", "Major", worker, rollback ? "rollback" : "prepare",
                    Profile(mode), metadata.GaSha256, metadata.ArtifactSha256 })
                    start.ArgumentList.Add(arg);
                log("Starting isolated mapping worker: " + Profile(mode));
                using var process = Process.Start(start) ?? throw new IOException("Mapping worker did not start");
                var logGate = new object();
                async System.Threading.Tasks.Task Drain(StreamReader reader)
                {
                    string line;
                    while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
                    {
                        try { lock (logGate) log(line); } catch (Exception) { }
                    }
                }
                var output = Drain(process.StandardOutput);
                var errors = Drain(process.StandardError);
                process.WaitForExit();
                System.Threading.Tasks.Task.WhenAll(output, errors).GetAwaiter().GetResult();
                if (process.ExitCode != 0 || !File.Exists(Path.Combine(state, "interop", "Assembly-CSharp.dll")) ||
                    !CheckConfig(paths, Environment.GetCommandLineArgs()))
                    throw new InvalidDataException("Mapping preparation failed, exit " + process.ExitCode);
                if (rollback && File.Exists(request) && File.ReadAllText(request).Trim() == expected)
                    File.Move(request, Path.Combine(state, "rollback-" + Guid.NewGuid().ToString("N") + ".done"));
            }
            catch
            {
                lease.Dispose();
                lease = null;
                throw;
            }
        }
    }
}
