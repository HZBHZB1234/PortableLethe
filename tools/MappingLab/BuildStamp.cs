using System.Security.Cryptography;
using System.Text.Json;
using Il2CppInterop.Generator;

record BuildStamp(string GameAssembly, string Generator, string Map, string Pattern)
{
    public static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream));
    }

    public static BuildStamp Create(string gameAssembly, string map) =>
        new(Hash(gameAssembly), Hash(typeof(GeneratorOptions).Assembly.Location), Hash(map), Generation.Mask);

    public static BuildStamp Require(string gameAssembly, string map) => RequireHash(Hash(gameAssembly), map);

    public static BuildStamp RequireHash(string gaHash, string map)
    {
        var expected = JsonSerializer.Deserialize<BuildStamp>(File.ReadAllBytes(map + ".json"));
        var current = new BuildStamp(gaHash, Hash(typeof(GeneratorOptions).Assembly.Location), Hash(map), Generation.Mask);
        if (expected != current) throw new InvalidDataException("GA, generator, regex or candidate hash mismatch");
        return current;
    }
}
