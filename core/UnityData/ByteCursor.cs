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

    public ushort ReadUInt16LE() { Require(2); ushort v = (ushort)(_data[_pos] | (_data[_pos + 1] << 8)); _pos += 2; return v; }
    public short ReadInt16LE() => (short)ReadUInt16LE();

    public uint ReadUInt32LE()
    {
        Require(4);
        uint v = (uint)(_data[_pos] | (_data[_pos + 1] << 8) | (_data[_pos + 2] << 16) | (_data[_pos + 3] << 24));
        _pos += 4;
        return v;
    }

    public int ReadInt32LE() => unchecked((int)ReadUInt32LE());

    public ulong ReadUInt64LE()
    {
        Require(8);
        ulong lo = ReadUInt32LE();
        ulong hi = ReadUInt32LE();
        return lo | (hi << 32);
    }

    public long ReadInt64LE() => unchecked((long)ReadUInt64LE());

    // ---- big endian (UnityFS header) -------------------------------------

    public ushort ReadUInt16BE() { Require(2); ushort v = (ushort)((_data[_pos] << 8) | _data[_pos + 1]); _pos += 2; return v; }
    public short ReadInt16BE() => unchecked((short)ReadUInt16BE());

    public uint ReadUInt32BE()
    {
        Require(4);
        uint v = (uint)((_data[_pos] << 24) | (_data[_pos + 1] << 16) | (_data[_pos + 2] << 8) | _data[_pos + 3]);
        _pos += 4;
        return v;
    }

    public int ReadInt32BE() => unchecked((int)ReadUInt32BE());

    public long ReadInt64BE()
    {
        Require(8);
        ulong hi = ReadUInt32BE();
        ulong lo = ReadUInt32BE();
        return unchecked((long)((hi << 32) | lo));
    }

    // ---- endianness-parameterised helpers (SerializedFile metadata follows the header flag) ----

    public ushort ReadUInt16(bool bigEndian) => bigEndian ? ReadUInt16BE() : ReadUInt16LE();
    public short ReadInt16(bool bigEndian) => unchecked((short)ReadUInt16(bigEndian));
    public uint ReadUInt32(bool bigEndian) => bigEndian ? ReadUInt32BE() : ReadUInt32LE();
    public int ReadInt32(bool bigEndian) => unchecked((int)ReadUInt32(bigEndian));
    public long ReadInt64(bool bigEndian)
    {
        Require(8);
        if (bigEndian) return ReadInt64BE();
        return ReadInt64LE();
    }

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
