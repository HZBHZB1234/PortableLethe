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
        new(Hash(gameAssembly), Hash(typeof(GeneratorOptions).Assembly.Location), Hash(map), Cold.Mask);

    public static BuildStamp Require(string gameAssembly, string map)
    {
        var expected = JsonSerializer.Deserialize<BuildStamp>(File.ReadAllBytes(map + ".json"));
        var current = Create(gameAssembly, map);
        if (expected != current) throw new InvalidDataException("GA, generator, regex or candidate hash mismatch");
        return current;
    }
}
