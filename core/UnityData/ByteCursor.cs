using System.Buffers.Binary;
using System.Text;

namespace PortableLethe.UnityData;

/// <summary>
/// Little-endian oriented cursor over a byte array. Big-endian helpers are provided for the
/// UnityFS header (which is big-endian, unlike SerializedFile / catalog data).
/// </summary>
internal sealed class ByteCursor
{
    private readonly byte[] _data;
    private readonly int _origin;
    private readonly int _end;
    private int _pos;

    public ByteCursor(byte[] data) : this(data, 0, data.Length)
    {
    }

    public ByteCursor(byte[] data, int offset, int length)
    {
        if (data is null) throw new ArgumentNullException(nameof(data));
        if (offset < 0 || length < 0 || offset > data.Length - length)
            throw new ArgumentOutOfRangeException(nameof(offset), $"cursor window {offset}+{length} outside 0..{data.Length}");
        _data = data;
        _origin = offset;
        _end = offset + length;
        _pos = offset;
    }

    public int Length => _end - _origin;
    public int Remaining => _end - _pos;
    public int Position
    {
        get => _pos - _origin;
        set
        {
            if (value < 0 || value > Length) throw new ArgumentOutOfRangeException(nameof(value));
            _pos = _origin + value;
        }
    }

    private void Require(int count)
    {
        if (count < 0 || count > Remaining)
            throw new EndOfStreamException($"need {count} bytes at {Position}, only {Remaining} left");
    }

    public void Skip(int count) { Require(count); _pos += count; }

    public void Align(int alignment)
    {
        if (alignment <= 1) return;
        int rel = _pos - _origin;
        int pad = (alignment - (rel % alignment)) % alignment;
        if (pad > 0) Skip(pad);
    }

    public byte ReadByte() { Require(1); return _data[_pos++]; }

    /// <summary>Consume <paramref name="count"/> bytes and hand them out as a span over the buffer.</summary>
    private Span<byte> Take(int count)
    {
        Require(count);
        var span = _data.AsSpan(_pos, count);
        _pos += count;
        return span;
    }

    public ushort ReadUInt16LE() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
    public short ReadInt16LE() => BinaryPrimitives.ReadInt16LittleEndian(Take(2));
    public uint ReadUInt32LE() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    public int ReadInt32LE() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
    public ulong ReadUInt64LE() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
    public long ReadInt64LE() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));

    // ---- big endian (UnityFS header) -------------------------------------

    public ushort ReadUInt16BE() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));
    public short ReadInt16BE() => BinaryPrimitives.ReadInt16BigEndian(Take(2));
    public uint ReadUInt32BE() => BinaryPrimitives.ReadUInt32BigEndian(Take(4));
    public int ReadInt32BE() => BinaryPrimitives.ReadInt32BigEndian(Take(4));
    public long ReadInt64BE() => BinaryPrimitives.ReadInt64BigEndian(Take(8));

    // ---- endianness-parameterised helpers (SerializedFile metadata follows the header flag) ----

    public ushort ReadUInt16(bool bigEndian) => bigEndian ? ReadUInt16BE() : ReadUInt16LE();
    public short ReadInt16(bool bigEndian) => bigEndian ? ReadInt16BE() : ReadInt16LE();
    public uint ReadUInt32(bool bigEndian) => bigEndian ? ReadUInt32BE() : ReadUInt32LE();
    public int ReadInt32(bool bigEndian) => bigEndian ? ReadInt32BE() : ReadInt32LE();
    public long ReadInt64(bool bigEndian) => bigEndian ? ReadInt64BE() : ReadInt64LE();

    public byte[] ReadBytes(int count)
    {
        Require(count);
        var buf = new byte[count];
        Buffer.BlockCopy(_data, _pos, buf, 0, count);
        _pos += count;
        return buf;
    }

    /// <summary>Null terminated UTF-8 string (used by UnityFS / SerializedFile headers).</summary>
    public string ReadNullTerminatedUtf8(int maxLength = 32767)
    {
        int start = _pos;
        int limit = Math.Min(_end, start + maxLength);
        int p = start;
        while (p < limit && _data[p] != 0) p++;
        if (p >= limit) throw new InvalidDataException($"unterminated string at {Position}");
        int len = p - start;
        _pos = p + 1;
        return Encoding.UTF8.GetString(_data, start, len);
    }
}
