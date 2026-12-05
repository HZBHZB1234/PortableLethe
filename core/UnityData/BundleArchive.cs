using System.Text;
using K4os.Compression.LZ4;

namespace PortableLethe.UnityData;

/// <summary>One directory node of a UnityFS bundle (path + range inside the decompressed data area).</summary>
internal sealed class BundleNode
{
    public long Offset { get; init; }
    public long Size { get; init; }
    public uint Flags { get; init; }
    public string Path { get; init; } = "";
}

/// <summary>
/// Reader for the UnityFS container ("UnityFS\0", big-endian header) used by Addressables asset
/// bundles. Only what the extractor needs is implemented; LZMA / LZHAM / encrypted archives are
/// rejected with a clear message (the Limbus Company S1 bundles use LZ4/LZ4HC).
/// </summary>
internal sealed class BundleArchive
{
    // Archive flags (modern / Unity 2019.4.15+ flag set).
    private const uint CompressionTypeMask = 0x3F;
    private const uint BlocksInfoAtEnd = 0x80;
    private const uint BlockInfoNeedPaddingAtStart = 0x200;

    private readonly byte[] _data;
    private readonly List<(int CompressedSize, int UncompressedSize, ushort Flags)> _blocks = new();

    public int FormatVersion { get; private set; }
    public string EngineVersion { get; private set; } = "";
    public string PlayerRevision { get; private set; } = "";
    public uint Flags { get; private set; }
    public byte[] DecompressedData { get; private set; } = Array.Empty<byte>();
    public List<BundleNode> Nodes { get; } = new();

    private BundleArchive(byte[] data) => _data = data;

    public byte[]? GetNodeData(BundleNode node)
    {
        if (node.Offset < 0 || node.Size < 0) return null;
        long end = node.Offset + node.Size;
        if (end > DecompressedData.Length) return null;
        int off = checked((int)node.Offset);
        int len = checked((int)node.Size);
        var buf = new byte[len];
        Buffer.BlockCopy(DecompressedData, off, buf, 0, len);
        return buf;
    }

    public static BundleArchive Open(byte[] fileBytes, Action<string>? log = null)
    {
        log ??= _ => { };
        var archive = new BundleArchive(fileBytes);
        archive.Parse();
        log($"bundle: UnityFS format={archive.FormatVersion} engine='{archive.EngineVersion}' " +
            $"revision='{archive.PlayerRevision}' flags=0x{archive.Flags:x} " +
            $"blocks={archive._blocks.Count} nodes={archive.Nodes.Count} " +
            $"decompressed={archive.DecompressedData.Length}");
        return archive;
    }

    private void Parse()
    {
        var cur = new ByteCursor(_data);

        string signature = cur.ReadNullTerminatedUtf8();
        if (signature != "UnityFS")
            throw new InvalidDataException($"not a UnityFS bundle (signature '{signature}')");

        FormatVersion = (int)cur.ReadUInt32BE();
        EngineVersion = cur.ReadNullTerminatedUtf8();
        PlayerRevision = cur.ReadNullTerminatedUtf8();
        cur.ReadInt64BE(); // total archive size (== file length for complete downloads)
        int compressedBlocksInfoSize = checked((int)cur.ReadUInt32BE());
        int uncompressedBlocksInfoSize = checked((int)cur.ReadUInt32BE());
        Flags = cur.ReadUInt32BE();

        bool modernFlags = FormatVersion >= 7;
        uint encryptionMask = modernFlags ? 0x1400u : 0x200u;
        if ((Flags & encryptionMask) != 0)
            throw new NotSupportedException("encrypted UnityFS archives (Unity CN) are not supported");

        if (FormatVersion >= 7) cur.Align(16);
        int dataStartWhenInfoAtEnd = cur.Position;

        bool blocksInfoAtEnd = (Flags & BlocksInfoAtEnd) != 0;
        if (blocksInfoAtEnd)
        {
            int fileLength = _data.Length;
            int pos = fileLength - compressedBlocksInfoSize;
            if (pos < 0) throw new InvalidDataException("block info lies before the file start");
            cur.Position = pos;
        }

        byte[] blocksInfoCompressed = cur.ReadBytes(compressedBlocksInfoSize);
        byte compression = (byte)(Flags & CompressionTypeMask);
        byte[] blocksInfo = DecompressBlock(blocksInfoCompressed, uncompressedBlocksInfoSize, compression);
        ParseBlocksInfo(blocksInfo);

        int dataStart;
        if (blocksInfoAtEnd)
        {
            dataStart = dataStartWhenInfoAtEnd;
        }
        else
        {
            if (modernFlags && (Flags & BlockInfoNeedPaddingAtStart) != 0) cur.Align(16);
            dataStart = cur.Position;
        }

        DecompressBlocks(dataStart);
    }

    private void ParseBlocksInfo(byte[] blocksInfo)
    {
        // The blocks-info structure is big-endian like the rest of the UnityFS header.
        var cur = new ByteCursor(blocksInfo);
        cur.Skip(16); // uncompressed data hash (Hash128)

        int blockCount = checked((int)cur.ReadUInt32BE());
        if (blockCount < 0 || blockCount > 1_000_000)
            throw new InvalidDataException($"implausible block count {blockCount}");

        for (int i = 0; i < blockCount; i++)
        {
            int uncompressedSize = checked((int)cur.ReadUInt32BE());
            int compressedSize = checked((int)cur.ReadUInt32BE());
            ushort blockFlags = cur.ReadUInt16BE();
            if (uncompressedSize < 0 || compressedSize < 0)
                throw new InvalidDataException("negative block size in blocks info");
            _blocks.Add((compressedSize, uncompressedSize, blockFlags));
        }

        int nodeCount = checked((int)cur.ReadUInt32BE());
        if (nodeCount < 0 || nodeCount > 65_536)
            throw new InvalidDataException($"implausible node count {nodeCount}");
        for (int i = 0; i < nodeCount; i++)
        {
            long offset = cur.ReadInt64BE();
            long nodeSize = cur.ReadInt64BE();
            uint nodeFlags = cur.ReadUInt32BE();
            string path = cur.ReadNullTerminatedUtf8();
            Nodes.Add(new BundleNode { Offset = offset, Size = nodeSize, Flags = nodeFlags, Path = path });
        }
    }

    private void DecompressBlocks(int dataStart)
    {
        long total = 0;
        foreach (var block in _blocks) total += block.UncompressedSize;
        if (total > int.MaxValue) throw new InvalidDataException($"bundle decompresses to {total} bytes (too large)");
        DecompressedData = new byte[total];

        var cur = new ByteCursor(_data);
        cur.Position = dataStart;
        int written = 0;
        foreach (var block in _blocks)
        {
            byte[] compressed = cur.ReadBytes(block.CompressedSize);
            byte[] plain = DecompressBlock(compressed, block.UncompressedSize, (byte)(block.Flags & CompressionTypeMask));
            Buffer.BlockCopy(plain, 0, DecompressedData, written, plain.Length);
            written += plain.Length;
        }

        if (written != DecompressedData.Length)
            throw new InvalidDataException($"decompressed {written} of {DecompressedData.Length} bytes");
    }

    private static byte[] DecompressBlock(byte[] input, int uncompressedSize, byte compression)
    {
        switch (compression)
        {
            case 0: // none
                if (input.Length == uncompressedSize) return input;
                var copy = new byte[uncompressedSize];
                Buffer.BlockCopy(input, 0, copy, 0, Math.Min(input.Length, uncompressedSize));
                return copy;
            case 2: // LZ4
            case 3: // LZ4HC
                return DecodeLz4Block(input, uncompressedSize);
            case 1:
                throw new NotSupportedException("LZMA compressed UnityFS blocks are not supported");
            case 4:
                throw new NotSupportedException("LZHAM compressed UnityFS blocks are not supported");
            default:
                throw new NotSupportedException($"unknown UnityFS compression flag {compression}");
        }
    }

    /// <summary>
    /// Decode one raw LZ4 block (no frame header) with K4os, normalising every failure to
    /// <see cref="InvalidDataException"/> — this reader's contract for malformed input.
    /// </summary>
    private static byte[] DecodeLz4Block(byte[] input, int uncompressedSize)
    {
        if (uncompressedSize < 0) throw new ArgumentOutOfRangeException(nameof(uncompressedSize));
        var dst = new byte[uncompressedSize];
        if (uncompressedSize == 0) return dst;

        int written;
        try
        {
            written = LZ4Codec.Decode(input, 0, input.Length, dst, 0, uncompressedSize);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidDataException($"malformed LZ4 block: {ex.Message}", ex);
        }

        if (written != uncompressedSize)
            throw new InvalidDataException($"LZ4 produced {written} of {uncompressedSize} bytes");
        return dst;
    }
}
