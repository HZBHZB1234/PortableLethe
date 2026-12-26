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
using Microsoft.Extensions.Logging;
using System.Diagnostics;

static class Generation
{
    public const string Mask = @"^(?!(ENKEPHALINE|FAMINEBLOOD|NONBLOCKING)$)[A-P]{11}$";

    public static void Run(string ga, string metadata, string libs, UnityVersion version, string root, string? map, bool singlePass = false)
    {
        using var trace = new GenerationTrace();
        InstructionSetRegistry.RegisterInstructionSet<X86InstructionSet>(DefaultInstructionSets.X86_32);
        InstructionSetRegistry.RegisterInstructionSet<X86InstructionSet>(DefaultInstructionSets.X86_64);
        LibCpp2IlBinaryRegistry.RegisterBuiltInBinarySupport();
        Cpp2IlApi.InitializeLibCpp2Il(ga, metadata, version);
        trace.Mark("Cpp2IL.init");
        var layers = new List<Cpp2IlProcessingLayer> { new AttributeInjectorProcessingLayer() };
        foreach (var layer in layers) layer.PreProcess(Cpp2IlApi.CurrentAppContext, layers);
        foreach (var layer in layers) layer.Process(Cpp2IlApi.CurrentAppContext);
        trace.Mark("Cpp2IL.attributes");
        var source = new AsmResolverDllOutputFormatDefault().BuildAssemblies(Cpp2IlApi.CurrentAppContext);
        trace.Mark("Cpp2IL.assemblies");
        LibCpp2IlMain.Reset();
        Cpp2IlApi.CurrentAppContext = null;
        source.Single(a => a.Name == "Assembly-CSharp").Write(Path.Combine(root, "Assembly-CSharp.dll"));
        trace.Mark("dummy.write");
        Console.WriteLine($"Cpp2IL assemblies={source.Count}, generating proxies");
        var options = new GeneratorOptions
        {
            GameAssemblyPath = ga,
            Source = source,
            UnityBaseLibsDir = libs,
            OutputDir = Directory.CreateDirectory(Path.Combine(root, "proxies")).FullName,
            ObfuscatedNamesRegex = new Regex(Mask)
        };
        if (map != null) options.ReadRenameMap(map);
        if (singlePass) SinglePass.Run(options, root, trace);
        else
        {
            Il2CppInteropGenerator.Create(options).AddLogger(trace.Logger).AddInteropAssemblyGenerator().Run();
            trace.Mark("interop.all");
        }
        if (!File.Exists(Path.Combine(options.OutputDir, "Assembly-CSharp.dll"))) throw new IOException("Missing proxy");
    }
}

internal sealed class GenerationTrace : ILogger, IDisposable
{
    readonly bool enabled = Environment.GetEnvironmentVariable("PL_MAPPING_TIMING") == "1";
    readonly Stopwatch clock = Stopwatch.StartNew();
    long previous;
    string? stage;

    public ILogger Logger => enabled ? this : NullLogger.Instance;

    public void Mark(string name)
    {
        if (!enabled) return;
        long now = clock.ElapsedMilliseconds;
        Console.WriteLine($"TIMING {name} ms={now - previous} elapsed_ms={now}");
        previous = now;
    }

    public bool IsEnabled(LogLevel level) => enabled && level == LogLevel.Information;
    public IDisposable BeginScope<TState>(TState state) => NullLogger.Instance.BeginScope(state)!;

    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
    {
        if (!IsEnabled(level)) return;
        var message = format(state, error);
        if (message.EndsWith("...", StringComparison.Ordinal)) stage = message[..^3];
        if (stage != null && message.StartsWith("Done in ", StringComparison.Ordinal))
        {
            Console.WriteLine($"PASS {stage} {message[8..]}");
            stage = null;
        }
    }

    public void Dispose()
    {
        if (!enabled) return;
        using var proc = Process.GetCurrentProcess();
        Console.WriteLine($"PEAK working_set_bytes={proc.PeakWorkingSet64} cpu_ms={proc.TotalProcessorTime.TotalMilliseconds:F0}");
    }
}
