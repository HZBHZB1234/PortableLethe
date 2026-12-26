// XorShiftScanner.cs - 字节级 xorshift64(13,7,17) 指令模板扫描（移植自 universal/xorshift_scan.py）。
//
// 模板 = 一步 xorshift 的 MSVC 典型展开（寄存器无关），共 27 字节：
//     shl r64,0Dh ; xor r64,r64 ; mov r64,r64 ; shr r64,07h
//     ; xor r64,r64 ; mov r64,r64 ; shl r64,11h ; xor r64,r64
// 寄存器字段通配，mov/xor 的 89/8B、31/33 双编码均接受。
//
// 保真要点（必须与 Python re 语义一致）：
//   1) 通配字节 “.” 在 re 中默认不匹配换行 0x0A —— 因此通配 = 任意字节但 0x0A 除外；
//   2) re.finditer 返回**非重叠**匹配 —— 命中后前进整个模板长度 27，而非 1。
using System;
using System.Collections.Generic;

namespace PortableLethe.Shim.Metadata
{
    public static class XorShiftScanner
    {
        public const int TemplateLength = 27;

        /// <summary>按模板匹配 [data, data+offset) 处是否命中。</summary>
        private static bool Match(byte[] data, int p)
        {
            // 0: 48 ; 1: C1 ; 2: E0-E7 ; 3: 0D
            if (data[p] != 0x48) return false;
            if (data[p + 1] != 0xC1) return false;
            if ((data[p + 2] & 0xF8) != 0xE0) return false;
            if (data[p + 3] != 0x0D) return false;
            // 4: 48 ; 5: 31|33 ; 6: 通配
            if (data[p + 4] != 0x48) return false;
            if (data[p + 5] != 0x31 && data[p + 5] != 0x33) return false;
            if (data[p + 6] == 0x0A) return false;
            // 7: 48 ; 8: 89|8B ; 9: 通配
            if (data[p + 7] != 0x48) return false;
            if (data[p + 8] != 0x89 && data[p + 8] != 0x8B) return false;
            if (data[p + 9] == 0x0A) return false;
            // 10: 48 ; 11: C1 ; 12: E8-EF ; 13: 07
            if (data[p + 10] != 0x48) return false;
            if (data[p + 11] != 0xC1) return false;
            if ((data[p + 12] & 0xF8) != 0xE8) return false;
            if (data[p + 13] != 0x07) return false;
            // 14: 48 ; 15: 31|33 ; 16: 通配
            if (data[p + 14] != 0x48) return false;
            if (data[p + 15] != 0x31 && data[p + 15] != 0x33) return false;
            if (data[p + 16] == 0x0A) return false;
            // 17: 48 ; 18: 89|8B ; 19: 通配
            if (data[p + 17] != 0x48) return false;
            if (data[p + 18] != 0x89 && data[p + 18] != 0x8B) return false;
            if (data[p + 19] == 0x0A) return false;
            // 20: 48 ; 21: C1 ; 22: E0-E7 ; 23: 11
            if (data[p + 20] != 0x48) return false;
            if (data[p + 21] != 0xC1) return false;
            if ((data[p + 22] & 0xF8) != 0xE0) return false;
            if (data[p + 23] != 0x11) return false;
            // 24: 48 ; 25: 31|33 ; 26: 通配
            if (data[p + 24] != 0x48) return false;
            if (data[p + 25] != 0x31 && data[p + 25] != 0x33) return false;
            if (data[p + 26] == 0x0A) return false;
            return true;
        }

        /// <summary>扫描返回命中 VA 列表（升序）。</summary>
        public static List<ulong> Scan(byte[] textBytes, ulong baseVa)
        {
            var hits = new List<ulong>();
            if (textBytes == null) return hits;
            int n = textBytes.Length;
            int i = 0;
            while (i + TemplateLength <= n)
            {
                if (Match(textBytes, i))
                {
                    hits.Add(baseVa + (ulong)i);
                    i += TemplateLength;      // 非重叠
                }
                else
                {
                    i += 1;
                }
            }
            return hits;
        }

        /// <summary>在给定字节窗口内统计模板出现次数（非重叠，与 re.findall 一致）。</summary>
        public static int Count(byte[] window)
        {
            if (window == null) return 0;
            int n = window.Length, i = 0, c = 0;
            while (i + TemplateLength <= n)
            {
                if (Match(window, i)) { c++; i += TemplateLength; }
                else i += 1;
            }
            return c;
        }

        /// <summary>扫描 PE .text 段，返回命中 VA。</summary>
        public static List<ulong> ScanPe(PEImage image)
        {
            ulong baseVa;
            var raw = image.TextBytes(out baseVa);
            return Scan(raw, baseVa);
        }
    }
}
