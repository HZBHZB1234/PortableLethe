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
static class Generation
{
    public const string Mask = @"^(?!(ENKEPHALINE|FAMINEBLOOD|NONBLOCKING)$)[A-P]{11}$";

    public static void Run(string ga, string metadata, string libs, UnityVersion version, string root, string? map)
    {
        InstructionSetRegistry.RegisterInstructionSet<X86InstructionSet>(DefaultInstructionSets.X86_32);
        InstructionSetRegistry.RegisterInstructionSet<X86InstructionSet>(DefaultInstructionSets.X86_64);
        LibCpp2IlBinaryRegistry.RegisterBuiltInBinarySupport();
        Cpp2IlApi.InitializeLibCpp2Il(ga, metadata, version);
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

            options.ReadRenameMap(map);
        }
        Il2CppInteropGenerator.Create(options).AddLogger(NullLogger.Instance).AddInteropAssemblyGenerator().Run();
        if (!File.Exists(Path.Combine(options.OutputDir, "Assembly-CSharp.dll"))) throw new IOException("Missing proxy");
    }
}
