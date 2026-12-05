using System.Text;

namespace PortableLethe.UnityData;

/// <summary>
/// Reads the TextAsset (class id 49) payload without type trees. Unity serializes it as:
///   [align 4] int32 nameLength, name bytes (UTF-8), [align 4] int32 scriptLength, payload bytes
/// Both integers use the SerializedFile object endianness.
/// </summary>
internal static class TextAssetReader
{
    public const int ClassId = 49;

    public static bool TryRead(SerializedFile file, SerializedObjectEntry obj, out string name, out byte[] payload, out string error)
    {
        name = "";
        payload = Array.Empty<byte>();
        error = "";

        if (obj.ByteStart < 0 || obj.ByteSize == 0 || obj.ByteStart + obj.ByteSize > file.Data.Length)
        {
            error = $"object range {obj.ByteStart}+{obj.ByteSize} outside SerializedFile ({file.Data.Length} bytes)";
            return false;
        }

        try
        {
            var cur = new ByteCursor(file.Data, checked((int)obj.ByteStart), checked((int)obj.ByteSize));
            bool bigEndian = file.ObjectDataBigEndian;

            cur.Align(4);
            int nameLength = ReadInt32(cur, bigEndian);
            if (nameLength < 0 || nameLength > cur.Remaining)
            {
                error = $"invalid TextAsset name length {nameLength}";
                return false;
            }

            if (nameLength > 0)
            {
                name = Encoding.UTF8.GetString(cur.ReadBytes(nameLength));
                cur.Align(4);
            }

            int scriptLength = ReadInt32(cur, bigEndian);
            if (scriptLength < 0 || scriptLength > cur.Remaining)
            {
                error = $"invalid TextAsset script length {scriptLength}";
                return false;
            }

            payload = cur.ReadBytes(scriptLength);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static int ReadInt32(ByteCursor cur, bool bigEndian)
        => bigEndian ? cur.ReadInt32BE() : cur.ReadInt32LE();
}
