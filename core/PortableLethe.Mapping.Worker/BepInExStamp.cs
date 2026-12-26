using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using PortableLethe.Mapping;

// Compatibility with this BepInEx build's Il2CppInteropManager.ComputeHash.
// This is a cache hint only. PortableLethe still validates its own inputs and proxies.
internal static class BepInExStamp
{
    internal static string Compute(string root)
    {
        string bep = Path.Combine(root, "BepInEx");
        string core = Path.Combine(bep, "core");
        // The manager resolves unity-libs relative to IL2CPPInteropAssembliesPath.
        // Its rename map, however, always lives under BepInEx.
        string libs = ReadyState.ManagerLibraries(root);
        string map = ReadyState.ManagerMap(root);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        byte[] buffer = new byte[81920];
        void AppendFile(string path)
        {
            using var stream = File.OpenRead(path);
            int size;
            while ((size = stream.Read(buffer, 0, buffer.Length)) > 0)
                hash.AppendData(buffer, 0, size);
        }
        void Text(string value) => hash.AppendData(Encoding.UTF8.GetBytes(value));
        AppendFile(Path.Combine(root, "GameAssembly.dll"));
        if (Directory.Exists(libs))
        {
            // Preserve the manager's enumeration order.
            foreach (string dll in Directory.EnumerateFiles(libs, "*.dll", SearchOption.TopDirectoryOnly))
            {
                Text(Path.GetFileName(dll));
                AppendFile(dll);
            }
        }
        if (File.Exists(map)) AppendFile(map);
        foreach (var dll in new[] { "Il2CppInterop.Generator.dll", "Cpp2IL.Core.dll" })
            Text(AssemblyName.GetAssemblyName(Path.Combine(core, dll)).Version!.ToString());
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    internal static void Write(string interop, string value)
    {
        var target = Path.Combine(interop, ReadyState.ManagerStamp);
        // Stage outside the inventoried directory so an interrupted write is harmless.
        var temp = Path.Combine(Path.GetDirectoryName(interop)!, Guid.NewGuid().ToString("N") + ".tmp");
        using (var file = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(Encoding.ASCII.GetBytes(value));
            file.Flush(true);
        }
        try { File.Move(temp, target, true); }
        finally { File.Delete(temp); }
    }
}
