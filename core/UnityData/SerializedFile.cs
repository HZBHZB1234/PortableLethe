using System.Text;

namespace LimbusPrivate.UnityData;

internal sealed class SerializedTypeInfo
{
    public int ClassId { get; init; }
    public int ScriptTypeIndex { get; init; }
    public bool IsStrippedType { get; init; }
}

internal sealed class SerializedObjectEntry
{
    public long PathId { get; init; }
    public long ByteStart { get; init; }   // absolute offset inside the SerializedFile
    public uint ByteSize { get; init; }
    public int TypeId { get; init; }
    public int ClassId { get; init; }
}

/// <summary>
/// Minimal SerializedFile ("CAB-...") reader: header, type table and object table.
///
/// Layout of the 48-byte header of modern SerializedFiles (v22+), all big-endian:
///   u32 metadataSize (0), u32 fileSize (0), u32 version, u32 dataOffset (0),
///   u8 endianFlag + 3 reserved, u32 metadataSize, i64 fileSize, i64 dataOffset, i64 unknown
/// The metadata that follows is written in the *file* endianness (endianFlag), which on Windows
/// builds is little-endian. Type trees are skipped, never required.
/// </summary>
internal sealed class SerializedFile
{
    public int Version { get; private set; }
    public bool ObjectDataBigEndian { get; private set; }
    public long DataOffset { get; private set; }
    public string UnityVersion { get; private set; } = "";
    public bool EnableTypeTree { get; private set; }
    public List<SerializedTypeInfo> Types { get; } = new();
    public List<SerializedObjectEntry> Objects { get; } = new();

    public byte[] Data { get; private set; } = Array.Empty<byte>();

    public static SerializedFile Parse(byte[] data)
    {
        var file = new SerializedFile { Data = data };
        file.ParseInternal();
        return file;
    }

    private void ParseInternal()
    {
        var cur = new ByteCursor(Data);

        // First 16 header bytes: metadataSize, fileSize, version, dataOffset (big-endian).
        // For v22+ the first four values are zeroed and repeated after the endian flag.
        cur.ReadUInt32BE();                        // metadata size (0 for v22+)
        cur.ReadUInt32BE();                        // file size (0 for v22+)
        Version = checked((int)cur.ReadUInt32BE());
        long dataOffset = cur.ReadUInt32BE();

        if (Version < 9)
            throw new InvalidDataException($"unsupported SerializedFile version {Version} (need >= 9)");

        ObjectDataBigEndian = cur.ReadByte() != 0;
        cur.Skip(3); // reserved
        bool be = ObjectDataBigEndian;

        if (Version >= 22)
        {
            cur.ReadUInt32BE();                    // metadata size
            cur.ReadInt64BE();                     // file size
            dataOffset = cur.ReadInt64BE();        // data offset
            cur.ReadInt64BE();                     // unknown
        }

        DataOffset = dataOffset;

        if (Version >= 7)
            UnityVersion = cur.ReadNullTerminatedUtf8();

        if (Version >= 8)
            cur.ReadInt32(be);                     // target platform

        EnableTypeTree = true;
        if (Version >= 13)
            EnableTypeTree = cur.ReadByte() != 0;

        int typeCount = cur.ReadInt32(be);
        if (typeCount < 0 || typeCount > 65_536)
            throw new InvalidDataException($"implausible type count {typeCount}");
        for (int i = 0; i < typeCount; i++) Types.Add(ReadType(cur, isRefType: false));

        int bigIdEnabled = 0;
        if (Version is >= 7 and < 14)
            bigIdEnabled = cur.ReadInt32(be);

        int objectCount = cur.ReadInt32(be);
        if (objectCount < 0 || objectCount > 10_000_000)
            throw new InvalidDataException($"implausible object count {objectCount}");

        for (int i = 0; i < objectCount; i++)
        {
            cur.Align(4);
            long pathId = bigIdEnabled != 0 || Version >= 14 ? cur.ReadInt64(be) : cur.ReadInt32(be);
            long byteStart = Version >= 22 ? cur.ReadInt64(be) : cur.ReadUInt32(be);
            uint byteSize = cur.ReadUInt32(be);
            int typeId = cur.ReadInt32(be);

            int classId;
            if (Version < 16)
            {
                classId = cur.ReadUInt16(be);
                if (Version < 11) cur.Skip(2);               // is_destroyed
                if (Version is >= 11 and < 17) cur.Skip(2);  // script type index
            }
            else
            {
                classId = typeId >= 0 && typeId < Types.Count ? Types[typeId].ClassId : -1;
                if (Version is 15 or 16) cur.Skip(1);        // is_stripped
            }

            long absolute = DataOffset + byteStart;
            Objects.Add(new SerializedObjectEntry
            {
                PathId = pathId,
                ByteStart = absolute,
                ByteSize = byteSize,
                TypeId = typeId,
                ClassId = classId,
            });
        }

        // Scripts / externals / ref types / user info are intentionally not parsed: TextAsset
        // extraction only needs the object table.
    }

    private SerializedTypeInfo ReadType(ByteCursor cur, bool isRefType)
    {
        bool be = ObjectDataBigEndian;
        int classId = cur.ReadInt32(be);
        bool isStripped = false;
        if (Version >= 16) isStripped = cur.ReadByte() != 0;
        int scriptTypeIndex = -1;
        if (Version >= 17) scriptTypeIndex = cur.ReadInt16(be);

        if (Version >= 13)
        {
            bool hasScriptId =
                (isRefType && scriptTypeIndex >= 0) ||
                (Version < 16 && classId < 0) ||
                (Version >= 16 && classId == 114);
            if (hasScriptId) cur.Skip(16);
            cur.Skip(16); // old type hash
        }

        if (EnableTypeTree)
        {
            int typeTreeSerializedSize = 0;
            if (Version >= 23)
            {
                cur.Skip(16); // type tree content hash
                typeTreeSerializedSize = cur.ReadInt32(be);
            }

            if (Version >= 12 || Version == 10)
            {
                if (Version < 23 || typeTreeSerializedSize != 0)
                    SkipTypeTreeBlob(cur, be);
            }
            else
            {
                throw new NotSupportedException($"type-tree format for SerializedFile v{Version} is not supported");
            }

            if (Version >= 21)
            {
                if (isRefType)
                {
                    cur.ReadNullTerminatedUtf8(); // class name
                    cur.ReadNullTerminatedUtf8(); // namespace
                    cur.ReadNullTerminatedUtf8(); // assembly name
                }
                else
                {
                    int depCount = cur.ReadInt32(be);
                    if (depCount < 0 || depCount > 65_536) throw new InvalidDataException("bad type dependency count");
                    cur.Skip(depCount * 4);
                }
            }
        }

        return new SerializedTypeInfo { ClassId = classId, ScriptTypeIndex = scriptTypeIndex, IsStrippedType = isStripped };
    }

    /// <summary>
    /// Skips a serialized type-tree blob (node array + shared string buffer) without materialising it.
    /// </summary>
    private void SkipTypeTreeBlob(ByteCursor cur, bool be)
    {
        if (Version >= 23)
        {
            var magic = cur.ReadBytes(4);
            if (Encoding.ASCII.GetString(magic) != "mhtt")
                throw new InvalidDataException("invalid type tree blob magic");
            int formatVersion = cur.ReadInt32(be);
            if (formatVersion != Version)
                throw new InvalidDataException($"type tree format version {formatVersion} != SerializedFile version {Version}");
        }

        int nodeCount = cur.ReadInt32(be);
        if (nodeCount < 0 || nodeCount > 1_000_000) throw new InvalidDataException($"implausible type tree node count {nodeCount}");
        int stringBufferSize = cur.ReadInt32(be);
        if (stringBufferSize < 0) throw new InvalidDataException("negative type tree string buffer size");

        int nodeStructSize = Version >= 19 ? 32 : 24;
        cur.Skip(checked(nodeCount * nodeStructSize));
        cur.Skip(stringBufferSize);
    }
}
