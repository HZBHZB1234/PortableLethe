using System.Buffers.Binary;
using System.Text;

namespace PortableLethe.UnityData;

/// <summary>Resolved Addressables bundle information (the fields we need from a catalog location).</summary>
internal sealed class BundleLocationInfo
{
    public string Key { get; init; } = "";
    public string InternalId { get; init; } = "";

    /// <summary>
    /// The *bundle's* own internal id (its URL for a remote bundle), as opposed to
    /// <see cref="InternalId"/>, which is the asset's own id when the key is an asset.
    ///
    /// This is what the cache inner directory name comes from: the bundle file name's trailing
    /// 32-hex (`unitsprite_s1_0_assets_all_24c12c....bundle` -> `24c12c...`). For an asset key the
    /// key itself carries no hex at all, so without this field the only way to find the cached
    /// bundle was enumerating the cache directory tree.
    /// </summary>
    public string BundleInternalId { get; init; } = "";

    public string Provider { get; init; } = "";
    public string BundleName { get; init; } = "";   // ABRO.bundle_name == outer cache directory
    public string HashHex { get; init; } = "";      // ABRO.hash (content Hash128), not the file name suffix
    public long Crc { get; init; }
    public long Size { get; init; }
}

/// <summary>
/// Read-only parser for the Addressables *binary* catalog (magic 0x0DE38942). Versions 1 and 2 are
/// implemented (they share the 7×u32 location layout decoded by <see cref="ReadLocation"/>); any
/// other version is rejected up front instead of being parsed as garbage.
/// Binary format (matching UnityPy/AddressablesTools semantics):
///  - header: magic i32, version i32, KeysOffset, IdOffset, InstanceProviderOffset,
///    SceneProviderOffset, InitObjectsArrayOffset, BuildResultHashOffset (all u32 LE)
///  - encoded strings: value carries an offset (low 30 bits) plus flags:
///      0x80000000 = UTF-16, 0x40000000 = "dynamic" segmented string (low bits = offset of a chain
///      of (stringOffset, nextChainOffset) pairs, concatenated in reverse for version > 1)
///  - basic string = i32 length at (offset - 4) followed by the characters
///  - keys area = offset array of (keyValue, locationList) pairs
///  - location = 7 u32: primaryKey, internalId, providerId, dependencies (array), dependencyHash,
///    data (DecodeV2), type (SerializedType)
///  - DecodeV2 data for AssetBundleRequestOptions = { Hash128 hash, string bundleName, u32 crc, u32 size }
/// </summary>
internal sealed class AddressablesCatalog
{
    private const uint MaskDynamic = 0x40000000;
    private const uint MaskUnicode = 0x80000000;
    private const uint MaskOffset = 0x3FFFFFFF;
    private const uint NullValue = 0xFFFFFFFF;

    private readonly byte[] _data;
    // Random-access view over _data; the catalog is parsed sequentially by one thread.
    private readonly ByteCursor _cursor;

    public int Version { get; }
    public string BuildHash { get; }
    public int KeyCount { get; private set; }

    private readonly int _keysOffset;

    public static AddressablesCatalog Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        return new AddressablesCatalog(bytes);
    }

    public AddressablesCatalog(byte[] data)
    {
        _data = data;
        _cursor = new ByteCursor(data);
        if (data.Length < 32) throw new InvalidDataException("catalog too small");
        if (I32(0) != unchecked((int)0x0DE38942))
            throw new InvalidDataException($"bad catalog magic 0x{U32(0):X8} (expected 0x0DE38942)");

        Version = I32(4);
        // The location layout is decoded as the v1/v2 7×u32 record (ReadLocation, data at +20); v3
        // moved fields around, so accepting it here would silently parse garbage — the extractor
        // would then fall back to scanning the whole cache and merely look slow.
        if (Version is not (1 or 2))
            throw new InvalidDataException(
                $"unsupported catalog version {Version}: only versions 1 and 2 are implemented " +
                "(this parser decodes the v1/v2 location layout)");

        _keysOffset = checked((int)U32(8));
        int idOffset = checked((int)U32(12));
        int buildHashOffset = checked((int)U32(28));
        BuildHash = ReadEncodedString(unchecked((uint)buildHashOffset), null) ?? "";

        int keysByteLength = I32(_keysOffset - 4);
        KeyCount = keysByteLength > 0 ? keysByteLength / 4 / 2 : 0;
    }

    // ---------------------------------------------------------------- primitives

    private int I32(int pos) { Seek(pos); return _cursor.ReadInt32LE(); }

    private uint U32(int pos) { Seek(pos); return _cursor.ReadUInt32LE(); }

    private void Seek(int pos)
    {
        if (pos < 0 || pos > _data.Length)
            throw new EndOfStreamException($"catalog offset {pos} outside 0..{_data.Length}");
        _cursor.Position = pos;
    }

    /// <summary>
    /// Hash128 as 32 lower-case hex chars: the four words printed in declaration order, each as its
    /// value (identical to the previous <c>u32.ToString("x8")</c> concatenation).
    /// </summary>
    private string ReadHash128Hex(int offset)
    {
        Span<byte> hex = stackalloc byte[16];
        for (int i = 0; i < 4; i++)
            BinaryPrimitives.WriteUInt32BigEndian(hex.Slice(i * 4, 4), U32(offset + i * 4));
        return Convert.ToHexString(hex).ToLowerInvariant();
    }

    private string? ReadBasicString(int offset, bool unicode)
    {
        int length = I32(offset - 4);
        if (length < 0 || length > _data.Length - offset) return "";
        if (unicode)
            return Encoding.Unicode.GetString(_data, offset, length);
        return Encoding.Latin1.GetString(_data, offset, length);
    }

    private string? ReadEncodedString(uint encoded, char? separator)
    {
        if (encoded == NullValue) return null;
        bool unicode = (encoded & MaskUnicode) != 0;
        bool dynamic = (encoded & MaskDynamic) != 0 && separator.HasValue;
        int offset = checked((int)(encoded & MaskOffset));

        if (dynamic)
        {
            var parts = new List<string>();
            int pos = offset;
            for (int guard = 0; guard < 100_000; guard++)
            {
                uint partOffset = U32(pos);
                uint next = U32(pos + 4);
                parts.Add(ReadEncodedString(partOffset, null) ?? "");
                if (next == NullValue) break;
                pos = checked((int)next);
            }
            if (parts.Count == 1) return parts[0];
            if (Version > 1) parts.Reverse();
            return string.Join(separator!.Value, parts);
        }

        return ReadBasicString(offset, unicode);
    }

    private (string? Assembly, string? Class) ReadSerializedType(uint offset)
    {
        if (offset == NullValue) return (null, null);
        int off = checked((int)offset);
        uint assemblyOffset = U32(off);
        uint classOffset = U32(off + 4);
        return (ReadEncodedString(assemblyOffset, '.'), ReadEncodedString(classOffset, '.'));
    }

    private List<int> ReadOffsetArray(uint offset)
    {
        var result = new List<int>();
        if (offset == NullValue) return result;
        int off = checked((int)offset);
        int byteLength = I32(off - 4);
        if (byteLength < 0 || byteLength % 4 != 0) return result;
        int count = byteLength / 4;
        for (int i = 0; i < count; i++) result.Add(checked((int)U32(off + i * 4)));
        return result;
    }

    // ---------------------------------------------------------------- decode V2

    private (string? Assembly, string? Class, int ObjectOffset)? ReadDecodeHeader(uint encoded)
    {
        if (encoded == NullValue) return null;
        int off = checked((int)encoded);
        uint typeNameOffset = U32(off);
        int objectOffset = unchecked((int)U32(off + 4));
        var (assembly, cls) = ReadSerializedType(typeNameOffset);
        return (assembly, cls, objectOffset);
    }

    private string? DecodeString(uint encoded)
    {
        var header = ReadDecodeHeader(encoded);
        if (header is null) return null;
        var (_, cls, objectOffset) = header.Value;
        if (cls != "System.String") return null;
        if (objectOffset == -1) return "";
        uint stringOffset = U32(objectOffset);
        byte separatorByte = _data[objectOffset + 4];
        char? separator = separatorByte == 0 ? null : (char)separatorByte;
        return ReadEncodedString(stringOffset, separator);
    }

    private string? DecodeHash128(uint encoded)
    {
        var header = ReadDecodeHeader(encoded);
        if (header is null) return null;
        var (_, cls, objectOffset) = header.Value;
        if (cls != "UnityEngine.Hash128") return null;
        if (objectOffset == -1) return new string('0', 32);
        return ReadHash128Hex(objectOffset);
    }

    private bool TryDecodeBundleOptions(uint encoded, out BundleLocationInfo? info)
    {
        info = null;
        var header = ReadDecodeHeader(encoded);
        if (header is null) return false;
        var (_, cls, objectOffset) = header.Value;
        if (cls is null || !cls.EndsWith("AssetBundleRequestOptions", StringComparison.Ordinal)) return false;
        if (objectOffset == -1) return false;

        uint hashOffset = U32(objectOffset);
        uint bundleNameOffset = U32(objectOffset + 4);
        uint crc = U32(objectOffset + 8);
        uint size = U32(objectOffset + 12);

        string hashHex = ReadHash128Hex(checked((int)hashOffset));
        string? bundleName = ReadEncodedString(bundleNameOffset, '_');

        info = new BundleLocationInfo
        {
            HashHex = hashHex,
            BundleName = bundleName ?? "",
            Crc = crc,
            Size = size,
        };
        return true;
    }

    // ---------------------------------------------------------------- keys / locations

    public IEnumerable<(string Key, int LocationsOffset)> EnumerateKeys()
    {
        var entries = ReadOffsetArray((uint)_keysOffset);
        for (int i = 0; i + 1 < entries.Count; i += 2)
        {
            string? key;
            try
            {
                key = DecodeString((uint)entries[i]);
            }
            catch (Exception)
            {
                continue;
            }
            if (key is null) continue;
            yield return (key, entries[i + 1]);
        }
    }

    public List<BundleLocationInfo> ResolveBundleLocations(string keyPrefix)
    {
        var results = new List<BundleLocationInfo>();
        foreach (var (key, locationsOffset) in EnumerateKeys())
        {
            if (!key.Contains(keyPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (int locationOffset in ReadOffsetArray((uint)locationsOffset))
            {
                try
                {
                    var location = ReadLocation(locationOffset);
                    if (location is not null) results.Add(location);
                }
                catch (Exception)
                {
                    // malformed location: ignore, other candidates may still resolve
                }
            }
        }
        return results;
    }

    /// <summary>
    /// Maps each static-data table file name (the TextAsset's m_Name, no ".json") to the folder
    /// path(s) its catalog keys live under, relative to <c>StaticData/static-data/</c>
    /// (e.g. "battle-mirrordungeon", "RPGSystem/Common", or "" for a top-level file).
    ///
    /// The bundle's TextAsset objects carry only a file name - the directory a table came from
    /// exists only in the Addressables catalog key ("Assets/Resources_moved/StaticData/
    /// static-data/<folder>/<leaf>.json"). Two different folders can hold the same leaf name
    /// (mission / event-mission), so the value is a list; the caller writes the payload to every
    /// folder listed.
    /// </summary>
    public Dictionary<string, List<string>> ResolveStaticDataFolders(
        string marker = "/StaticData/static-data/")
    {
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, _) in EnumerateKeys())
        {
            int index = key.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (index < 0) continue;

            string rel = key[(index + marker.Length)..].TrimStart('/');
            if (rel.Length == 0) continue;

            int slash = rel.LastIndexOf('/');
            string folder = slash >= 0 ? rel[..slash] : "";
            string leaf = slash >= 0 ? rel[(slash + 1)..] : rel;
            if (leaf.Length == 0) continue;

            string stem = leaf.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? leaf[..^5] : leaf;
            if (stem.Length == 0) continue;

            if (!map.TryGetValue(stem, out var folders))
                map[stem] = folders = new List<string>();
            if (!folders.Contains(folder, StringComparer.OrdinalIgnoreCase))
                folders.Add(folder);
        }
        return map;
    }

    private BundleLocationInfo? ReadLocation(int offset)
    {
        uint primaryKeyEncoded = U32(offset);
        uint internalIdEncoded = U32(offset + 4);
        uint providerEncoded = U32(offset + 8);
        int depsOffset = unchecked((int)U32(offset + 12));
        uint dataEncoded = U32(offset + 20);

        string? key = ReadEncodedString(primaryKeyEncoded, '/');
        string? internalId = ReadEncodedString(internalIdEncoded, '/');
        string? provider = ReadEncodedString(providerEncoded, '.');

        if (!TryDecodeBundleOptions(dataEncoded, out var options) || options is null)
        {
            // An asset location does not carry the bundle itself: its dependency does. That is the
            // usual shape for anything that is not a bundle key (sprites, prefabs, ...), so walking
            // the chain is required, not optional - without it only bundle keys resolve.
            var resolved = ReadBundleFromDependencies(depsOffset, key ?? "");
            if (resolved is null) return null;

            return new BundleLocationInfo
            {
                Key = key ?? "",
                InternalId = internalId ?? "",
                BundleInternalId = resolved.BundleInternalId,
                Provider = provider ?? "",
                BundleName = resolved.BundleName,
                HashHex = resolved.HashHex,
                Crc = resolved.Crc,
                Size = resolved.Size,
            };
        }

        return new BundleLocationInfo
        {
            Key = key ?? "",
            InternalId = internalId ?? "",
            // The location itself is the bundle, so its id is the bundle's id.
            BundleInternalId = internalId ?? "",
            Provider = provider ?? "",
            BundleName = options.BundleName,
            HashHex = options.HashHex,
            Crc = options.Crc,
            Size = options.Size,
        };
    }

    /// <summary>The first dependency (depth-first) whose data is an AssetBundleRequestOptions.</summary>
    private BundleLocationInfo? ReadBundleFromDependencies(int depsOffset, string ownerKey, int depth = 0)
    {
        if (depth > 4) return null;

        foreach (int depOffset in ReadOffsetArray((uint)depsOffset))
        {
            uint primaryKeyEncoded = U32(depOffset);
            uint dataEncoded = U32(depOffset + 20);

            if (TryDecodeBundleOptions(dataEncoded, out var options) && options is not null)
            {
                return new BundleLocationInfo
                {
                    Key = ownerKey,
                    InternalId = ReadEncodedString(U32(depOffset + 4), '/') ?? "",
                    BundleInternalId = ReadEncodedString(U32(depOffset + 4), '/') ?? "",
                    Provider = ReadEncodedString(U32(depOffset + 8), '.') ?? "",
                    BundleName = options.BundleName,
                    HashHex = options.HashHex,
                    Crc = options.Crc,
                    Size = options.Size,
                };
            }

            int nested = unchecked((int)U32(depOffset + 12));
            var deeper = ReadBundleFromDependencies(nested, ownerKey, depth + 1);
            if (deeper is not null) return deeper;

            _ = primaryKeyEncoded; // kept for the record: the dependency's own key is not the asset key
        }

        return null;
    }
}








