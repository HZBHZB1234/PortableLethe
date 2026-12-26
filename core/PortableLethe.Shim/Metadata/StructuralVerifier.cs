// StructuralVerifier.cs - 解密参数验证（移植自 universal/verify_structural.py，无参考结构门）。
using System;
using System.Collections.Generic;

namespace PortableLethe.Shim.Metadata
{
    public sealed class SectionKindEvidence
    {
        public double Printable;
        public double Monotonic;
    }

    public static class StructuralVerifier
    {
        public const string VerdictPass = "PASS";
        public const string VerdictPassWithReview = "PASS_WITH_REVIEW";
        public const string VerdictFail = "FAIL";

        /// <summary>结构分类：text / index / binary。</summary>
        public static string ClassifySection(byte[] data, out SectionKindEvidence evidence)
        {
            evidence = new SectionKindEvidence();
            int n = data.Length;
            int printableCount = 0;
            for (int i = 0; i < n; i++)
            {
                byte b = data[i];
                if ((b >= 0x20 && b <= 0x7E) || b == 0x09 || b == 0x0A || b == 0x0D) printableCount++;
            }
            double printable = (double)printableCount / Math.Max(n, 1);

            double monotonic = 0.0;
            if (n >= 8 && n % 4 == 0)
            {
                int cnt = n / 4;
                int nonDecreasing = 0;
                uint prev = BitConverter.ToUInt32(data, 0);
                for (int i = 1; i < cnt; i++)
                {
                    uint cur = BitConverter.ToUInt32(data, i * 4);
                    if (prev <= cur) nonDecreasing++;
                    prev = cur;
                }
                monotonic = (double)nonDecreasing / Math.Max(cnt - 1, 1);
            }

            evidence.Printable = Math.Round(printable, 3, MidpointRounding.ToEven);
            evidence.Monotonic = Math.Round(monotonic, 3, MidpointRounding.ToEven);

            if (printable >= 0.6) return "text";
            if (monotonic >= 0.99 && n % 4 == 0) return "index";
            return "binary";
        }

        /// <summary>返回 {verdict, gates, layout, sections}（插入顺序与 Python 一致）。</summary>
        public static JObj Verify(byte[] metadata, Profile profile)
        {
            var gates = new List<object>();
            var result = new JObj();
            result.Add("verdict", VerdictPass);
            result.Add("gates", gates);

            var missing = new List<string>();
            if (profile.HeaderSize == null) missing.Add("header_size");
            if (string.IsNullOrEmpty(profile.HeaderSeed)) missing.Add("header_seed");
            if (string.IsNullOrEmpty(profile.TableHex)) missing.Add("table_hex");
            if (profile.Sections == null || profile.Sections.Count == 0) missing.Add("sections");

            gates.Add(new JObj().Add("name", "profile 完整性").Add("passed", missing.Count == 0)
                .Add("evidence", string.Format("missing={0}", missing.Count == 0 ? "无" : PyList(missing))));
            if (missing.Count > 0)
            {
                result.Set("verdict", VerdictFail);
                return result;
            }

            int headerSize = profile.HeaderSize.Value;
            ulong headerSeed = HexUtil.ParseHex(profile.HeaderSeed);
            byte[] table = HexUtil.HexToBytes(profile.TableHex);
            if (table.Length != 256)
            {
                gates.Add(new JObj().Add("name", "替换表长度").Add("passed", false)
                    .Add("evidence", string.Format("len={0} != 256", table.Length)));
                result.Set("verdict", VerdictFail);
                return result;
            }

            int headLen = Math.Min(headerSize, metadata.Length);
            var headSlice = new byte[headLen];
            Buffer.BlockCopy(metadata, 0, headSlice, 0, headLen);
            byte[] header = LayoutEngine.DecryptBytes(headSlice, headerSeed, table);

            string bestLayout;
            List<Entry> entries;
            Dictionary<string, double> scores;
            LayoutEngine.DetectLayout(header, metadata.Length, out bestLayout, out entries, out scores);

            var layoutObj = new JObj();
            layoutObj.Add("best", bestLayout);
            var scoresObj = new JObj();
            foreach (var kv in scores) scoresObj.Add(kv.Key, kv.Value);
            layoutObj.Add("scores", scoresObj);
            layoutObj.Add("entries", EntriesToJson(entries));
            result.Add("layout", layoutObj);

            double bestScore = scores[bestLayout];
            gates.Add(new JObj().Add("name", "header 解密 + 布局判定")
                .Add("passed", bestScore >= 0.7)
                .Add("evidence", string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "best={0} score={1:0.000} entries={2}", bestLayout, bestScore, entries.Count)));

            var sectionResults = new List<object>();
            int textOrIndex = 0;
            foreach (var sec in profile.Sections)
            {
                int idx = sectionResults.Count;
                int? size = null;
                int? logical = null;
                int? physical = null;
                bool inRange = sec.SizeOff >= 0 && sec.SizeOff + 4 <= header.Length &&
                               sec.OffsetOff >= 0 && sec.OffsetOff + 4 <= header.Length;
                if (inRange)
                {
                    size = BitConverter.ToInt32(header, sec.SizeOff);
                    logical = BitConverter.ToInt32(header, sec.OffsetOff);
                    physical = logical.Value + sec.Adj;
                }

                var res = new JObj();
                res.Add("index", idx);
                res.Add("size_off", sec.SizeOff);
                res.Add("offset_off", sec.OffsetOff);
                res.Add("adj", sec.Adj);
                res.Add("seed", sec.Seed);
                res.Add("header_size", size.HasValue ? (object)size.Value : null);
                res.Add("logical_offset", logical.HasValue ? (object)logical.Value : null);
                res.Add("physical_offset", physical.HasValue ? (object)physical.Value : null);

                if (size == null || physical == null || size.Value < 0 || physical.Value < 0 ||
                    (long)physical.Value + size.Value > metadata.Length)
                {
                    res.Add("error", "header 条目缺失或物理范围越界");
                    res.Add("pass", false);
                    sectionResults.Add(res);
                    continue;
                }

                var raw = new byte[size.Value];
                Buffer.BlockCopy(metadata, physical.Value, raw, 0, size.Value);
                byte[] data = raw;
                ulong? seed = HexUtil.TryParseHex(sec.Seed);
                if (!string.IsNullOrEmpty(sec.Seed))
                {
                    if (seed == null)
                    {
                        res.Add("error", "seed 解析失败");
                        res.Add("pass", false);
                        sectionResults.Add(res);
                        continue;
                    }
                    data = LayoutEngine.DecryptBytes(raw, seed.Value, table);
                }

                SectionKindEvidence ev;
                string kind = ClassifySection(data, out ev);
                res.Add("kind", kind);
                res.Add("evidence", new JObj().Add("printable", ev.Printable).Add("monotonic", ev.Monotonic));
                if (kind == "text" || kind == "index") textOrIndex++;
                res.Add("pass", kind == "text" || kind == "index" || kind == "binary");
                sectionResults.Add(res);
            }

            int passedSections = 0;
            foreach (JObj r in sectionResults)
                if (r.Get("pass") is bool pb && pb) passedSections++;

            gates.Add(new JObj().Add("name", "节段范围与解密")
                .Add("passed", passedSections == sectionResults.Count && sectionResults.Count > 0)
                .Add("evidence", string.Format("{0}/{1} 通过", passedSections, sectionResults.Count)));
            gates.Add(new JObj().Add("name", "结构门（text/index 节段存在）")
                .Add("passed", textOrIndex >= 1)
                .Add("evidence", string.Format("text/index sections={0}", textOrIndex)));
            result.Add("sections", sectionResults);

            bool allPassed = true;
            foreach (JObj g in gates)
                if (g.Get("passed") is bool gp && !gp) allPassed = false;
            if (!allPassed) result.Set("verdict", VerdictFail);
            return result;
        }

        public static List<object> EntriesToJson(List<Entry> entries)
        {
            var list = new List<object>();
            foreach (var e in entries)
                list.Add(new JObj().Add("index", e.Index).Add("header_offset", e.HeaderOffset)
                    .Add("size", e.Size).Add("count", e.Count).Add("offset", e.Offset));
            return list;
        }

        /// <summary>复现 Python 列表 repr（仅用于 evidence 文本）。</summary>
        private static string PyList(List<string> items)
        {
            var sb = new System.Text.StringBuilder("[");
            for (int i = 0; i < items.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append('\'').Append(items[i]).Append('\'');
            }
            return sb.Append(']').ToString();
        }
    }
}
