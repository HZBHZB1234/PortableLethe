using System.IO.Compression;
using System.Text;
using PortableLethe.Mapping;

static class CacheFixtures
{
    static byte[] Zip(string csv)
    {
        using var bytes = new MemoryStream();
        using (var gzip = new GZipStream(bytes, CompressionLevel.Optimal, true))
            gzip.Write(Encoding.UTF8.GetBytes(csv));
        return bytes.ToArray();
    }

    static MemoryStream Resource(MappingScope scope, byte[] gzip, int version = 1)
    {
        var stream = new MemoryStream();
        using var w = new BinaryWriter(stream, Encoding.UTF8, true);
        w.Write(0xFAB11BAFu);
        w.Write(39);
        w.Write(380);
        w.Write(4);
        w.Write(1);
        w.Write(new byte[30 * 12 + 4]);
        w.Write(384);
        w.Write(Encoding.ASCII.GetBytes("LETHENAMES"));
        w.Write(version);
        var header = Encoding.UTF8.GetBytes($"gameassembly_sha256={scope.GameAssembly}\nregex={scope.Pattern}\nscanmethodrefs={scope.ScanMethodRefs}\ncpp2il=test\nil2cppinterop=test\n\n");
        w.Write(header.Length + gzip.Length);
        w.Write(header);
        w.Write(gzip);
        w.Write(Encoding.ASCII.GetBytes("ignored export tail"));
        stream.Position = 0;
        return stream;
    }

    public static void Run(string root)
    {
        if (Directory.Exists(root)) throw new IOException("Use a fresh fixture directory");
        var scope = new MappingScope(new string('A', 64), "env1", PlayMode.Modded, Cold.Mask, true);
        var ga = scope.GameAssembly;
        var temp = Zip(".X;Server.X\n.X::field_X;name");
        var official = Zip(".Y;Server.Y");
        var revised = Zip(".Y;Server.Z");
        var cache = new MappingCache(root, scope);
        int passed = 0;
        void Test(bool ok, string name)
        {
            if (!ok) throw new Exception("Failed: " + name);
            passed++;
        }
        bool Yes(byte[] _) => true;
        bool Never(byte[] _) => throw new Exception("Unexpected validation");
        Selection Offer(byte[] data, Func<byte[], bool> validate)
        {
            using var stream = Resource(scope, data);
            return cache.Official(stream, validate);
        }

        Test(cache.Current().Active == null, "clean install");
        Test(cache.Temporary(ga, temp, Yes).Regenerate, "temporary");
        var previous = cache.Current().Active!.Id;
        Test(new MappingCache(root, scope).Current().Active?.Id == previous, "restart offline");
        var other = scope with { GameAssembly = new string('B', 64) };
        using var stale = Resource(other, official);
        Test(cache.Official(stale, Never).Reason == "wrong-build", "stale GA");
        using var incompatible = Resource(scope with { ScanMethodRefs = false }, official);
        Test(cache.Official(incompatible, Never).Reason == "incompatible-options", "scan flag");
        using var unknown = Resource(scope, official, 2);
        Test(cache.Official(unknown, Never).Reason == "invalid-resource", "format version");
        Test(Offer(official[..^2], Never).Reason == "invalid-resource", "truncated");
        var crc = official.ToArray();
        crc[^8] ^= 1;
        Test(Offer(crc, Never).Reason == "invalid-resource", "corrupt CRC");
        Test(Offer(Zip(".X;A\n.X;B"), Never).Reason == "invalid-resource", "duplicate");
        Test(Offer(official, _ => false).Active?.Id == previous, "rejected");
        try { Offer(official, _ => throw new IOException("fixture interruption")); }
        catch (IOException) { }
        Test(cache.Current().Active?.Id == previous, "interrupted validation");
        var switched = Offer(official, Yes);
        Test(switched.Regenerate && switched.Active!.Gzip.SequenceEqual(official), "whole replacement");
        Test(cache.Temporary(ga, temp, Never).Reason == "official-preferred", "no demotion");
        Test(Offer(revised, Yes).Regenerate, "same GA revision");
        Test(cache.Rollback(_ => false).Reason == "rollback-validation-failed" && cache.Current().Active?.Id == NamesSection.ContentId(revised), "rollback preflight");
        Test(cache.Rollback().Active?.Id == switched.Active!.Id, "revision rollback");
        Test(Offer(revised, Never).Reason == "rolled-back", "do not repeat rejected revision");
        foreach (var isolated in new[] { other, scope with { EnvironmentId = "env2" }, scope with { Pattern = "other-pattern" },
            scope with { Mode = PlayMode.Private }, scope with { Mode = PlayMode.Vanilla } })
            Test(new MappingCache(root, isolated).Current().Active == null, "scope isolation");

        var second = new MappingCache(root, other);
        second.Temporary(other.GameAssembly, temp, Yes);
        var equivalent = Zip(".X::field_X;name\r\n.X;Server.X\r\n");
        equivalent[4] ^= 1;
        using var confirmation = Resource(other, equivalent);
        var same = second.Official(confirmation, Never);
        Test(same.Active?.Official == true && !same.Regenerate && same.Active.Id == previous, "equivalent confirmation");
        var privateCache = new MappingCache(root, scope with { Mode = PlayMode.Private });
        privateCache.Temporary(ga, temp, Yes);
        using var accepted = Resource(scope, official);
        privateCache.Official(accepted, Yes);
        Test(privateCache.Rollback().Active?.Id == previous, "temporary rollback");
        Test(cache.Current().Active?.Official == true, "independent profiles");
        var brokenRoot = Path.Combine(root, "faults");
        var broken = new MappingCache(brokenRoot, scope);
        broken.Temporary(ga, temp, Yes);
        using var update = Resource(scope, official);
        broken.Official(update, Yes);
        var state = Directory.GetFiles(brokenRoot, "*.json", SearchOption.AllDirectories).Single();
        File.WriteAllText(state + ".interrupted.tmp", "{");
        Test(broken.Current().Active?.Official == true, "ignore incomplete staged writes");
        File.WriteAllText(state, File.ReadAllText(state).Replace(Convert.ToBase64String(official), Convert.ToBase64String(crc)));
        Test(broken.Current().Active?.Id == previous, "damaged current falls back");
        File.WriteAllText(state, "{");
        Test(broken.Current().Active == null, "invalid state fails closed");
        Test(broken.Temporary(ga, temp, Yes).Active?.Id == previous, "recover after invalid state");
        using var invalid = Resource(scope, official);
        invalid.Position = 384;
        invalid.WriteByte(0);
        Test(cache.Official(invalid, Never).Reason == "invalid-resource", "metadata self length");
        using var conflict = Resource(scope with { Pattern = "different" }, official);
        Test(cache.Official(conflict, Never).Reason == "incompatible-options", "regex");
        var vanilla = new MappingCache(Path.Combine(root, "vanilla"), scope with { Mode = PlayMode.Vanilla });
        Test(vanilla.Temporary(ga, temp, Never).Active == null && !Directory.Exists(Path.Combine(root, "vanilla")), "vanilla no writes");
        Console.WriteLine($"cache fixtures passed={passed}");
    }
}
