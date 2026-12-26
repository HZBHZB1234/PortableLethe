// Offline checks for PortableLethe.Shim, plus an opt-in live metadata heal.
//
//   dotnet run --project core\PortableLethe.Shim.Tests -c Release
//   dotnet run --project core\PortableLethe.Shim.Tests -c Release -- --ensure <gameRoot>
using PortableLethe.Shim.Metadata;

Console.OutputEncoding = System.Text.Encoding.UTF8;

if (args.Length >= 2 && args[0] == "--ensure")
    return Ensure(args[1]);

return Offline();

static int Offline()
{
    int failed = 0;
    void Check(string what, bool ok, string detail = null)
    {
        Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}{(detail == null ? "" : "  (" + detail + ")")}");
        if (!ok) failed++;
    }

    string temp = Path.Combine(Path.GetTempPath(), "portablelethe-shim-tests-" + Guid.NewGuid().ToString("N"));
    try
    {
        Directory.CreateDirectory(Path.Combine(temp, "BepInEx", "core"));
        Directory.CreateDirectory(Path.Combine(temp, "LimbusCompany_Data", "il2cpp_data", "Metadata"));
        File.WriteAllBytes(Path.Combine(temp, "GameAssembly.dll"), new byte[16]);
        File.WriteAllBytes(Path.Combine(temp, "LimbusCompany_Data", "il2cpp_data", "Metadata", "global-metadata.dat"), new byte[16]);

        var p = CachePaths.Detect(temp);
        Check("artifact is BepInEx/decrypted-metadata.dat",
            p.Artifact == Path.Combine(temp, "BepInEx", "decrypted-metadata.dat"));
        Check("logs under PortableLethe/logs",
            p.LogFile.StartsWith(Path.Combine(temp, "PortableLethe", "logs") + Path.DirectorySeparatorChar));
        Check("state under PortableLethe/state",
            p.StateFile.StartsWith(Path.Combine(temp, "PortableLethe", "state") + Path.DirectorySeparatorChar));
        Check("config under PortableLethe/config",
            p.ConfigFile.StartsWith(Path.Combine(temp, "PortableLethe", "config") + Path.DirectorySeparatorChar));
        Check("encrypted metadata discovered",
            p.EncryptedMetadata == Path.Combine(temp, "LimbusCompany_Data", "il2cpp_data", "Metadata", "global-metadata.dat"));

        Directory.CreateDirectory(Path.GetDirectoryName(p.Artifact));
        byte[] good = new byte[16];
        BitConverter.GetBytes(MetadataCache.MetadataSanity).CopyTo(good, 0);
        BitConverter.GetBytes((uint)MetadataCache.Version).CopyTo(good, 4);
        File.WriteAllBytes(p.Artifact, good);
        Check("valid artifact accepted", MetadataCache.ArtifactLooksValid(p.Artifact, 0, out _));
        File.WriteAllBytes(p.Artifact, new byte[16]);
        Check("invalid artifact rejected", !MetadataCache.ArtifactLooksValid(p.Artifact, 0, out _));

        string cfg = p.ConfigFile;
        MetadataCache.Config.WriteDefault(cfg);
        Check("default config written", File.Exists(cfg));
        var loaded = MetadataCache.Config.Load(cfg);
        Check("default config enabled/version 39", loaded.Enabled && loaded.Version == 39);
    }
    finally
    {
        try { Directory.Delete(temp, true); } catch { }
    }

    Console.WriteLine(failed == 0 ? "ALL PASS" : failed + " FAILED");
    return failed == 0 ? 0 : 1;
}

static int Ensure(string root)
{
    var p = CachePaths.Detect(root);
    Directory.CreateDirectory(p.LogDir);
    Directory.CreateDirectory(p.StateDir);
    Directory.CreateDirectory(p.ConfigDir);
    MetadataCache.Config.WriteDefault(p.ConfigFile);
    Console.WriteLine("gameRoot: " + p.GameRoot);
    Console.WriteLine("artifact: " + p.Artifact);
    Console.WriteLine("state:    " + p.StateFile);
    var r = MetadataCache.EnsureFresh(p, Console.WriteLine);
    Console.WriteLine($"Ok={r.Ok} Skipped={r.Skipped} Reason={r.Reason}");
    Console.WriteLine($"GA sha256: {r.GaSha256}");
    Console.WriteLine($"artifact sha256: {r.ArtifactSha256} size={r.ArtifactSize} elapsed={r.ElapsedSec}s");
    return r.Ok ? 0 : 1;
}
