using AssetRipper.Primitives;

try
{
    if (GenerationTrace.Progress) Console.OutputEncoding = System.Text.Encoding.UTF8;
    if (args.Length == 1 && args[0] == "check-runtime")
    {
        var dotnet = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "dotnet"));
        var core = Path.GetDirectoryName(typeof(object).Assembly.Location);
        if (Environment.Version.Major != 6 || !string.Equals(dotnet, core, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Expected bundled .NET 6 in " + dotnet + ", found " + core);
        Console.WriteLine($"Mapping host .NET {Environment.Version}, single-pass={SinglePass.Available}");
        return 0;
    }
    if (args.Length == 4 && args[0] is "prepare" or "rollback")
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", ".."));
        Preparation.Run(root, args[1], args[2], args[3], args[0] == "rollback");
        return 0;
    }
    bool single = args.Length == 6 && args[0] == "generate-single";
    if (single || args.Length is 6 or 7 && args[0] == "generate")
    {
        string output = Path.GetFullPath(args[5]);
        if (Directory.Exists(output)) throw new IOException("Generation directory must be new");
        var ga = Path.GetFullPath(args[1]);
        var metadata = Path.GetFullPath(args[2]);
        var libs = Path.GetFullPath(args[3]);
        var map = args.Length == 7 ? Path.GetFullPath(args[6]) : null;
        Directory.CreateDirectory(output);
        Environment.CurrentDirectory = output;
        Generation.Run(ga, metadata, libs, UnityVersion.Parse(args[4]), output, map, single);
        if (map == null && !single)
        {
            var pairs = Path.Combine(output, "pairs.json");
            var dummy = Path.Combine(output, "Assembly-CSharp.dll");
            Structures.Run(new[] { "match-dummy", Path.Combine(AppContext.BaseDirectory, "seed.gz"), dummy, pairs });
            Draft.Run(new[] { "draft", pairs, dummy, Path.Combine(output, "proxies", "Assembly-CSharp.dll"), ga, Path.Combine(output, "draft") });
        }
        return 0;
    }
    return 1;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    return 1;
}
