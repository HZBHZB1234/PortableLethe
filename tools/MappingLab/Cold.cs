using AssetRipper.Primitives;
using PortableLethe.Shim.Metadata;

// Standalone worker. No BepInEx initialization or probing of installed caches/config.
static class Cold
{
    public const string Mask = Generation.Mask;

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

        if (map != null && (BuildStamp.Require(ga, map) != stamp || stamp!.GameAssembly != result.GaSha256))
            throw new InvalidDataException("Build changed");
        Generation.Run(ga, paths.Artifact, libs, version, root, map);
        var output = Path.Combine(root, "proxies");
        Audit.Save(Path.Combine(root, "run.json"), new { result.GaSha256, result.ArtifactSha256, Unity = version.ToString(), Stamp = stamp, Mask });
        Console.WriteLine($"generated files={Directory.GetFiles(output).Length}");
    }
}
