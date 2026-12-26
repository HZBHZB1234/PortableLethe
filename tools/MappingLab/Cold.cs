using System.Text.RegularExpressions;
using AssetRipper.Primitives;
using Cpp2IL.Core;
using Cpp2IL.Core.Api;
using Cpp2IL.Core.InstructionSets;
using Cpp2IL.Core.OutputFormats;
using Cpp2IL.Core.ProcessingLayers;
using Il2CppInterop.Common;
using Il2CppInterop.Generator;
using Il2CppInterop.Generator.Runners;
using LibCpp2IL;
using Microsoft.Extensions.Logging.Abstractions;
using PortableLethe.Shim.Metadata;

// Standalone worker. No BepInEx initialization or probing of installed caches/config.
static class Cold
{
    public const string Mask = @"^(?!(ENKEPHALINE|FAMINEBLOOD|NONBLOCKING)$)[A-P]{11}$";

    public static void Run(string[] args)
    {
        if (args.Length is not (6 or 7))
            throw new ArgumentException("cold GameAssembly.dll global-metadata.dat unity-libs unityVersion freshDir [candidate.csv.gz]");
        var ga = Path.GetFullPath(args[1]);
        var md = Path.GetFullPath(args[2]);
        var libs = Path.GetFullPath(args[3]);
        var version = UnityVersion.Parse(args[4]);
        var root = Path.GetFullPath(args[5]);
        var map = args.Length == 7 ? Path.GetFullPath(args[6]) : null;
        if (!Directory.Exists(libs) || !File.Exists(ga) || !File.Exists(md)) throw new IOException("Missing cold inputs");
        if (Directory.Exists(root)) throw new IOException("Use a new directory");
        var stamp = map == null ? null : BuildStamp.Require(ga, map);
        Directory.CreateDirectory(root);
        Environment.CurrentDirectory = root;
        Console.WriteLine($"runtime={Environment.Version} corelib={typeof(object).Assembly.Location} unity={version}");
        var paths = CachePaths.Detect(root);
        paths.GameAssembly = ga;
        paths.EncryptedMetadata = md;
        Directory.CreateDirectory(paths.BepInExDir);
        var result = MetadataCache.EnsureFresh(paths, Console.WriteLine);
        if (!result.Ok || result.Skipped) throw new InvalidDataException(result.Reason);
        Console.WriteLine($"GA={result.GaSha256} metadata={result.ArtifactSha256}");

        InstructionSetRegistry.RegisterInstructionSet<X86InstructionSet>(DefaultInstructionSets.X86_32);
        InstructionSetRegistry.RegisterInstructionSet<X86InstructionSet>(DefaultInstructionSets.X86_64);
        LibCpp2IlBinaryRegistry.RegisterBuiltInBinarySupport();
        Cpp2IlApi.InitializeLibCpp2Il(ga, paths.Artifact, version);
        var layers = new List<Cpp2IlProcessingLayer> { new AttributeInjectorProcessingLayer() };
        foreach (var layer in layers) layer.PreProcess(Cpp2IlApi.CurrentAppContext, layers);
        foreach (var layer in layers) layer.Process(Cpp2IlApi.CurrentAppContext);
        var source = new AsmResolverDllOutputFormatDefault().BuildAssemblies(Cpp2IlApi.CurrentAppContext);
        LibCpp2IlMain.Reset();
        Cpp2IlApi.CurrentAppContext = null;
        source.Single(a => a.Name == "Assembly-CSharp").Write(Path.Combine(root, "Assembly-CSharp.dll"));
        Console.WriteLine($"Cpp2IL assemblies={source.Count}, generating proxies");
        var options = new GeneratorOptions
        {
            GameAssemblyPath = ga,
            Source = source,
            UnityBaseLibsDir = libs,
            OutputDir = Directory.CreateDirectory(Path.Combine(root, "proxies")).FullName,
            ObfuscatedNamesRegex = new Regex(Mask)
        };
        if (map != null)
        {
            if (BuildStamp.Require(ga, map) != stamp || stamp!.GameAssembly != result.GaSha256) throw new InvalidDataException("Build changed");
            options.ReadRenameMap(map);
        }
        Il2CppInteropGenerator.Create(options).AddLogger(NullLogger.Instance).AddInteropAssemblyGenerator().Run();
        if (!File.Exists(Path.Combine(options.OutputDir, "Assembly-CSharp.dll"))) throw new IOException("Missing proxy");
        Audit.Save(Path.Combine(root, "run.json"), new { result.GaSha256, result.ArtifactSha256, Unity = version.ToString(), Stamp = stamp, Mask });
        Console.WriteLine($"generated files={Directory.GetFiles(options.OutputDir).Length}");
    }
}
