// SectionSolver.cs - 无参考标准文件的 31 节映射求解（移植自 universal/solve_versioned.py）。
//
// 模型：31 个标准节在物理空间按规范序首尾相连；每节物理位置 = entry.logical + adj，|adj| <= MAX_ADJ。
// 7 个受保护节（extractor 给出的 entry+adj+seed）作锚点，锚点间隙内按规范序平铺（padding <= 8），
// 用内容签名（3 列单调率 / 可打印率 / 对齐死空间）择优；跨间隙回溯。
// 另外对 attributeData/attributeDataRange 做内容强签名重锚（09-10 版真实触发 Δ=-860）。
using System;
using System.Collections.Generic;

namespace PortableLethe.Shim.Metadata
{
    public sealed class SolveError : Exception
    {
        public SolveError(string message) : base(message) { }
    }

    public sealed class SectionMap
    {
        public int CustomEntryIndex;
        public long PhysicalOffsetAdjustment;
    }

    public sealed class ProtectedInfo
    {
        public int EntryIndex;
        public long Adj;
        public string Seed;
    }

    public sealed class Evidence
    {
        public long Physical;
        public bool Protected;
        public bool ZeroSize;
    }

    /// <summary>保序字典（复现 Python dict 的插入顺序，便于 JSON 对拍）。</summary>
    public sealed class OrderedDict<V>
    {
        private readonly List<string> _order = new List<string>();
        private readonly Dictionary<string, V> _map = new Dictionary<string, V>();

        public void Set(string key, V value)
        {
            if (!_map.ContainsKey(key)) _order.Add(key);
            _map[key] = value;
        }

        public V this[string key]
        {
            get { V v; return _map.TryGetValue(key, out v) ? v : default(V); }
            set { Set(key, value); }
        }

        public bool TryGet(string key, out V value) { return _map.TryGetValue(key, out value); }
        public bool ContainsKey(string key) { return _map.ContainsKey(key); }
        public int Count { get { return _order.Count; } }
        public IReadOnlyList<string> Keys { get { return _order; } }
        public IEnumerable<KeyValuePair<string, V>> Items
        {
            get { foreach (var k in _order) yield return new KeyValuePair<string, V>(k, _map[k]); }
        }
    }

    public sealed class Solution
    {
        public OrderedDict<SectionMap> Sections = new OrderedDict<SectionMap>();
        public OrderedDict<ProtectedInfo> Protected = new OrderedDict<ProtectedInfo>();
        public OrderedDict<Evidence> EvidenceMap = new OrderedDict<Evidence>();
        public string Layout;
        public List<Entry> Entries;
        public List<int> AnchorSlots = new List<int>();
        public List<string> Review = new List<string>();
    }

    internal sealed class DirectRead
    {
        public int SizeOff;
        public int OffsetOff;
        public int Logical;
        public int Size;
        public int Adj;
        public long Phys;
        public string Seed;
        public int EntryIndex;
    }

    public static class SectionSolver
    {
        public const int MaxAdj = 0x8000;
        public const int PadMax = 8;
        public const int ScoreMonoSize = 1 << 20;      // 单调列评分的大小上限
        public const int ScoreTextSize = 4 << 20;
        public const double ScoreMonoMin = 0.95;

        // attributeDataRange token 高字节集合（TypeDef/Field/Method/Param/Event/Property/...）
        public static readonly HashSet<int> RangeTokenHighSet = new HashSet<int> { 0x02, 0x04, 0x06, 0x08, 0x14, 0x17, 0x20 };
        private static readonly HashSet<int> RangeTokenHigh = RangeTokenHighSet;

        private static bool RangeTokenOk(uint tok) { return RangeTokenHigh.Contains((int)(tok >> 24)); }

        // ---------------------------------------------------------------- 内容重锚

        /// <summary>在 [lo, EOF) 中定位真实 attributeDataRange 数组（4 字节步进扫描）。</summary>
        public static long[] ScanAttributeDataRange(byte[] metadata, long lo, int count, int adSize)
        {
            double bestScore = 0.0;
            long bestPos = -1, bestMx = 0;
            bool hasBest = false;
            long i = lo;
            long end = metadata.Length;
            while (i + 8 <= end)
            {
                uint tok = BitConverter.ToUInt32(metadata, (int)i);
                uint start = BitConverter.ToUInt32(metadata, (int)i + 4);
                if (start > 8 || !RangeTokenOk(tok)) { i += 4; continue; }

                uint prev = start;
                int ok = 0;
                uint mx = start;
                int run = 0;
                while (run < count + 8)
                {
                    long p = i + (long)run * 8;
                    if (p + 8 > end) break;
                    uint t2 = BitConverter.ToUInt32(metadata, (int)p);
                    uint s2 = BitConverter.ToUInt32(metadata, (int)p + 4);
                    if (s2 < prev) break;
                    prev = s2;
                    if (s2 > mx) mx = s2;
                    if (RangeTokenOk(t2)) ok++;
                    run++;
                }
                if (run < count - 2 || (long)ok * 100 < (long)(count - 2) * 97 || mx < adSize * 0.8)
                {
                    i += 4;
                    continue;
                }
                double score = -Math.Abs(run - count)
                               - Math.Abs((double)mx - adSize) / Math.Max(1, adSize) * 40.0
                               - start;
                if (!hasBest || score > bestScore)
                {
                    hasBest = true;
                    bestScore = score;
                    bestPos = i;
                    bestMx = mx;
                    i += (long)run * 8;
                    continue;
                }
                i += 4;
            }
            return hasBest ? new[] { bestPos, bestMx } : null;
        }

        /// <summary>按 attributeDataRange 内容强签名重锚两节边界（旧版本 Δ=0 → 恒等）。</summary>
        public static List<string> ReanchorCustomAttributes(byte[] metadata, Solution solution,
            Dictionary<int, Entry> byIndex, string[] names, int version)
        {
            var notes = new List<string>();
            if (version < 29) return notes;
            if (!solution.Sections.TryGet("attributeData", out SectionMap secAd)) return notes;
            if (!solution.Sections.TryGet("attributeDataRange", out SectionMap secAr)) return notes;

            Entry entryAd = byIndex[secAd.CustomEntryIndex];
            Entry entryAr = byIndex[secAr.CustomEntryIndex];
            Evidence evAd, evAr;
            solution.EvidenceMap.TryGet("attributeData", out evAd);
            solution.EvidenceMap.TryGet("attributeDataRange", out evAr);

            long adPhys = evAd != null ? evAd.Physical : entryAd.Offset + secAd.PhysicalOffsetAdjustment;
            long arPhys = evAr != null ? evAr.Physical : entryAr.Offset + secAr.PhysicalOffsetAdjustment;
            int count = entryAr.Count;

            if (count < 1024 || entryAd.Size <= 0 || arPhys <= adPhys) return notes;

            long[] found = ScanAttributeDataRange(metadata, adPhys, count, entryAd.Size);
            if (found == null)
            {
                notes.Add("attributeDataRange 内容扫描未命中强签名：两节边界不可硬校验，请人工复核（requires_review）");
                return notes;
            }
            long pos = found[0], mx = found[1];
            long delta = pos - arPhys;
            if (delta == 0) return notes;
            if (Math.Abs(delta) > MaxAdj)
            {
                notes.Add(string.Format("attributeDataRange 重锚偏差 Δ={0:+#;-#;0} 超 MAX_ADJ，拒绝自修（requires_review）", delta));
                return notes;
            }
            long oldSize = entryAd.Size;
            entryAd.Size += (int)delta;                       // attributeData 顺延到真实数组起点
            secAr.PhysicalOffsetAdjustment += delta;
            if (evAr != null) evAr.Physical = pos;

            int idxRange = Array.IndexOf(names, "attributeDataRange");
            for (int k = idxRange + 1; k < names.Length; k++)
            {
                SectionMap sec; Evidence ev;
                if (!solution.Sections.TryGet(names[k], out sec) || sec == null) continue;
                if (solution.EvidenceMap.TryGet(names[k], out ev) && ev != null) ev.Physical += delta;
                sec.PhysicalOffsetAdjustment += delta;
            }
            notes.Add(string.Format(
                "attributeData/attributeDataRange 内容重锚：range 物理 0x{0:X}→0x{1:X}（Δ={2:+#;-#;0}）；attributeData size {3}→{4}（数组 maxStart={5}）",
                arPhys, pos, delta, oldSize, entryAd.Size, mx));
            return notes;
        }

        // ---------------------------------------------------------------- 预读与评分

        private static List<DirectRead> DirectReads(byte[] header, Profile profile)
        {
            var outp = new List<DirectRead>();
            foreach (var sec in profile.Sections)
            {
                if (sec.SizeOff < 0 || sec.SizeOff + 4 > header.Length ||
                    sec.OffsetOff < 0 || sec.OffsetOff + 4 > header.Length)
                    throw new SolveError("profile sections 缺少 size_off/offset_off");
                var d = new DirectRead();
                d.SizeOff = sec.SizeOff;
                d.OffsetOff = sec.OffsetOff;
                d.Size = BitConverter.ToInt32(header, sec.SizeOff);
                d.Logical = BitConverter.ToInt32(header, sec.OffsetOff);
                d.Adj = sec.Adj;
                d.Phys = (long)d.Logical + sec.Adj;
                d.Seed = sec.Seed;
                d.EntryIndex = sec.SizeOff / 12;
                outp.Add(d);
            }
            return outp;
        }

        private static int? RecOf(Entry e)
        {
            if (e.Count > 0 && e.Size > 0 && e.Size % e.Count == 0) return e.Size / e.Count;
            return null;
        }

        /// <summary>Python 侧 dict 允许 None 作键；C# 字典不允许 null 键，故用哨兵值等价代替。</summary>
        private const int NoRec = int.MinValue;

        private static int RecKey(int? rec) { return rec.HasValue ? rec.Value : NoRec; }

        /// <summary>按槽位期望 rec 选择候选条目。</summary>
        /// <remarks>
        /// rec==null（字节流：stringLiteralData / string / attributeData）槽位取
        /// poolByRec[NoRec] 与 byteBlobs 的并集。byteBlobs 是 "Size==Count 且被 RecOf
        /// 误判为整数 rec" 的字节 blob——修复 2026-10-29 版 attributeData
        /// (Size==Count==2234324) 被 RecOf 判为 rec=1、导致 rec=None 槽位永远选不到它、
        /// 尾段无候选而整链无解的缺陷（旧版 Size!=Count 未暴露）。整数 rec 槽位不受影响。
        /// </remarks>
        private static List<Entry> SlotCandidates(int? erTarget,
            Dictionary<int, List<Entry>> poolByRec, List<Entry> byteBlobs)
        {
            List<Entry> baseList;
            if (!poolByRec.TryGetValue(RecKey(erTarget), out baseList) || baseList == null)
                baseList = new List<Entry>();
            if (erTarget == null && byteBlobs != null && byteBlobs.Count > 0)
            {
                var merged = new List<Entry>(baseList);
                merged.AddRange(byteBlobs);
                return merged;
            }
            return baseList;
        }

        internal sealed class Scorer
        {
            private readonly byte[] _metadata;
            private readonly Dictionary<int, Entry> _byIndex;
            private readonly Dictionary<long, double> _cache = new Dictionary<long, double>();

            public Scorer(byte[] metadata, Dictionary<int, Entry> byIndex)
            {
                _metadata = metadata;
                _byIndex = byIndex;
            }

            public bool Strong(Entry e)
            {
                int sz = e.Size;
                return sz >= 12 && sz <= ScoreMonoSize && sz % 4 == 0;
            }

            public double Score(int entryIndex, long phys)
            {
                long key = ((long)entryIndex << 40) ^ (phys & 0xFFFFFFFFFFL);
                double v;
                if (!_cache.TryGetValue(key, out v))
                {
                    v = Compute(entryIndex, phys);
                    _cache[key] = v;
                }
                return v;
            }

            /// <summary>对齐/死空间签名：4 对齐 + 节起始 4 字节非全零。</summary>
            public double AlignScore(long phys)
            {
                double s = 0.0;
                if (phys >= 0 && phys % 4 == 0) s += 0.3;
                if (phys >= 0 && phys < _metadata.Length - 4)
                {
                    int p = (int)phys;
                    if (_metadata[p] != 0 || _metadata[p + 1] != 0 || _metadata[p + 2] != 0 || _metadata[p + 3] != 0)
                        s += 0.1;
                }
                return s;
            }

            private double Compute(int entryIndex, long phys)
            {
                Entry entry = _byIndex[entryIndex];
                int size = entry.Size;
                if (size <= 0 || phys < 0 || phys + size > _metadata.Length) return 0.0;
                int off = (int)phys;
                double score = 0.0;

                if (size <= ScoreTextSize)
                {
                    int printable = 0;
                    for (int i = 0; i < size; i++)
                    {
                        byte b = _metadata[off + i];
                        if ((b >= 0x20 && b <= 0x7E) || b == 9 || b == 10 || b == 13) printable++;
                    }
                    if ((double)printable / size >= 0.6) score = Math.Max(score, 0.7);
                }

                if (Strong(entry))
                {
                    int cnt = size / 4;
                    double best = 0.0;
                    for (int col = 0; col < 3; col++)
                    {
                        int n = 0;
                        for (int i = col; i < cnt; i += 3) n++;
                        if (n < 2) continue;
                        int nd = 0;
                        uint prev = BitConverter.ToUInt32(_metadata, off + col * 4);
                        for (int i = col + 3; i < cnt; i += 3)
                        {
                            uint cur = BitConverter.ToUInt32(_metadata, off + i * 4);
                            if (prev <= cur) nd++;
                            prev = cur;
                        }
                        best = Math.Max(best, (double)nd / (n - 1));
                    }
                    if (best >= ScoreMonoMin) score = Math.Max(score, 0.8);
                    else if (best >= 0.9) score = Math.Max(score, 0.5);
                }
                return score;
            }
        }

        // ---------------------------------------------------------------- 间隙求解

        private sealed class Placement
        {
            public int Slot;
            public int EntryIndex;
            public long Phys;
        }

        private sealed class GapSolver
        {
            private readonly byte[] _metadata;
            private readonly Dictionary<int, Entry> _byIndex;
            private readonly Scorer _scorer;
            private readonly Dictionary<int, List<Entry>> _poolByRec;
            private readonly List<Entry> _byteBlobs;
            private readonly string[] _names;
            private readonly Dictionary<string, int?> _rec;
            private readonly long? _prevEnd;
            private readonly long? _nextStart;
            private readonly HashSet<int> _used;

            private readonly List<int> _padsUsed = new List<int>();
            private List<Placement> _bestPlacements;
            private double _bestKey1, _bestKey2, _bestKey3;
            private bool _hasBest;

            public GapSolver(byte[] metadata, Dictionary<int, Entry> byIndex, Scorer scorer,
                Dictionary<int, List<Entry>> poolByRec, List<Entry> byteBlobs,
                string[] names, Dictionary<string, int?> rec,
                long? prevEnd, long? nextStart, HashSet<int> used)
            {
                _metadata = metadata; _byIndex = byIndex; _scorer = scorer;
                _poolByRec = poolByRec; _byteBlobs = byteBlobs; _names = names; _rec = rec;
                _prevEnd = prevEnd; _nextStart = nextStart; _used = used;
            }

            private void TryRank(List<Placement> placements)
            {
                double sc = 0.0;
                foreach (var p in placements)
                {
                    sc += _scorer.Score(p.EntryIndex, p.Phys);
                    sc += _scorer.AlignScore(p.Phys);
                }
                long prev = _prevEnd.HasValue ? _prevEnd.Value : 0;
                foreach (var p in placements)
                {
                    long gap = p.Phys - prev;
                    if (gap > 0 && gap <= PadMax && prev >= 0 && prev < _metadata.Length - gap)
                    {
                        bool allZero = true;
                        for (long k = prev; k < p.Phys; k++) if (_metadata[k] != 0) { allZero = false; break; }
                        sc += allZero ? 0.15 : -0.15;
                    }
                    prev = p.Phys + _byIndex[p.EntryIndex].Size;
                }
                long sadj = 0;
                foreach (var p in placements) sadj += Math.Abs(p.Phys - _byIndex[p.EntryIndex].Offset);
                long sumPads = 0;
                foreach (var v in _padsUsed) sumPads += v;

                double k2 = -(double)sumPads;
                double k3 = -(double)sadj;
                bool better;
                if (!_hasBest) better = true;
                else if (sc > _bestKey1) better = true;
                else if (sc < _bestKey1) better = false;
                else if (k2 > _bestKey2) better = true;
                else if (k2 < _bestKey2) better = false;
                else better = k3 > _bestKey3;

                if (better)
                {
                    _hasBest = true;
                    _bestKey1 = sc; _bestKey2 = k2; _bestKey3 = k3;
                    var copy = new List<Placement>(placements.Count);
                    foreach (var p in placements) copy.Add(new Placement { Slot = p.Slot, EntryIndex = p.EntryIndex, Phys = p.Phys });
                    _bestPlacements = copy;
                }
            }

            private void EnumeratePads(int i, long cumSizes, long cumPads, long sigma, List<Placement> placements)
            {
                int m = placements.Count;
                if (i == m)
                {
                    if (cumPads == sigma) TryRank(placements);
                    return;
                }
                Placement pl = placements[i];
                Entry er = _byIndex[pl.EntryIndex];
                long baseVal = (_prevEnd ?? 0) + cumSizes + cumPads;
                long maxPad = Math.Min(PadMax, sigma - cumPads);
                for (long pad = 0; pad <= maxPad; pad++)
                {
                    long ph = baseVal + pad;
                    if (Math.Abs(ph - er.Offset) > MaxAdj) continue;
                    pl.Phys = ph;
                    _padsUsed.Add((int)pad);
                    EnumeratePads(i + 1, cumSizes + er.Size, cumPads + pad, sigma, placements);
                    _padsUsed.RemoveAt(_padsUsed.Count - 1);
                }
            }

            private void Finish(List<int[]> chosen)   // chosen: [slot, entryIndex]
            {
                int m = chosen.Count;
                if (_prevEnd == null)
                {
                    // 链首间隙：相对定位
                    var placements = new List<Placement>();
                    long run = 0;
                    foreach (var c in chosen)
                    {
                        placements.Add(new Placement { Slot = c[0], EntryIndex = c[1], Phys = run });
                        run += _byIndex[c[1]].Size;
                    }
                    _padsUsed.Clear();
                    TryRank(placements);
                    return;
                }
                if (_nextStart == null)
                {
                    var placements = new List<Placement>();
                    long run = _prevEnd.Value;
                    foreach (var c in chosen)
                    {
                        // 尾段位置校验：尺寸不符的候选（如 size==count 字节 blob 误入）
                        // 不能仅靠"拼满"通过，须满足 |phys - logical| <= MaxAdj。
                        if (Math.Abs(run - (long)_byIndex[c[1]].Offset) > MaxAdj) return;
                        placements.Add(new Placement { Slot = c[0], EntryIndex = c[1], Phys = run });
                        run += _byIndex[c[1]].Size;
                    }
                    _padsUsed.Clear();
                    TryRank(placements);
                    return;
                }
                long cumSizes = 0;
                foreach (var c in chosen) cumSizes += _byIndex[c[1]].Size;
                long P = _nextStart.Value - _prevEnd.Value - cumSizes;
                if (P < 0 || P > (long)PadMax * m) return;
                var ps = new List<Placement>();
                foreach (var c in chosen) ps.Add(new Placement { Slot = c[0], EntryIndex = c[1], Phys = 0 });
                for (long sigma = Math.Max(0, P - PadMax); sigma <= P; sigma++)
                {
                    _padsUsed.Clear();
                    EnumeratePads(0, 0, 0, sigma, ps);
                }
            }

            private void DfsEntries(int i, List<int[]> chosen, HashSet<int> usedLocal, List<int> nonZero)
            {
                int m = nonZero.Count;
                if (i == m) { Finish(chosen); return; }
                int slot = nonZero[i];
                int? erTarget = _rec[_names[slot]];
                List<Entry> cands = SlotCandidates(erTarget, _poolByRec, _byteBlobs);
                foreach (var e in cands)
                {
                    if (_used.Contains(e.Index) || usedLocal.Contains(e.Index)) continue;
                    if (_prevEnd != null)
                    {
                        long cum = 0;
                        foreach (var c in chosen) cum += _byIndex[c[1]].Size;
                        if (Math.Abs((_prevEnd.Value + cum) - (long)e.Offset) > MaxAdj + (long)PadMax * m) continue;
                    }
                    chosen.Add(new[] { slot, e.Index });
                    usedLocal.Add(e.Index);
                    DfsEntries(i + 1, chosen, usedLocal, nonZero);
                    usedLocal.Remove(e.Index);
                    chosen.RemoveAt(chosen.Count - 1);
                }
            }

            /// <summary>返回 (placements, score)；不可行返回 null。</summary>
            public void Solve(List<int> slots, out List<Placement> placements, out double score)
            {
                placements = null; score = 0.0;
                var nonZero = new List<int>();
                foreach (var s in slots) if (_rec[_names[s]] != 0) nonZero.Add(s);
                if (nonZero.Count == 0) { placements = new List<Placement>(); score = 0.0; return; }
                DfsEntries(0, new List<int[]>(), new HashSet<int>(), nonZero);
                if (!_hasBest) return;
                placements = _bestPlacements;
                score = _bestKey1;
            }
        }

        // ---------------------------------------------------------------- 主入口

        public static Solution Solve(byte[] metadata, Profile profile, int version = 39)
        {
            VersionInfo vt = VersionTable.Get(version);
            string[] names = vt.Names;
            Dictionary<string, int?> rec = vt.Rec;

            int headerSize = profile.HeaderSize.Value;
            ulong headerSeed = HexUtil.ParseHex(profile.HeaderSeed);
            byte[] table = HexUtil.HexToBytes(profile.TableHex);
            if (table.Length != 256) throw new SolveError("table_hex 长度 != 256");

            int headLen = Math.Min(headerSize, metadata.Length);
            var headSlice = new byte[headLen];
            Buffer.BlockCopy(metadata, 0, headSlice, 0, headLen);
            byte[] header = LayoutEngine.DecryptBytes(headSlice, headerSeed, table);

            string layout;
            List<Entry> entries;
            Dictionary<string, double> scores;
            LayoutEngine.DetectLayout(header, metadata.Length, out layout, out entries, out scores);

            var byIndex = new Dictionary<int, Entry>();
            foreach (var e in entries) byIndex[e.Index] = e;
            var scorer = new Scorer(metadata, byIndex);

            List<DirectRead> protectedReads = DirectReads(header, profile);
            if (protectedReads.Count < 5)
                throw new SolveError(string.Format("受保护节数量异常：{0}", protectedReads.Count));
            var protEntries = new HashSet<int>();
            foreach (var p in protectedReads) protEntries.Add(p.EntryIndex);

            var pool = new List<Entry>();
            var zeroEntries = new List<Entry>();
            foreach (var e in entries)
            {
                if (e.Size == 0 && e.Count == 0) { zeroEntries.Add(e); continue; }
                if (e.Offset < 0) continue;
                if ((long)e.Offset + e.Size > metadata.Length + MaxAdj) continue;
                if (protEntries.Contains(e.Index)) continue;
                pool.Add(e);
            }
            var poolByRec = new Dictionary<int, List<Entry>>();
            foreach (var e in pool)
            {
                int k = RecKey(RecOf(e));
                List<Entry> lst;
                if (!poolByRec.TryGetValue(k, out lst)) { lst = new List<Entry>(); poolByRec[k] = lst; }
                lst.Add(e);
            }

            // 字节流条目 (stringLiteralData/string/attributeData) 在版本表中 rec=null，但
            // RecOf 仅凭 "Size % Count == 0" 推断整数 rec——字节流恰 Size==Count 时（2026-10-29
            // 版 attributeData Size=Count=2234324）会被判为 rec=1，从而无法被 rec=null 槽位选中，
            // 整链无解。收集 "Size==Count 且被误判为整数 rec" 的字节 blob，供 rec=null 槽位并入候选。
            var byteBlobs = new List<Entry>();
            foreach (var e in pool)
            {
                if (e.Size > 0 && e.Size == e.Count && RecOf(e) != null) byteBlobs.Add(e);
            }

            var review = new List<string>();
            var protSorted = new List<DirectRead>(protectedReads);
            protSorted.Sort((a, b) => a.Phys.CompareTo(b.Phys));

            // ---- 1. 受保护节候选槽位 ----------------------------------------------
            var slotSets = new List<List<int>>();
            foreach (var p in protSorted)
            {
                int? er = RecOf(byIndex[p.EntryIndex]);
                var slots = new List<int>();
                for (int i = 0; i < names.Length; i++)
                {
                    bool match = er != null ? rec[names[i]] == er : rec[names[i]] == null;
                    if (match) slots.Add(i);
                }
                if (slots.Count == 0)
                    throw new SolveError(string.Format("受保护节 entry{0} 无匹配槽位（rec={1}）",
                        p.EntryIndex, er.HasValue ? er.Value.ToString() : "null"));
                slotSets.Add(slots);
            }

            // ---- 2. 锚点槽位枚举 ---------------------------------------------------
            var assignments = new List<List<int>>();
            EnumerateAssignments(slotSets, 0, new List<int>(), assignments);

            // ---- 3/4. 逐间隙求解 + 全局择优 ---------------------------------------
            Solution bestSolution = null;
            double bestScore = -1.0;
            List<int> bestSlotAssign = null;

            foreach (var slotAssign in assignments)
            {
                var used = new HashSet<int>(protEntries);
                var cur = new Solution();
                bool ok = true;
                double totalScore = 0.0;

                foreach (var gap in GapsOf(slotAssign, protSorted))
                {
                    var gs = new GapSolver(metadata, byIndex, scorer, poolByRec, byteBlobs, names, rec,
                        gap.PrevEnd, gap.NextStart, used);
                    List<Placement> placements;
                    double sc;
                    gs.Solve(gap.Slots, out placements, out sc);
                    if (placements == null) { ok = false; break; }
                    totalScore += sc;
                    foreach (var pl in placements)
                    {
                        Entry entry = byIndex[pl.EntryIndex];
                        used.Add(pl.EntryIndex);
                        cur.Sections[names[pl.Slot]] = new SectionMap
                        {
                            CustomEntryIndex = pl.EntryIndex,
                            PhysicalOffsetAdjustment = pl.Phys - entry.Offset
                        };
                        cur.EvidenceMap[names[pl.Slot]] = new Evidence { Physical = pl.Phys };
                    }
                }
                if (!ok) continue;

                for (int ai = 0; ai < slotAssign.Count; ai++)
                {
                    DirectRead p = protSorted[ai];
                    string nm = names[slotAssign[ai]];
                    cur.Sections[nm] = new SectionMap
                    {
                        CustomEntryIndex = p.EntryIndex,
                        PhysicalOffsetAdjustment = p.Adj
                    };
                    cur.Protected[nm] = new ProtectedInfo { EntryIndex = p.EntryIndex, Adj = p.Adj, Seed = p.Seed };
                    cur.EvidenceMap[nm] = new Evidence { Physical = p.Phys, Protected = true };
                }

                if (totalScore > bestScore)
                {
                    bestScore = totalScore;
                    bestSolution = cur;
                    bestSlotAssign = new List<int>(slotAssign);
                }
            }

            if (bestSolution == null) throw new SolveError("无可行锚点槽位组合");

            Solution solution = bestSolution;
            solution.Layout = layout;
            solution.Entries = entries;
            solution.AnchorSlots = bestSlotAssign;

            // ---- 链首间隙反推 -------------------------------------------------------
            var preSlots = new List<int>();
            for (int s = 0; s < bestSlotAssign[0]; s++) if (rec[names[s]] != 0) preSlots.Add(s);
            if (preSlots.Count > 0)
            {
                DirectRead firstAnchor = protSorted[0];
                long totalSize = 0;
                foreach (var s in preSlots)
                    totalSize += byIndex[solution.Sections[names[s]].CustomEntryIndex].Size;

                var candidates = new List<long>();
                long from = Math.Max(headerSize, firstAnchor.Phys - totalSize - (long)PadMax * preSlots.Count);
                long to = firstAnchor.Phys - totalSize + 1;
                for (long start = from; start < to; start++)
                {
                    long run = start;
                    bool ok = true;
                    foreach (var s in preSlots)
                    {
                        Entry entry = byIndex[solution.Sections[names[s]].CustomEntryIndex];
                        if (Math.Abs(run - (long)entry.Offset) > MaxAdj) { ok = false; break; }
                        run += entry.Size;
                    }
                    if (ok && firstAnchor.Phys - run >= 0 && firstAnchor.Phys - run <= PadMax)
                        candidates.Add(start);
                }
                if (candidates.Count == 0)
                {
                    review.Add("链首间隙反推失败：锚点前节位置无法匹配 logical");
                }
                else
                {
                    long run = candidates[0];
                    foreach (var s in preSlots)
                    {
                        SectionMap sec = solution.Sections[names[s]];
                        Entry entry = byIndex[sec.CustomEntryIndex];
                        sec.PhysicalOffsetAdjustment = run - entry.Offset;
                        solution.EvidenceMap[names[s]].Physical = run;
                        run += entry.Size;
                    }
                }
            }

            // ---- 零尺寸节 snap -----------------------------------------------------
            var zeroNames = new List<string>();
            foreach (var n in names) if (rec[n] == 0) zeroNames.Add(n);

            var usedE = new HashSet<int>();
            foreach (var kv in solution.Sections.Items) usedE.Add(kv.Value.CustomEntryIndex);
            var zeroCands = new List<Entry>();
            foreach (var e in zeroEntries) if (!usedE.Contains(e.Index)) zeroCands.Add(e);

            var starts = new HashSet<long>();
            var ends = new HashSet<long>();
            foreach (var kv in solution.EvidenceMap.Items)
            {
                var ev = kv.Value;
                starts.Add(ev.Physical);
                SectionMap sm;
                if (solution.Sections.TryGet(kv.Key, out sm) && sm != null)
                    ends.Add(ev.Physical + byIndex[sm.CustomEntryIndex].Size);
            }
            var boundaries = new List<long>(starts);
            foreach (var v in ends) boundaries.Add(v);
            boundaries.Sort();

            for (int idx = 0; idx < zeroCands.Count; idx++)
            {
                Entry entry = zeroCands[idx];
                if (idx >= zeroNames.Count)
                {
                    review.Add(string.Format("零尺寸条目超出零尺寸名：entry{0}", entry.Index));
                    break;
                }
                string name = zeroNames[idx];
                long? physical = null;
                foreach (var b in boundaries) if (b >= entry.Offset) { physical = b; break; }
                if (physical == null)
                {
                    review.Add(string.Format("entry{0} 无 ≥ logical 的边界", entry.Index));
                    continue;
                }
                long adj = physical.Value - entry.Offset;
                if (Math.Abs(adj) >= MaxAdj)
                {
                    review.Add(string.Format("entry{0} adj={1} 超 C4 界", entry.Index, adj));
                    continue;
                }
                solution.Sections[name] = new SectionMap
                {
                    CustomEntryIndex = entry.Index,
                    PhysicalOffsetAdjustment = adj
                };
                solution.EvidenceMap[name] = new Evidence { Physical = physical.Value, ZeroSize = true };
            }

            var missing = new List<string>();
            foreach (var n in names) if (!solution.Sections.ContainsKey(n)) missing.Add(n);
            if (missing.Count > 0)
                review.Add(string.Format("缺失节：{0}", PyList(missing)));

            review.AddRange(ReanchorCustomAttributes(metadata, solution, byIndex, names, version));
            solution.Review = review;
            return solution;
        }

        private sealed class Gap
        {
            public long? PrevEnd;
            public long? NextStart;
            public List<int> Slots;
        }

        private static List<Gap> GapsOf(List<int> slotAssign, List<DirectRead> protSorted)
        {
            var gaps = new List<Gap>();
            int prevSlot = -1;
            long? prevEnd = null;
            for (int i = 0; i < slotAssign.Count; i++)
            {
                var g = new Gap();
                g.PrevEnd = prevEnd;
                g.NextStart = protSorted[i].Phys;
                g.Slots = new List<int>();
                for (int s = prevSlot + 1; s < slotAssign[i]; s++) g.Slots.Add(s);
                gaps.Add(g);
                prevSlot = slotAssign[i];
                prevEnd = protSorted[i].Phys + protSorted[i].Size;
            }
            var last = new Gap();
            last.PrevEnd = prevEnd;
            last.NextStart = null;
            last.Slots = new List<int>();
            for (int s = prevSlot + 1; s < 31; s++) last.Slots.Add(s);
            gaps.Add(last);
            return gaps;
        }

        private static void EnumerateAssignments(List<List<int>> slotSets, int idx,
            List<int> chosen, List<List<int>> outp)
        {
            if (idx == slotSets.Count)
            {
                outp.Add(new List<int>(chosen));
                return;
            }
            foreach (var s in slotSets[idx])
            {
                if (chosen.Count > 0 && s <= chosen[chosen.Count - 1]) continue;
                chosen.Add(s);
                EnumerateAssignments(slotSets, idx + 1, chosen, outp);
                chosen.RemoveAt(chosen.Count - 1);
            }
        }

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
