using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace PortableLethe.Mapping;

public sealed record NamesSection(string GameAssembly, string Pattern, bool ScanMethodRefs,
    string Cpp2Il, string Interop, byte[] Map)
{
    const int MaxSection = 4 * 1024 * 1024;
    static readonly UTF8Encoding Strict = new(false, true);

    // v39 uses 31 (offset, byte length, record count) triples. The names
    // length excludes both the marker/version and the trailing export table.
    public static NamesSection Read(Stream stream)
    {
        using var reader = new BinaryReader(stream, Strict, true);
        stream.Position = 0;
        if (reader.ReadUInt32() != 0xFAB11BAF || reader.ReadInt32() != 39)
            throw new InvalidDataException("Expected v39 metadata");
        const int header = 8 + 31 * 12;
        long end = header;
        for (int i = 0; i < 31; i++)
        {
            long start = reader.ReadUInt32();
            long length = reader.ReadUInt32();
            reader.ReadUInt32();
            if (length == 0) continue;
            if (start < header || start + length > stream.Length)
                throw new InvalidDataException("Invalid metadata bounds");
            end = Math.Max(end, start + length);
        }
        stream.Position = end;
        if (reader.ReadUInt32() != end || Strict.GetString(reader.ReadBytes(10)) != "LETHENAMES" || reader.ReadInt32() != 1)
            throw new InvalidDataException("Missing or unsupported LETHENAMES section");
        int size = reader.ReadInt32();
        if (size is <= 0 or > MaxSection || size > stream.Length - stream.Position)
            throw new InvalidDataException("Invalid names section length");
        var data = reader.ReadBytes(size);
        int split = data.AsSpan().IndexOf(new byte[] { 10, 10 });
        if (data.Length != size || split is < 1 or > 16384) throw new InvalidDataException("Invalid names header");
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in Strict.GetString(data, 0, split).Split('\n'))
        {
            int sep = line.IndexOf('=');
            if (sep < 1 || sep == line.Length - 1 || !fields.TryAdd(line[..sep], line[(sep + 1)..]))
                throw new InvalidDataException("Malformed or duplicate names field");
        }
        string Get(string key) => fields.TryGetValue(key, out var value) ? value : throw new InvalidDataException("Missing " + key);
        var ga = Get("gameassembly_sha256");
        if (ga.Length != 64 || !ga.All(Uri.IsHexDigit) || !bool.TryParse(Get("scanmethodrefs"), out var scan))
            throw new InvalidDataException("Invalid GA or scan flag");
        var map = data[(split + 2)..];
        ContentId(map);
        return new(ga.ToUpperInvariant(), Get("regex"), scan, Get("cpp2il"), Get("il2cppinterop"), map);
    }

    // Identity is based on the effective dictionary, independent of gzip,
    // line endings and ordering. Refuse duplicate keys instead of picking one.
    public static string ContentId(byte[] map)
    {
        const int limit = 16 * 1024 * 1024;
        if (map.Length is < 18 or > MaxSection) throw new InvalidDataException("Invalid gzip length");
        using var gz = new GZipStream(new MemoryStream(map, false), CompressionMode.Decompress);
        using var plain = new MemoryStream();
        byte[] chunk = new byte[8192];
        int n;
        while ((n = gz.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (plain.Length + n > limit) throw new InvalidDataException("Map too large");
            plain.Write(chunk, 0, n);
        }
        if (plain.Length == 0 || BitConverter.ToUInt32(map, map.Length - 4) != plain.Length)
            throw new InvalidDataException("Missing or invalid gzip trailer");
        var rows = new SortedDictionary<string, string>(StringComparer.Ordinal);
        using var lines = new StringReader(Strict.GetString(plain.ToArray()).TrimStart('\uFEFF'));
        while (lines.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            var cols = line.Split(';');
            if (cols.Length != 2 || cols.Any(c => c.Length == 0 || c.Trim() != c || c.Any(char.IsControl)) ||
                !rows.TryAdd(cols[0], cols[1])) throw new InvalidDataException("Invalid or duplicate mapping");
        }
        if (rows.Count == 0) throw new InvalidDataException("Empty mapping");
        var text = string.Join("\n", rows.Select(row => row.Key + ";" + row.Value));
        return Convert.ToHexString(SHA256.HashData(Strict.GetBytes(text)));
    }
}
