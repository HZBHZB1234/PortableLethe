// Disasm.cs - Iced 反汇编的最小封装（替代 Python 侧的 capstone）。
//
// 保真要点：Python 侧全部启发式都建立在 capstone 的 **文本** 渲染上
// （op_str 里的 "0x…"、"[rip"、十进制小位移等）。移植到 Iced 后改用结构化操作数，
// 因此每条规则的等价性都在注释里显式说明，避免"看起来更干净但语义变了"。
using System;
using System.Collections.Generic;
using Iced.Intel;

namespace PortableLethe.Shim.Metadata
{
    public sealed class Insn
    {
        public ulong Address;
        public int Size;
        public Mnemonic Mnemonic;
        public Code Code;
        public Instruction Raw;
        public bool Invalid;

        public override string ToString()
        {
            return string.Format("0x{0:X}:{1}", Address, Mnemonic);
        }
    }

    public static class Disasm
    {
        /// <summary>反汇编连续字节窗口，返回全部成功解码的指令（遇非法编码即停，与 md.disasm 一致）。</summary>
        public static List<Insn> Decode(byte[] buf, int offset, int length, ulong ip, int maxCount = int.MaxValue)
        {
            var list = new List<Insn>();
            if (buf == null || length <= 0) return list;
            if (offset < 0) offset = 0;
            if (offset + length > buf.Length) length = buf.Length - offset;
            if (length <= 0) return list;

            var reader = new ByteArrayCodeReader(buf, offset, length);
            var decoder = Decoder.Create(64, reader);
            decoder.IP = ip;
            ulong endIp = ip + (ulong)length;
            int n = 0;
            // Iced 1.21 无 CanDecode：以 IP 是否越过窗口末尾作为循环条件，非法编码即停。
            while (decoder.IP < endIp && n < maxCount)
            {
                var insn = decoder.Decode();
                if (insn.IsInvalid) break;
                var it = new Insn();
                it.Address = insn.IP;
                it.Size = insn.Length;
                it.Mnemonic = insn.Mnemonic;
                it.Code = insn.Code;
                it.Raw = insn;
                list.Add(it);
                n++;
            }
            return list;
        }

        /// <summary>capstone 会把 64 位立即数搬运渲染为助记符 "movabs"（而非 "mov"）；
        /// Iced 一律用 Mnemonic.Mov。此处显式识别该编码形式，以复现 Python 侧的排除行为。</summary>
        public static bool IsCapstoneMovabs(Instruction i)
        {
            return i.Mnemonic == Mnemonic.Mov && i.Code == Code.Mov_r64_imm64;
        }

        /// <summary>capstone 助记符字符串以 'j' 开头的分支指令集合（用于 has_fileload 的 jcc 判定）。</summary>
        private static readonly HashSet<Mnemonic> Jcc = new HashSet<Mnemonic>
        {
            Mnemonic.Jmp, Mnemonic.Je, Mnemonic.Jne, Mnemonic.Ja, Mnemonic.Jae, Mnemonic.Jb, Mnemonic.Jbe,
            Mnemonic.Jg, Mnemonic.Jge, Mnemonic.Jl, Mnemonic.Jle, Mnemonic.Jo, Mnemonic.Jno,
            Mnemonic.Js, Mnemonic.Jns, Mnemonic.Jp, Mnemonic.Jnp,
            Mnemonic.Jcxz, Mnemonic.Jecxz, Mnemonic.Jrcxz, Mnemonic.Jmpe
        };

        public static bool IsJcc(Mnemonic m) { return Jcc.Contains(m); }

        /// <summary>Python _is_reg64 的寄存器集合：rax..r15（含 rsp/rbp）。</summary>
        public static readonly HashSet<Register> Gpr64 = new HashSet<Register>
        {
            Register.RAX, Register.RBX, Register.RCX, Register.RDX, Register.RSI, Register.RDI, Register.RBP, Register.RSP,
            Register.R8, Register.R9, Register.R10, Register.R11, Register.R12, Register.R13, Register.R14, Register.R15
        };

        public static bool IsGpr64(Register r) { return Gpr64.Contains(r); }

        /// <summary>Python 侧 mov 分支显式枚举的 32 位目标寄存器：e[a-d]x | r8d..r15d。</summary>
        public static bool IsEaxToEdxOrR8dToR15d(Register r)
        {
            return r == Register.EAX || r == Register.EBX || r == Register.ECX || r == Register.EDX ||
                   r == Register.R8D || r == Register.R9D || r == Register.R10D || r == Register.R11D ||
                   r == Register.R12D || r == Register.R13D || r == Register.R14D || r == Register.R15D;
        }

        /// <summary>[rip + disp] 目标地址；非 RIP 相对返回 null。
        /// 对应 Python: target = (addr + size + disp) &amp; MASK。</summary>
        public static ulong? RipTarget(Instruction i)
        {
            if (i.OpCount < 1) return null;
            if (i.Op0Kind != OpKind.Memory) return null;
            if (i.MemoryBase != Register.RIP) return null;
            return i.IPRelativeMemoryAddress;
        }

        /// <summary>操作数是否为 32 位内存（对应 capstone 渲染的 "dword ptr [...]"）。</summary>
        public static bool IsDwordMemory(Instruction i)
        {
            if (i.Op0Kind != OpKind.Memory && i.Op1Kind != OpKind.Memory) return false;
            var ms = i.MemorySize;
            return ms == MemorySize.Int32 || ms == MemorySize.UInt32;
        }

        /// <summary>Python re_disp 只匹配无 index 的 dword 内存操作数：
        ///   - 有 base 且有 index（[rbx + rcx*4 + 8]）→ 不匹配；
        ///   - 无 base 仅有 index（[rax*4 + 0x10]）或绝对地址 → 可匹配。
        /// 判定 memory 操作数位于 Op0 还是 Op1 由调用方给出。</summary>
        public static bool DispAcceptable(Instruction i, int opIndex)
        {
            var kind = opIndex == 0 ? i.Op0Kind : i.Op1Kind;
            if (kind != OpKind.Memory) return false;
            bool hasBase = i.MemoryBase != Register.None;
            bool hasIndex = i.MemoryIndex != Register.None;
            return !(hasBase && hasIndex);
        }
    }
}
