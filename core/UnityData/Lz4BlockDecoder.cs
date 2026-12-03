namespace LimbusPrivate.UnityData;

/// <summary>
/// Minimal LZ4 *block* decoder (raw block format, no frame header), which is what Unity uses
/// inside UnityFS bundles for archive-flag compression values 2 (LZ4) and 3 (LZ4HC).
/// Implemented locally on purpose: the library has no native/third-party dependencies.
/// </summary>
internal static class Lz4BlockDecoder
{
    /// <summary>
    /// Decompress a raw LZ4 block into a buffer of exactly <paramref name="uncompressedSize"/> bytes.
    /// </summary>
    public static byte[] Decompress(byte[] src, int srcOffset, int srcLength, int uncompressedSize)
    {
        if (uncompressedSize < 0) throw new ArgumentOutOfRangeException(nameof(uncompressedSize));
        var dst = new byte[uncompressedSize];
        if (uncompressedSize == 0) return dst;

        int s = srcOffset;
        int sEnd = srcOffset + srcLength;
        int d = 0;
        int dEnd = uncompressedSize;

        while (s < sEnd)
        {
            int token = src[s++];
            int literalLength = token >> 4;
            if (literalLength == 15)
            {
                int extra;
                do
                {
                    if (s >= sEnd) throw new InvalidDataException("truncated LZ4 literal length");
                    extra = src[s++];
                    literalLength += extra;
                } while (extra == 255);
            }

            if (literalLength > 0)
            {
                if (s + literalLength > sEnd) throw new InvalidDataException("truncated LZ4 literals");
                if (d + literalLength > dEnd) throw new InvalidDataException("LZ4 literal overflow");
                Buffer.BlockCopy(src, s, dst, d, literalLength);
                s += literalLength;
                d += literalLength;
            }

            // The last sequence contains only literals; there is no match after it.
            if (s >= sEnd) break;

            if (s + 2 > sEnd) throw new InvalidDataException("truncated LZ4 match offset");
            int offset = src[s] | (src[s + 1] << 8);
            s += 2;
            if (offset == 0 || offset > d) throw new InvalidDataException("invalid LZ4 match offset");

            int matchLength = token & 0x0F;
            if (matchLength == 15)
            {
                int extra;
                do
                {
                    if (s >= sEnd) throw new InvalidDataException("truncated LZ4 match length");
                    extra = src[s++];
                    matchLength += extra;
                } while (extra == 255);
            }
            matchLength += 4;

            if (d + matchLength > dEnd) throw new InvalidDataException("LZ4 match overflow");

            int from = d - offset;
            // Byte-by-byte copy: source and destination ranges may overlap (run-length style).
            for (int i = 0; i < matchLength; i++) dst[d + i] = dst[from + i];
            d += matchLength;
        }

        if (d != dEnd) throw new InvalidDataException($"LZ4 produced {d} of {dEnd} bytes");
        return dst;
    }
}
