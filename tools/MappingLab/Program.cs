using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mono.Cecil;

try
{
    if (args.FirstOrDefault() == "compare") { Equivalence.Run(args); return; }
    if (args.FirstOrDefault() == "replay") { Environment.ExitCode = Replay.Run(args); return; }
    if (args.Length == 2 && args[0] == "cache-test") { CacheFixtures.Run(args[1]); return; }
    if (args.Length == 4 && args[0] == "official")
    {
        using var resource = File.OpenRead(args[1]);
        var names = PortableLethe.Mapping.NamesSection.Read(resource);
        if (names.Pattern != Cold.Mask || !names.ScanMethodRefs || names.GameAssembly != BuildStamp.Hash(args[2]))
            throw new InvalidDataException("Incompatible official map");
        if (Directory.Exists(args[3])) throw new IOException("Use a new directory");
        Directory.CreateDirectory(args[3]);
        var map = Path.Combine(args[3], "official.csv.gz");
        using (var file = File.Open(map, FileMode.CreateNew, FileAccess.Write)) file.Write(names.Map);
        Audit.Save(map + ".json", BuildStamp.Create(args[2], map));
        Console.WriteLine($"Extracted for offline validation only. Cpp2IL={names.Cpp2Il} generator={names.Interop}");
        return;
    }
    if (args.Length == 1 && args[0] == "selftest") { Fixtures.Run(); return; }
    if (args.FirstOrDefault() == "reference") { Environment.ExitCode = Verify.Reference(args); return; }
    if (args.FirstOrDefault() == "verify") { Environment.ExitCode = Verify.Run(args); return; }
    if (args.FirstOrDefault() == "plugins" && args.Length >= 3)
    {
        using var module = ModuleDefinition.ReadModule(args[1]);
        foreach (var plugin in args.Skip(2))
            if (Verify.Plugin(plugin, module).References.Any(x => x.Status != "ok")) Environment.ExitCode = 3;
        return;
    }
    if (args.FirstOrDefault() == "draft") { Draft.Run(args); return; }
    if (args.FirstOrDefault() == "audit") { Environment.ExitCode = Audit.Run(args); return; }
    if (args.Length < 3) throw new ArgumentException("Commands: seed, match, match-dummy, cold, draft, compare, audit, reference, plugins, verify, official, replay, cache-test, selftest. See README.md.");
    if (args[0] == "cold") { Cold.Run(args); return; }
    Structures.Run(args);
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    Environment.ExitCode = 1;
}
