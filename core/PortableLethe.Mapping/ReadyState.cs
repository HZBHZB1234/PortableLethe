using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace PortableLethe.Mapping;

// Compiled into both processes. Only a successful worker can publish a
// snapshot. Timestamps and lengths detect ordinary changes, not tampering.
internal static class ReadyState
{
    static string State(string root) => Path.Combine(root, "PortableLethe", "state", "mapping");
    internal const string ManagerStamp = "assembly-hash.txt";
    internal const string WorkerHost = "PortableLethe.Mapping.Host.exe";
    internal static string ManagerLibraries(string root) => Path.Combine(State(root), "unity-libs");
    internal static string ManagerMap(string root) => Path.Combine(root, "BepInEx", "DeobfuscationMap.csv.gz");
    static string Ready(string root, string mode) => Path.Combine(State(root), mode switch
    {
        "official" => "ready-official.v1",
        "private" => "ready-private.v1",
        _ => throw new ArgumentException("Invalid mapping mode")
    });

    static void Append(StringBuilder text, FileInfo file)
    {
        if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Missing or linked mapping file: " + file.Name);
        text.Append(file.Name).Append('|').Append(file.Length.ToString(CultureInfo.InvariantCulture))
            .Append('|').Append(file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)).Append('\n');
    }

    static void DirectoryStamp(StringBuilder text, string path, bool dllOnly)
    {
        var dir = new DirectoryInfo(path);
        if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked mapping directory");
        var entries = dir.GetFileSystemInfos(dllOnly ? "*.dll" : "*");
        Array.Sort(entries, (x, y) => StringComparer.Ordinal.Compare(x.Name, y.Name));
        text.Append(dir.Name).Append("/\n");
        foreach (var entry in entries)
        {
            if (entry is not FileInfo file) throw new IOException("Unexpected subdirectory");
            Append(text, file);
        }
    }

    internal static string Inputs(string root)
    {
        var text = new StringBuilder();
        var bep = Path.Combine(root, "BepInEx");
        var home = Path.Combine(root, "PortableLethe", "mapping");
        var gameAssembly = new FileInfo(Path.Combine(root, "GameAssembly.dll"));
        var alternate = Environment.GetEnvironmentVariable("BEPINEX_GAME_ASSEMBLY_PATH");
        if (alternate != null && !string.Equals(Path.GetFullPath(alternate), gameAssembly.FullName, StringComparison.OrdinalIgnoreCase))
            throw new IOException("GameAssembly override conflicts with managed interop");
        Append(text, gameAssembly);
        Append(text, new FileInfo(Path.Combine(root, "UnityPlayer.dll")));
        Append(text, new FileInfo(Path.Combine(bep, "decrypted-metadata.dat")));
        Append(text, new FileInfo(Path.Combine(home, "seed.gz")));
        Append(text, new FileInfo(Path.Combine(home, WorkerHost)));
        Append(text, new FileInfo(Path.Combine(root, "dotnet", "coreclr.dll")));
        var offer = new FileInfo(Path.Combine(home, "official.dat"));
        if (offer.Exists) Append(text, offer);
        DirectoryStamp(text, Path.Combine(bep, "core"), true);
        DirectoryStamp(text, Path.Combine(bep, "unity-libs"), true);
        DirectoryStamp(text, home, true);
        text.Append("InteropManager/\n");
        var map = new FileInfo(ManagerMap(root));
        if (map.Exists) Append(text, map);
        if (Directory.Exists(ManagerLibraries(root))) DirectoryStamp(text, ManagerLibraries(root), true);
        return text.ToString();
    }

    static string Capture(string root, string mode, string ga, string metadata, string env, string selection, string inputs)
    {
        var state = State(root);
        var text = new StringBuilder();
        text.Append(env).Append('\n').Append(selection).Append('\n').Append(mode).Append('\n')
            .Append(ga).Append('\n').Append(metadata).Append('\n').Append(inputs);
        Append(text, new FileInfo(Path.Combine(state, "mapping-v1", selection + ".json")));
        var build = Path.Combine(state, "builds", env);
        var draft = Path.Combine(build, "draft");
        var proof = Path.Combine(build, "official-proof");
        if (Directory.Exists(proof)) DirectoryStamp(text, proof, false);
        if (Directory.Exists(draft) || !Directory.Exists(proof)) DirectoryStamp(text, draft, false);
        var interop = Path.Combine(state, "interop");
        DirectoryStamp(text, interop, false);
        var marker = new FileInfo(Path.Combine(interop, ManagerStamp));
        if (!marker.Exists || marker.Length != 32) throw new IOException("Missing InteropManager stamp");
        text.Append(Convert.ToHexString(File.ReadAllBytes(marker.FullName))).Append('\n');
        return text.ToString();
    }

    static bool Hex(string value)
    {
        if (value.Length != 64) return false;
        foreach (char c in value) if (!(c >= '0' && c <= '9' || c >= 'A' && c <= 'F')) return false;
        return true;
    }

    internal static bool Matches(string root, string mode, string ga, string metadata)
    {
        try
        {
            var state = State(root);
            var file = new FileInfo(Ready(root, mode));
            if (!file.Exists || file.Length > 1024 * 1024 || File.Exists(Path.Combine(state, "pending.json"))) return false;
            using var gate = File.Open(Path.Combine(state, "worker.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            var content = File.ReadAllText(file.FullName);
            var header = content.Split('\n', 3);
            if (header.Length != 3 || !Hex(header[0]) || !Hex(header[1])) return false;
            return content == Capture(root, mode, ga, metadata, header[0], header[1], Inputs(root));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static void Invalidate(string root, string mode) => File.Delete(Ready(root, mode));

    internal static void Publish(string root, string mode, string ga, string metadata, string env, string stateFile, string inputs)
    {
        var selection = Path.GetFileNameWithoutExtension(stateFile);
        if (!Hex(env) || !Hex(selection)) throw new InvalidDataException("Invalid mapping identity");
        var path = Ready(root, mode);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var data = Capture(root, mode, ga, metadata, env, selection, inputs);
        using (var output = File.Open(temp, FileMode.CreateNew, FileAccess.Write))
        {
            output.Write(Encoding.UTF8.GetBytes(data));
            output.Flush(true);
        }
        File.Move(temp, path, true);
    }
}
