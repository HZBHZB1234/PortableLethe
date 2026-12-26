// LayoutEngine.cs - header 三元组布局自动判定 + xorshift64 解密（移植自 universal/layouts.py）。
//
// v39 系列跨版本字段序会漂移（实测：08-06 offset_size_count、08-13 count_offset_size、
// 09-03 size_count_offset、09-10 offset_size_count），因此对 offset/size/count 全排列打分取最优。
using System;
using System.Collections.Generic;

namespace PortableLethe.Shim.Metadata
{
    /// <summary>header 中的一个 12 字节三元组条目（size 可变：attributeDataRange 重锚会顺延它）。</summary>
    public sealed class Entry
    {
        public int Index;
        public int HeaderOffset;
        public int Size;
        public int Count;
        public int Offset;
    }

    public static class LayoutEngine
    {
        public const ulong Uint64Mask = ulong.MaxValue;

        /// <summary>6 种全排列，顺序必须与 Python itertools.permutations(["offset","size","count"]) 一致
        /// （max() 取首个最大值，顺序影响平局结果）。</summary>
        public static readonly string[] LayoutNames =
        {
            "offset_size_count",
            "offset_count_size",
            "size_offset_count",
            "size_count_offset",
            "count_offset_size",
            "count_size_offset"
        };

        public static readonly Dictionary<string, string[]> Layouts = BuildLayouts();

        private static Dictionary<string, string[]> BuildLayouts()
        {
            var d = new Dictionary<string, string[]>();
            foreach (var name in LayoutNames)
                d[name] = name.Split('_');
            return d;
        }

        public static ulong NextXorShift64(ulong state)
        {
            state ^= (state << 13) & Uint64Mask;
            state ^= state >> 7;
            state ^= (state << 17) & Uint64Mask;
            return state & Uint64Mask;
        }

        /// <summary>xorshift64(13,7,17) + 256 字节表逐字节 XOR。</summary>
        public static byte[] DecryptBytes(byte[] data, ulong seed, byte[] table)
        {
            var output = new byte[data.Length];
            ulong state = seed;
            for (int index = 0; index < output.Length; index++)
            {
                state = NextXorShift64(state);
                int tableIndex = (int)((state ^ (state >> 8) ^ (state >> 16) ^ (state >> 24)) & 0xFF);
                output[index] = (byte)(data[index] ^ table[tableIndex]);
            }
            return output;
        }

        /// <summary>按布局解析全部 12 字节三元组（字段为**有符号** int32）。</summary>
        public static List<Entry> ParseTriplets(byte[] header, string[] layout)
        {
            var entries = new List<Entry>();
            int count = header.Length - (header.Length % 12);
            int index = 0;
            for (int offset = 0; offset < count; offset += 12, index++)
            {
                int a = BitConverter.ToInt32(header, offset);
                int b = BitConverter.ToInt32(header, offset + 4);
                int c = BitConverter.ToInt32(header, offset + 8);
                var fields = new Dictionary<string, int>(3);
                fields[layout[0]] = a;
                fields[layout[1]] = b;
                fields[layout[2]] = c;
                var e = new Entry();
                e.Index = index;
                e.HeaderOffset = offset;
                e.Size = fields["size"];
                e.Count = fields["count"];
                e.Offset = fields["offset"];
                entries.Add(e);
            }
            return entries;
        }

        /// <summary>三元组合理性打分：offset 在文件内、size 非负、end 在文件内、count 整除关系。</summary>
        public static double ScoreLayout(List<Entry> entries, long fileSize)
        {
            if (entries == null || entries.Count == 0) return 0.0;
            double score = 0.0;
            foreach (var e in entries)
            {
                double ok = 0.0;
                if (e.Offset >= 0 && e.Size >= 0)
                {
                    ok += 0.35;
                    long end = (long)e.Offset + e.Size;
                    if (end <= fileSize) ok += 0.3;
                    else ok += 0.1;
                }
                if (e.Count > 0 && e.Size % e.Count == 0) ok += 0.35;
                else if (e.Size == 0) ok += 0.35;
                score += ok;
            }
            return score / entries.Count;
        }

        /// <summary>返回 (bestName, entries, scores)。平局取 LayoutNames 顺序中首个最大值。</summary>
        public static void DetectLayout(byte[] header, long fileSize,
            out string bestName, out List<Entry> bestEntries, out Dictionary<string, double> scores)
        {
            scores = new Dictionary<string, double>();
            foreach (var name in LayoutNames)
                scores[name] = ScoreLayout(ParseTriplets(header, Layouts[name]), fileSize);

            bestName = LayoutNames[0];
            double best = scores[bestName];
            foreach (var name in LayoutNames)
            {
                if (scores[name] > best) { best = scores[name]; bestName = name; }
            }
            bestEntries = ParseTriplets(header, Layouts[bestName]);
        }
    }
}
