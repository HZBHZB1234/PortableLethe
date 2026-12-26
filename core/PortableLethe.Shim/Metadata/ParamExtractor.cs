// ParamExtractor.cs - 指令级解密参数提取（移植自 universal/extract_disasm.py）。
//
// 规则全部基于指令形态（无文本正则、无函数名依赖）：
//   file_base  : 文件加载签名（call → mov [rip+],rax → test rax,rax → jcc）后的全局写入目标
//   header_size: 文件加载后首个分配调用前的 mov ecx/rcx/edx/rdx, imm；与 header xor 循环边界 cmp 交叉验证
//   header_seed: 首个 xorshift 块前的首个 mov/movabs r64, imm64
//   table_addr : 函数内首个指向数据段的 lea [rip+…]
//   节块       : 每个 add rX, [rip+file_base] 对应一个拷贝调用
using System;
using System.Collections.Generic;
using Iced.Intel;

namespace PortableLethe.Shim.Metadata
{
    public sealed class SectionBlock
    {
        public int SizeOff;
        public int OffsetOff;
        public int Adj;
        public ulong? Seed;
    }

    public sealed class Extraction
    {
        public int? HeaderSize;
        public ulong? HeaderSeed;
        public ulong? TableAddr;
        public string TableHex;
        public ulong? FileBase;
        public string HeaderBase;
        public List<SectionBlock> Sections = new List<SectionBlock>();
        public List<string> Errors = new List<string>();
        public List<string> Evidence = new List<string>();

        public string HexOrNull(ulong? v)
        {
            return v == null ? null : "0x" + v.Value.ToString("X");
        }
    }

    public static class ParamExtractor
    {
        private const ulong DataMin = InitLocator.DataMin;
        private const ulong DataMax = InitLocator.DataMax;
        private const int LookBack = 30;      // 节块锚点反扫窗口
        private const int LookAhead = 20;     // 拷贝调用后 seed 前扫窗口

        private static bool IsMovLike(Insn it)
        {
            // Python: mnem in ("mov", "movabs")
            return it.Mnemonic == Mnemonic.Mov;
        }

        private static bool IsPlainMov(Insn it)
        {
            // Python: mnem == "mov"（capstone 把 imm64 搬运渲染为 movabs，故排除）
            return it.Mnemonic == Mnemonic.Mov && !Disasm.IsCapstoneMovabs(it.Raw);
        }

        private static bool RegIs64(Instruction ins, int opIndex)
        {
            var kind = opIndex == 0 ? ins.Op0Kind : ins.Op1Kind;
            var reg = opIndex == 0 ? ins.Op0Register : ins.Op1Register;
            return kind == OpKind.Register && Disasm.IsGpr64(reg);
        }

        /// <summary>取第二个操作数的立即数（对应 Python _imm(op_str) 取首个 0x…）。
        /// 注意 Iced 1.21 的立即数是**属性**而非方法。</summary>
        private static ulong? ImmAt(Instruction ins, int opIndex)
        {
            var kind = opIndex == 0 ? ins.Op0Kind : ins.Op1Kind;
            switch (kind)
            {
                case OpKind.Immediate8: return ins.Immediate8;
                case OpKind.Immediate8_2nd: return ins.Immediate8_2nd;
                case OpKind.Immediate16: return ins.Immediate16;
                case OpKind.Immediate32: return ins.Immediate32;
                case OpKind.Immediate64: return ins.Immediate64;
                case OpKind.Immediate8to16: return (ulong)(long)ins.Immediate8to16;
                case OpKind.Immediate8to32: return (ulong)(long)ins.Immediate8to32;
                case OpKind.Immediate8to64: return (ulong)ins.Immediate8to64;
                case OpKind.Immediate32to64: return (ulong)ins.Immediate32to64;
                default: return null;
            }
        }

        /// <summary>首个 RIP 相对内存操作数的目标地址（对应 capstone op_str 中的 "[rip" + 首个 0x…）。</summary>
        private static ulong? RipTargetAny(Instruction ins)
        {
            for (int k = 0; k < ins.OpCount && k < 4; k++)
            {
                var kind = k == 0 ? ins.Op0Kind : k == 1 ? ins.Op1Kind : k == 2 ? ins.Op2Kind : ins.Op3Kind;
                if (kind != OpKind.Memory) continue;
                if (ins.MemoryBase != Register.RIP) continue;
                return ins.IPRelativeMemoryAddress;
            }
            return null;
        }

        /// <summary>裁剪到函数实际范围：首个 ≥4 字节 CC 填充（函数间 padding）为止。
        /// 注意 Python 的 raw 是 **.text 段切片**，偏移均相对段起点。</summary>
        private static List<Insn> TrimToFunction(PEImage image, ulong funcVa, List<Insn> insns)
        {
            ulong baseVa;
            var raw = InitLocator.TextBytes(image, out baseVa);
            long off = (long)(funcVa - baseVa);
            if (off < 0 || off >= raw.Length) return insns;
            long endOff = -1;
            int run = 0;
            long limit = Math.Min((long)off + InitLocator.FuncWindow, raw.Length);
            for (long i = off; i < limit; i++)
            {
                if (raw[i] == 0xCC)
                {
                    run++;
                    if (run >= 4) { endOff = i - run + 1; break; }
                }
                else run = 0;
            }
            if (endOff < 0) return insns;
            ulong endVa = baseVa + (ulong)endOff;
            var outp = new List<Insn>();
            foreach (var it in insns) if (it.Address < endVa) outp.Add(it);
            return outp;
        }

        /// <summary>内存位移（对应 re_disp 的第二个捕获组）；null = 正则不匹配（负位移 / 超界）。</summary>
        private static int? DispOf(Instruction ins)
        {
            long disp = (long)ins.MemoryDisplacement64;
            if (disp < 0 || disp > int.MaxValue) return null;
            return (int)disp;
        }

        public static Extraction ExtractFromDisasm(PEImage image, ulong funcVa, List<Insn> insnsIn = null)
        {
            var ext = new Extraction();
            var insns = insnsIn ?? InitLocator.DisasmFunc(image, funcVa);
            insns = TrimToFunction(image, funcVa, insns);

            // ---- 1. file_base 全局 ------------------------------------------------
            ulong? fileBase = null;
            int fileLoadIdx = -1;
            for (int i = 0; i < insns.Count; i++)
            {
                if (insns[i].Mnemonic != Mnemonic.Call) continue;
                ulong? gotMov = null;
                bool gotTest = false, gotJcc = false;
                int upper = Math.Min(i + 5, insns.Count);
                for (int k = i + 1; k < upper; k++)
                {
                    var n = insns[k];
                    if (IsPlainMov(n) && RipTargetAny(n.Raw) != null)
                    {
                        ulong target = RipTargetAny(n.Raw).Value;
                        if (target >= DataMin && target <= DataMax) gotMov = target;
                    }
                    else if (n.Mnemonic == Mnemonic.Test && n.Raw.Op0Kind == OpKind.Register
                             && n.Raw.Op0Register == Register.RAX)
                    {
                        gotTest = true;
                    }
                    else if (Disasm.IsJcc(n.Mnemonic) && gotTest)
                    {
                        gotJcc = true;
                        break;
                    }
                }
                if (gotMov != null && gotTest && gotJcc)
                {
                    fileBase = gotMov;
                    fileLoadIdx = i;
                    ext.FileBase = fileBase;
                    ext.Evidence.Add(string.Format("L{0}: file_base global=0x{1:X} ({2})", i, fileBase.Value, insns[i].Mnemonic));
                    break;
                }
            }
            if (fileBase == null)
                ext.Errors.Add("未定位到 file_base 全局（文件加载签名缺失）");

            // ---- 2. header_size：文件加载后首个分配调用 ---------------------------
            int headerAllocIdx = -1;
            if (fileLoadIdx >= 0)
            {
                for (int i = fileLoadIdx + 1; i < insns.Count; i++)
                    if (insns[i].Mnemonic == Mnemonic.Call) { headerAllocIdx = i; break; }
            }
            if (headerAllocIdx >= 0)
            {
                int lo = Math.Max(0, headerAllocIdx - 6);
                for (int j = lo; j < headerAllocIdx; j++)
                {
                    var n = insns[j];
                    if (!IsPlainMov(n)) continue;
                    if (n.Raw.Op0Kind != OpKind.Register) continue;
                    var r = n.Raw.Op0Register;
                    if (r != Register.ECX && r != Register.RCX && r != Register.EDX && r != Register.RDX) continue;
                    ulong? val = ImmAt(n.Raw, 1);
                    if (val != null && val.Value < 0x100000)
                    {
                        ext.HeaderSize = (int)val.Value;
                        ext.Evidence.Add(string.Format("L{0}: header 分配 mov 于 0x{1:X}", headerAllocIdx, insns[headerAllocIdx].Address));
                        break;
                    }
                }
            }

            // ---- 3. header_seed + table：首个 xorshift 块前 -----------------------
            int firstXorIdx = -1;
            for (int i = 0; i < insns.Count; i++)
            {
                var n = insns[i];
                if (n.Mnemonic != Mnemonic.Shl) continue;
                if (!RegIs64(n.Raw, 0)) continue;
                ulong? imm = ImmAt(n.Raw, 1);
                if (imm == null) continue;
                // 复现 Python 的子串判定 "0xd" in op_str（对立即数的十六进制渲染做子串匹配）
                string rendered = "0x" + imm.Value.ToString("x");
                if (rendered.Contains("0xd")) { firstXorIdx = i; break; }
            }
            if (firstXorIdx >= 0)
            {
                int from = headerAllocIdx >= 0 ? headerAllocIdx : 0;
                for (int j = from; j < firstXorIdx; j++)
                {
                    var n = insns[j];
                    if (!IsMovLike(n)) continue;
                    if (!RegIs64(n.Raw, 0)) continue;
                    ulong? val = ImmAt(n.Raw, 1);
                    if (val != null && val.Value > 0xFFFFFFFFUL)
                    {
                        ext.HeaderSeed = val.Value;
                        ext.Evidence.Add(string.Format("L{0}: header seed=0x{1:X}", j, val.Value));
                        break;
                    }
                }
                for (int j = from; j < firstXorIdx; j++)
                {
                    var n = insns[j];
                    if (n.Mnemonic != Mnemonic.Lea) continue;
                    ulong? target = RipTargetAny(n.Raw);
                    if (target == null) continue;
                    if (target.Value >= DataMin && target.Value <= DataMax)
                    {
                        ext.TableAddr = target.Value;
                        var tableBytes = image.BytesAtVa(target.Value, 256);
                        if (tableBytes != null && tableBytes.Length == 256)
                            ext.TableHex = BitConverter.ToString(tableBytes).Replace("-", "").ToLowerInvariant();
                        ext.Evidence.Add(string.Format("L{0}: 替换表=0x{1:X}", j, target.Value));
                        break;
                    }
                }
                // 交叉验证：header xor 循环边界立即数
                int stop = Math.Min(firstXorIdx + 400, insns.Count);
                for (int j = firstXorIdx; j < stop; j++)
                {
                    var n = insns[j];
                    if (n.Mnemonic != Mnemonic.Cmp) continue;
                    if (!RegIs64(n.Raw, 0)) continue;
                    ulong? val = ImmAt(n.Raw, 1);
                    if (val == null || val.Value >= 0x100000) continue;
                    if (ext.HeaderSize != null && (int)val.Value != ext.HeaderSize.Value)
                    {
                        ext.Errors.Add(string.Format("header_size 冲突：分配={0} 循环边界={1}", ext.HeaderSize.Value, val.Value));
                    }
                    else if (ext.HeaderSize == null)
                    {
                        ext.HeaderSize = (int)val.Value;
                        ext.Evidence.Add(string.Format("L{0}: header 循环边界=0x{1:X}（交叉验证）", j, val.Value));
                    }
                    break;
                }
            }

            // ---- 4. 节块 ----------------------------------------------------------
            if (fileBase != null)
            {
                for (int i = 0; i < insns.Count; i++)
                {
                    var n = insns[i];
                    if (n.Mnemonic != Mnemonic.Add) continue;
                    ulong? tgt = RipTargetAny(n.Raw);
                    if (tgt == null) continue;
                    if (tgt.Value != fileBase.Value) continue;
                    var sec = ExtractSection(insns, i, fileBase.Value);
                    if (sec == null) continue;
                    ext.Sections.Add(sec);
                    ext.Evidence.Add(string.Format("L{0}: 节块 size_off={1} offset_off={2} adj={3} seed=0x{4:X}  @0x{5:X}",
                        i, sec.SizeOff, sec.OffsetOff, sec.Adj, sec.Seed ?? 0, n.Address));
                }
            }

            // ---- 一致性 ------------------------------------------------------------
            if (ext.HeaderSize == null) ext.Errors.Add("未提取到 header_size");
            if (ext.HeaderSeed == null) ext.Errors.Add("未提取到 header_seed");
            if (ext.TableAddr == null) ext.Errors.Add("未提取到替换表");
            if (ext.Sections.Count < 5) ext.Errors.Add(string.Format("节块数量异常：{0}", ext.Sections.Count));
            var bases = new HashSet<int>();
            foreach (var s in ext.Sections) bases.Add(s.SizeOff);
            if (bases.Count != ext.Sections.Count) ext.Errors.Add("存在重复 size_off，节块划分可能错乱");
            return ext;
        }

        /// <summary>从 `add rX, [rip+file_base]` 锚点提取一个节块参数。</summary>
        private static SectionBlock ExtractSection(List<Insn> insns, int anchor, ulong fileBase)
        {
            // ---- 锚点后：拷贝调用 → seed ------------------------------------------
            ulong? seed = null;
            int callIdx = -1;
            int upper = Math.Min(anchor + 12, insns.Count);
            for (int j = anchor + 1; j < upper; j++)
                if (insns[j].Mnemonic == Mnemonic.Call) { callIdx = j; break; }

            if (callIdx >= 0)
            {
                int lim = Math.Min(callIdx + LookAhead, insns.Count);
                for (int j = callIdx + 1; j < lim; j++)
                {
                    var n = insns[j];
                    if (!IsMovLike(n)) continue;
                    if (!RegIs64(n.Raw, 0)) continue;
                    ulong? val = ImmAt(n.Raw, 1);
                    if (val != null && val.Value > 0xFFFFFFFFUL) { seed = val.Value; break; }
                }
            }

            // ---- 锚点前：size_off / offset_off / adj ------------------------------
            int? sizeOff = null;
            int? offsetOff = null;
            int adj = 0;

            int lo = Math.Max(0, anchor - LookBack);
            for (int j = anchor - 1; j >= lo; j--)
            {
                var n = insns[j];
                var m = n.Mnemonic;
                bool isDwordMem = n.Raw.Op1Kind == OpKind.Memory &&
                                  (n.Raw.MemorySize == MemorySize.Int32 || n.Raw.MemorySize == MemorySize.UInt32);

                // movsxd r64, dword ptr [base (+disp)] —— Python 侧无论正则是否命中都 continue
                if (m == Mnemonic.Movsxd && isDwordMem)
                {
                    if (Disasm.DispAcceptable(n.Raw, 1))
                    {
                        int? d = DispOf(n.Raw);
                        if (d != null && sizeOff == null) sizeOff = d;
                    }
                    continue;
                }

                // mov e[a-d]x|r8d..r15d, dword ptr [base (+disp)]
                if (IsPlainMov(n) && n.Raw.Op0Kind == OpKind.Register &&
                    Disasm.IsEaxToEdxOrR8dToR15d(n.Raw.Op0Register) && isDwordMem &&
                    Disasm.DispAcceptable(n.Raw, 1))
                {
                    int? d = DispOf(n.Raw);
                    if (d != null && offsetOff == null)
                    {
                        offsetOff = d;
                        // 后 3 条内找 sub/add 立即数（adj）
                        int kStop = Math.Min(j + 4, insns.Count);
                        for (int k = j + 1; k < kStop; k++)
                        {
                            var kn = insns[k];
                            if (kn.Mnemonic != Mnemonic.Sub && kn.Mnemonic != Mnemonic.Add) continue;
                            if (kn.Raw.Op0Kind != OpKind.Register) continue;
                            ulong? v = ImmAt(kn.Raw, 1);
                            if (v == null) continue;
                            long vv = (long)v.Value;
                            adj = kn.Mnemonic == Mnemonic.Sub ? (int)(-vv) : (int)vv;
                            break;
                        }
                    }
                    if (offsetOff != null && sizeOff != null) break;
                }

                if (IsStopMnemonic(m))
                {
                    if (sizeOff != null) break;
                }
            }

            if (sizeOff == null || offsetOff == null) return null;
            var blk = new SectionBlock();
            blk.SizeOff = sizeOff.Value;
            blk.OffsetOff = offsetOff.Value;
            blk.Adj = adj;
            blk.Seed = seed;
            return blk;
        }

        /// <summary>Python 的反扫终止助记符集合。</summary>
        private static bool IsStopMnemonic(Mnemonic m)
        {
            return m == Mnemonic.Call || m == Mnemonic.Ret || m == Mnemonic.Jmp ||
                   m == Mnemonic.Jne || m == Mnemonic.Je || m == Mnemonic.Ja || m == Mnemonic.Jb ||
                   m == Mnemonic.Jae || m == Mnemonic.Jbe || m == Mnemonic.Jg || m == Mnemonic.Jl;
        }
    }
}
