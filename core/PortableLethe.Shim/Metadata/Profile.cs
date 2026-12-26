// Profile.cs - 提取结果 profile（与 Python to_profile() 字段完全一致，可双向读写以便交叉验证）。
using System;
using System.Collections.Generic;
using System.Text;

namespace PortableLethe.Shim.Metadata
{
    public sealed class ProfileSection
    {
        public int SizeOff;
        public int OffsetOff;
        public int Adj;
        public string Seed;      // "0x…" 或 null
    }

    public sealed class Profile
    {
        public int? HeaderSize;
        public string HeaderSeed;    // "0x…"
        public string TableAddr;     // "0x…"
        public string TableHex;
        public string FileBase;      // "0x…"
        public string HeaderBase;
        public List<ProfileSection> Sections = new List<ProfileSection>();

        public JObj ToJson()
        {
            var o = new JObj();
            o.Add("header_size", HeaderSize.HasValue ? (object)HeaderSize.Value : null);
            o.Add("header_seed", HeaderSeed);
            o.Add("table_addr", TableAddr);
            o.Add("table_hex", TableHex);
            o.Add("file_base", FileBase);
            o.Add("header_base", HeaderBase);
            var arr = new List<object>();
            foreach (var s in Sections)
                arr.Add(new JObj().Add("size_off", s.SizeOff).Add("offset_off", s.OffsetOff)
                    .Add("adj", s.Adj).Add("seed", s.Seed));
            o.Add("sections", arr);
            return o;
        }

        public static Profile FromExtraction(Extraction ext)
        {
            var p = new Profile();
            p.HeaderSize = ext.HeaderSize;
            p.HeaderSeed = ext.HexOrNull(ext.HeaderSeed);
            p.TableAddr = ext.HexOrNull(ext.TableAddr);
            p.TableHex = ext.TableHex;
            p.FileBase = ext.HexOrNull(ext.FileBase);
            p.HeaderBase = ext.HeaderBase;
            foreach (var s in ext.Sections)
            {
                var ps = new ProfileSection();
                ps.SizeOff = s.SizeOff;
                ps.OffsetOff = s.OffsetOff;
                ps.Adj = s.Adj;
                ps.Seed = s.Seed.HasValue ? "0x" + s.Seed.Value.ToString("X") : null;
                p.Sections.Add(ps);
            }
            return p;
        }
    }

    public static class HexUtil
    {
        public static ulong ParseHex(string s)
        {
            if (string.IsNullOrEmpty(s)) throw new FormatException("empty hex string");
            string t = s.Trim();
            if (t.StartsWith("0x") || t.StartsWith("0X")) t = t.Substring(2);
            return ulong.Parse(t, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture);
        }

        public static ulong? TryParseHex(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            try { return ParseHex(s); } catch (Exception) { return null; }
        }

        public static string ToHex(ulong v) { return "0x" + v.ToString("X"); }

        public static string BytesToHex(byte[] b)
        {
            var sb = new StringBuilder(b.Length * 2);
            foreach (var x in b) sb.Append(x.ToString("x2"));
            return sb.ToString();
        }

        public static byte[] HexToBytes(string hex)
        {
            if (string.IsNullOrEmpty(hex)) return new byte[0];
            string t = hex.Trim();
            if (t.Length % 2 != 0) return new byte[0];
            var outp = new byte[t.Length / 2];
            for (int i = 0; i < outp.Length; i++) outp[i] = Convert.ToByte(t.Substring(i * 2, 2), 16);
            return outp;
        }
    }
}
