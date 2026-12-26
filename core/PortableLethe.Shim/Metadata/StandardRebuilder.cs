// StandardRebuilder.cs - 标准 metadata 重建 + 六道自验证门（移植自 universal/rebuild_validate.py）。
using System;
using System.Collections.Generic;

namespace PortableLethe.Shim.Metadata
{
    public static class StandardRebuilder
    {
        public const uint MetadataSanity = 0xFAB11BAF;

        /// <summary>按标准 v39 布局重建（受保护节用其 seed 解密）。</summary>
        public static byte[] RebuildStandard(byte[] metadata, Solution solution, string tableHex, int version = 39)
        {
            VersionInfo vt = VersionTable.Get(version);
            string[] names = vt.Names;

            var entries = new Dictionary<int, Entry>();
            foreach (var e in solution.Entries) entries[e.Index] = e;
            byte[] table = string.IsNullOrEmpty(tableHex) ? null : HexUtil.HexToBytes(tableHex);

            int headerSize = 8 + 31 * 12;
            var header = new byte[headerSize];
            Buffer.BlockCopy(BitConverter.GetBytes(MetadataSanity), 0, header, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes((uint)version), 0, header, 4, 4);

            var body = new List<byte>(metadata.Length + 1024);
            long outputOffset = headerSize;

            for (int index = 0; index < names.Length; index++)
            {
                string name = names[index];
                SectionMap mapped;
                if (!solution.Sections.TryGet(name, out mapped) || mapped == null)
                    throw new ArgumentException(string.Format("solution 缺失节 {0}", name));
                Entry entry = entries[mapped.CustomEntryIndex];
                int size = entry.Size;
                int sectionOffset = size != 0 ? (int)outputOffset : 0;
                Buffer.BlockCopy(BitConverter.GetBytes(sectionOffset), 0, header, 8 + index * 12, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(size), 0, header, 8 + index * 12 + 4, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(entry.Count), 0, header, 8 + index * 12 + 8, 4);

                if (size != 0)
                {
                    long physical = (long)entry.Offset + mapped.PhysicalOffsetAdjustment;
                    if (physical < 0 || physical + size > metadata.Length)
                        throw new ArgumentException(string.Format("节 {0} 物理范围越界", name));
                    var data = new byte[size];
                    Buffer.BlockCopy(metadata, (int)physical, data, 0, size);
                    ProtectedInfo pi;
                    if (solution.Protected.TryGet(name, out pi) && pi != null && !string.IsNullOrEmpty(pi.Seed))
                    {
                        if (table == null) throw new ArgumentException("受保护节需要替换表（table_hex）");
                        data = LayoutEngine.DecryptBytes(data, HexUtil.ParseHex(pi.Seed), table);
                    }
                    body.AddRange(data);
                    outputOffset += size;
                }
            }

            var outp = new byte[headerSize + body.Count];
            Buffer.BlockCopy(header, 0, outp, 0, headerSize);
            body.CopyTo(outp, headerSize);
            return outp;
        }

        /// <summary>六道自验证门。返回 gates 列表。</summary>
        public static List<object> ValidateStandard(byte[] std, Solution solution, byte[] metadata,
            string tableHex, int version = 39)
        {
            VersionInfo vt = VersionTable.Get(version);
            string[] names = vt.Names;
            Dictionary<string, int?> rec = vt.Rec;
            var gates = new List<object>();

            uint sanity = BitConverter.ToUInt32(std, 0);
            uint ver = BitConverter.ToUInt32(std, 4);
            gates.Add(new JObj().Add("name", "sanity/version")
                .Add("passed", sanity == MetadataSanity && ver == (uint)version)
                .Add("evidence", string.Format("sanity=0x{0:x} version={1}（期望 0x{2:x}/{3}）",
                    sanity, ver, MetadataSanity, version)));

            // 2) 三元组布局一致性
            var headerSlice = new byte[31 * 12];
            Buffer.BlockCopy(std, 8, headerSlice, 0, headerSlice.Length);
            var entries = LayoutEngine.ParseTriplets(headerSlice, new[] { "offset", "size", "count" });
            bool layoutOk = true;
            long expect = 8 + 31 * 12;
            for (int i = 0; i < names.Length; i++)
            {
                Entry e = entries[i];
                if (e.Size == 0)
                {
                    if (e.Offset != 0) layoutOk = false;
                    continue;
                }
                if (e.Offset != expect) layoutOk = false;
                expect = (long)e.Offset + e.Size;
            }
            gates.Add(new JObj().Add("name", "31 节无缝拼接布局").Add("passed", layoutOk)
                .Add("evidence", string.Format("end={0} 总大小={1}", expect, std.Length)));

            // 3) stringLiteral dataIndex 单调 + 界内
            var byName = new Dictionary<string, Entry>();
            for (int i = 0; i < names.Length; i++) byName[names[i]] = entries[i];
            Entry slEnt = byName["stringLiteral"];
            Entry sldEnt = byName["stringLiteralData"];
            bool monoOk = true, inRange = true;
            if (slEnt.Size > 0)
            {
                int cnt = slEnt.Size / 4;
                int mono = 0;
                uint prev = BitConverter.ToUInt32(std, slEnt.Offset);
                uint max = prev;
                for (int i = 1; i < cnt; i++)
                {
                    uint cur = BitConverter.ToUInt32(std, slEnt.Offset + i * 4);
                    if (prev <= cur) mono++;
                    if (cur > max) max = cur;
                    prev = cur;
                }
                monoOk = mono >= (long)(cnt - 1) * 0.99;
                inRange = max <= (uint)sldEnt.Size;
            }
            gates.Add(new JObj().Add("name", "stringLiteral dataIndex 单调/界内")
                .Add("passed", monoOk && inRange)
                .Add("evidence", string.Format("count={0} max<={1} mono={2} in_range={3}",
                    slEnt.Count, sldEnt.Size, PyBool(monoOk), PyBool(inRange))));

            // 4) 固定 rec 节一致性
            var recBad = new List<string>();
            for (int i = 0; i < names.Length; i++)
            {
                int? r = rec[names[i]];
                Entry e = entries[i];
                if (r == null || r.Value == 0) continue;
                if (e.Count > 0 && e.Size != e.Count * r.Value)
                    recBad.Add(string.Format("{0}(size={1} count={2} rec={3})", names[i], e.Size, e.Count, r.Value));
            }
            gates.Add(new JObj().Add("name", "固定 rec 节一致性").Add("passed", recBad.Count == 0)
                .Add("evidence", recBad.Count == 0 ? "全一致" : string.Join("; ", recBad)));

            // 5) 受保护节解密结构门（需源 metadata）
            if (metadata != null && solution.Protected.Count > 0 && !string.IsNullOrEmpty(tableHex))
            {
                byte[] table = HexUtil.HexToBytes(tableHex);
                bool protOk = table.Length == 256;
                var protEv = new List<string>();
                var byIdx = new Dictionary<int, Entry>();
                foreach (var e in solution.Entries) byIdx[e.Index] = e;
                foreach (var kv in solution.Protected.Items)
                {
                    if (kv.Key.StartsWith("__")) continue;
                    Entry entry;
                    if (!byIdx.TryGetValue(kv.Value.EntryIndex, out entry)) { protOk = false; continue; }
                    long physical = (long)entry.Offset + kv.Value.Adj;
                    if (physical < 0 || physical + entry.Size > metadata.Length) { protOk = false; continue; }
                    var raw = new byte[entry.Size];
                    Buffer.BlockCopy(metadata, (int)physical, raw, 0, entry.Size);
                    SectionKindEvidence ev;
                    string kind = StructuralVerifier.ClassifySection(
                        LayoutEngine.DecryptBytes(raw, HexUtil.ParseHex(kv.Value.Seed), table), out ev);
                    protEv.Add(string.Format("{0}={1}", kv.Key, kind));
                    if (kind != "text" && kind != "index" && kind != "binary") protOk = false;
                }
                gates.Add(new JObj().Add("name", "受保护节解密结构门").Add("passed", protOk)
                    .Add("evidence", string.Join(", ", protEv)));
            }

            // 5b) attributeDataRange 内容门
            Entry arEnt, adEnt;
            byName.TryGetValue("attributeDataRange", out arEnt);
            byName.TryGetValue("attributeData", out adEnt);
            bool rangeOk = true;
            string rangeEv = "节缺失/尺寸异常或记录数过少（<1024，非真实游戏规模）";
            long nsamp = arEnt != null ? arEnt.Size / 8 : 0;
            if (arEnt != null && adEnt != null && nsamp >= 1024 && arEnt.Size % 8 == 0 && adEnt.Size > 0)
            {
                nsamp = Math.Min(nsamp, 20000);
                long tokOk = 0, mono = 0;
                uint prevOff = 0;
                for (long i = 0; i < nsamp; i++)
                {
                    uint t = BitConverter.ToUInt32(std, (int)(arEnt.Offset + i * 8));
                    uint o = BitConverter.ToUInt32(std, (int)(arEnt.Offset + i * 8 + 4));
                    if (SectionSolver.RangeTokenHighSet.Contains((int)(t >> 24))) tokOk++;
                    if (i > 0 && prevOff <= o) mono++;
                    prevOff = o;
                }
                // Python: unpack_from("<I", std, ar_ent.offset + ar_ent.size - 4) —— 该节最后 4 字节
                uint lastStart = BitConverter.ToUInt32(std, (int)(arEnt.Offset + arEnt.Size - 4));
                double ratio = adEnt.Size != 0 ? (double)lastStart / adEnt.Size : 0.0;
                rangeEv = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "tok={0}/{1} mono={2}/{3} lastStart={4}/{5}({6:0.000})",
                    tokOk, nsamp, mono, nsamp - 1, lastStart, adEnt.Size, ratio);
                rangeOk = tokOk * 100 >= nsamp * 90 && mono >= (nsamp - 1) * 98 / 100 && ratio >= 0.85 && ratio <= 1.05;
            }
            gates.Add(new JObj().Add("name", "attributeDataRange 内容门（token/start 单调数组）")
                .Add("passed", rangeOk).Add("evidence", rangeEv));

            return gates;
        }

        public static string PyBool(bool b) { return b ? "True" : "False"; }
    }
}
