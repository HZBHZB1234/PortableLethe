// InitLocator.cs - 解密入口候选函数定位与评分（移植自 universal/init_locator.py，capstone -> Iced）。
using System;
using System.Collections.Generic;
using Iced.Intel;

namespace PortableLethe.Shim.Metadata
{
    public sealed class Candidate
    {
        public ulong Ea;
        public int XorShiftLoops;
        public int Oword;
        public int Imm64;
        public int TableRef;
        public int GlobalWrite;
        public int Calls;
        public double Score;
    }

    public static class InitLocator
    {
        // 数据段地址范围（镜像内）
        public const ulong DataMin = 0x180000000;
        public const ulong DataMax = 0x190000000;

        public const int BackWindow = 0x4000;   // 反扫函数起点的最大距离
        public const int FuncWindow = 0x4000;   // 单函数反汇编窗口
        public const int PaddingRun = 4;        // CC 填充判定阈值

        /// <summary>取 .text 段字节切片（与 Python 的 raw 语义一致：偏移相对段起点）。
        /// 走 PEImage 的缓存切片，避免重复分配整段字节。</summary>
        public static byte[] TextBytes(PEImage image, out ulong baseVa)
        {
            return image.TextBytes(out baseVa);
        }

        /// <summary>文件加载签名：call → mov [rip+imm], r64 → test rax → jcc。</summary>
        private static bool HasFileLoad(byte[] raw, ulong baseVa, long loOff, long hiOff)
        {
            int len = (int)(hiOff - loOff);
            if (len <= 0) return false;
            var insns = Disasm.Decode(raw, (int)loOff, len, baseVa + (ulong)loOff);
            foreach (var it in insns)
            {
                ulong addr = it.Address;
                if (addr + 12 > baseVa + (ulong)hiOff) break;
                if (it.Mnemonic != Mnemonic.Call) continue;

                // seq = disasm(raw[addr-base : addr-base+32], addr); 只看 seq[1:6]
                long off = (long)(addr - baseVa);
                if (off < 0 || off >= raw.Length) break;
                int win = (int)Math.Min(32L, raw.Length - off);
                var seq = Disasm.Decode(raw, (int)off, win, addr);

                bool gotMov = false, gotTest = false, gotJcc = false;
                int upper = Math.Min(6, seq.Count);
                for (int k = 1; k < upper; k++)
                {
                    var n = seq[k];
                    // capstone "mov" + "[rip" in op_str（movabs 不算 mov）
                    if (n.Mnemonic == Mnemonic.Mov && !Disasm.IsCapstoneMovabs(n.Raw)
                        && Disasm.RipTarget(n.Raw) != null)
                    {
                        gotMov = true;
                    }
                    else if (n.Mnemonic == Mnemonic.Test &&
                             n.Raw.Op0Kind == OpKind.Register &&
                             n.Raw.Op0Register == Register.RAX)
                    {
                        gotTest = true;
                    }
                    else if (Disasm.IsJcc(n.Mnemonic) && gotTest)
                    {
                        gotJcc = true;
                        break;
                    }
                }
                if (gotMov && gotTest && gotJcc) return true;
                break;   // 只检查窗口内**第一个** call（与 Python 一致）
            }
            return false;
        }

        /// <summary>从命中地址反扫函数起点（含 init 前导签名验证）。</summary>
        public static ulong FunctionStartOf(ulong hitVa, PEImage image, int backWindow = BackWindow)
        {
            ulong baseVa;
            byte[] raw = TextBytes(image, out baseVa);
            var sec = image.TextSection;
            long idx = (long)(hitVa - baseVa);
            long lo = Math.Max(0, idx - backWindow);
            if (idx > raw.Length) idx = raw.Length;

            long i = idx - 1;
            int ccRun = 0;
            while (i >= lo)
            {
                byte b = raw[i];
                if (b == 0xCC) { ccRun++; i--; continue; }
                long? marker = null;
                if (ccRun >= 2) marker = i + ccRun + 1;
                else if (b == 0xC3) marker = i + 1;

                if (marker != null)
                {
                    long m = marker.Value;
                    if (m >= 0 && m < raw.Length && HasFileLoad(raw, baseVa, m, idx))
                        return baseVa + (ulong)m;
                    ccRun = 0;
                    i = m - 2;
                    continue;
                }
                ccRun = 0;
                i--;
            }
            return baseVa + sec.VirtualAddress;
        }

        /// <summary>反汇编 [startVa, startVa+window)。</summary>
        public static List<Insn> DisasmFunc(PEImage image, ulong startVa, int window = FuncWindow)
        {
            ulong baseVa;
            byte[] raw = TextBytes(image, out baseVa);
            long off = (long)(startVa - baseVa);
            if (off < 0 || off >= raw.Length) return new List<Insn>();
            int win = (int)Math.Min((long)window, raw.Length - off);
            return Disasm.Decode(raw, (int)off, win, startVa);
        }

        /// <summary>版本无关特征统计（字段名与 Python 侧一致，便于对拍）。</summary>
        public static Candidate FineFeatures(PEImage image, ulong startVa)
        {
            var insns = DisasmFunc(image, startVa);
            var cand = new Candidate();
            cand.Ea = startVa;

            int tableRef = 0, oword = 0, imm64 = 0, globalWrite = 0, calls = 0;
            foreach (var it in insns)
            {
                Instruction ins = it.Raw;

                if (it.Mnemonic == Mnemonic.Lea)
                {
                    // Python: val = _imm_of(ops.split(",")[1])。lea 的第二操作数在 capstone 中恒为
                    // 内存操作数（"[rip + 0x..]" / "[0x..]"），而 _imm_of 要求整串以 0x 开头，
                    // 故 table_ref 在 Python 侧恒为 0（三份实测报告均为 0）。此处保留判定形态但不复现文本歧义。
                    if (ins.OpCount >= 2 && ins.Op1Kind == OpKind.Immediate64)
                    {
                        ulong v = ins.Immediate64;
                        if (v >= DataMin && v <= DataMax) tableRef++;
                    }
                }

                if (it.Mnemonic == Mnemonic.Movups || it.Mnemonic == Mnemonic.Movdqu ||
                    it.Mnemonic == Mnemonic.Movaps || it.Mnemonic == Mnemonic.Movapd ||
                    it.Mnemonic == Mnemonic.Movupd)
                {
                    oword++;
                }

                if (it.Mnemonic == Mnemonic.Mov && !Disasm.IsCapstoneMovabs(ins))
                {
                    // imm64：capstone 把 64 位立即数搬运渲染为 movabs 而被该分支排除，
                    // 而能载入 >0xFFFFFFFF 立即数的唯一编码正是 Mov_r64_imm64，故 Python 侧恒为 0。
                    if (ins.OpCount >= 2 && ins.Op0Kind == OpKind.Register &&
                        Disasm.IsGpr64(ins.Op0Register) && ins.Op1Kind == OpKind.Immediate64)
                    {
                        ulong v = ins.Immediate64;
                        if (v > 0xFFFFFFFFUL) imm64++;
                    }
                    // 全局写入：mov qword ptr [rip + imm], r64
                    if (ins.OpCount >= 1 && ins.Op0Kind == OpKind.Memory &&
                        ins.MemoryBase == Register.RIP)
                    {
                        ulong target = ins.IPRelativeMemoryAddress;
                        if (target >= DataMin && target <= DataMax) globalWrite++;
                    }
                }

                if (it.Mnemonic == Mnemonic.Call) calls++;
            }

            // xorshift 循环数：字节模板在函数窗口内非重叠计数
            ulong baseVa;
            byte[] raw = TextBytes(image, out baseVa);
            long off = (long)(startVa - baseVa);
            int loops = 0;
            if (off >= 0 && off < raw.Length)
            {
                int win = (int)Math.Min((long)FuncWindow, raw.Length - off);
                var window = new byte[win];
                Buffer.BlockCopy(raw, (int)off, window, 0, win);
                loops = XorShiftScanner.Count(window);
            }

            cand.XorShiftLoops = loops;
            cand.Oword = oword;
            cand.Imm64 = imm64;
            cand.TableRef = tableRef;
            cand.GlobalWrite = globalWrite;
            cand.Calls = calls;
            double score = loops * 2.5 + oword * 1.5 + Math.Min(imm64, 20) * 0.5
                           + tableRef * 3.0 + globalWrite * 2.0 + calls * 0.05;
            // Python round() 为 round-half-to-even
            cand.Score = Math.Round(score, 1, MidpointRounding.ToEven);
            return cand;
        }

        /// <summary>主入口：扫描 → 反扫函数起点去重 → 评分 → 排名。</summary>
        public static List<Candidate> Locate(PEImage image, int topK = 10)
        {
            var hits = XorShiftScanner.ScanPe(image);
            if (hits.Count == 0) return new List<Candidate>();

            var starts = new List<ulong>();
            foreach (var hit in hits)
            {
                var s = FunctionStartOf(hit, image);
                if (!starts.Contains(s)) starts.Add(s);
            }

            var cands = new List<Candidate>();
            foreach (var s in starts)
            {
                var f = FineFeatures(image, s);
                if (f.XorShiftLoops < 3) continue;
                cands.Add(f);
            }
            // Python: cands.sort(key=score, reverse=True) —— 稳定排序，平局保持原顺序
            var indexed = new List<KeyValuePair<int, Candidate>>();
            for (int i = 0; i < cands.Count; i++) indexed.Add(new KeyValuePair<int, Candidate>(i, cands[i]));
            indexed.Sort((a, b) =>
            {
                int c = b.Value.Score.CompareTo(a.Value.Score);
                return c != 0 ? c : a.Key.CompareTo(b.Key);
            });
            var result = new List<Candidate>();
            for (int i = 0; i < indexed.Count && i < topK; i++) result.Add(indexed[i].Value);
            return result;
        }
    }
}
