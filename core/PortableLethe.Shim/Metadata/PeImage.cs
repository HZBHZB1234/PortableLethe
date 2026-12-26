// PeImage.cs - PE 解析（移植自 universal/pe_loader.py，零依赖）。
// 仅支持 x86-64 PE32+，提供镜像基址、节表、VA<->文件偏移映射、原始字节读取。
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace PortableLethe.Shim.Metadata
{
    public sealed class PEFormatError : Exception
    {
        public PEFormatError(string message) : base(message) { }
    }

    public sealed class Section
    {
        public string Name;
        public uint VirtualAddress;   // RVA
        public uint VirtualSize;
        public uint RawOffset;        // 文件偏移
        public uint RawSize;
        public uint Characteristics;
    }

    public sealed class PEImage
    {
        public string Path;
        public byte[] Data;
        public ulong ImageBase;
        public List<Section> Sections = new List<Section>();
        public uint EntryPoint;       // RVA

        // .text 段字节缓存：Python 版每次调用都重新切片，进程内会因此产生上百次
        // 百 MB 级分配（游戏内会拖垮 GC），故此处只算一次并复用。
        private byte[] _textCache;
        private ulong _textBaseVa;

        /// <summary>.text 段字节切片（偏移相对段起点），并给出对应的 VA 基址。</summary>
        public byte[] TextBytes(out ulong baseVa)
        {
            if (_textCache == null)
            {
                var sec = TextSection;
                if (sec == null) throw new PEFormatError("PE has no .text section");
                var raw = new byte[sec.RawSize];
                int avail = (int)Math.Min((long)sec.RawSize, Math.Max(0L, (long)Data.Length - sec.RawOffset));
                if (avail > 0) Buffer.BlockCopy(Data, (int)sec.RawOffset, raw, 0, avail);
                _textCache = raw;
                _textBaseVa = ImageBase + (ulong)sec.VirtualAddress;
            }
            baseVa = _textBaseVa;
            return _textCache;
        }

        public Section TextSection
        {
            get
            {
                foreach (var s in Sections)
                    if (s.Name == ".text") return s;
                return null;
            }
        }

        public long? RvaToOff(ulong rva)
        {
            foreach (var s in Sections)
            {
                ulong end = (ulong)s.VirtualAddress + Math.Max(s.VirtualSize, s.RawSize);
                if (rva >= s.VirtualAddress && rva < end)
                    return (long)s.RawOffset + (long)(rva - s.VirtualAddress);
            }
            return null;
        }

        public long? VaToOff(ulong va)
        {
            if (va < ImageBase) return null;
            return RvaToOff(va - ImageBase);
        }

        public byte[] BytesAtVa(ulong va, int size)
        {
            var off = VaToOff(va);
            if (off == null) return null;
            long o = off.Value;
            if (o < 0 || o > Data.Length) return null;
            int avail = (int)Math.Min((long)size, Data.Length - o);
            if (avail < 0) avail = 0;
            var buf = new byte[avail];
            Buffer.BlockCopy(Data, (int)o, buf, 0, avail);
            return buf;
        }

        public Section SectionAtVa(ulong va)
        {
            if (va < ImageBase) return null;
            ulong rva = va - ImageBase;
            foreach (var s in Sections)
            {
                ulong end = (ulong)s.VirtualAddress + Math.Max(s.VirtualSize, s.RawSize);
                if (rva >= s.VirtualAddress && rva < end) return s;
            }
            return null;
        }
    }

    public static class PeLoader
    {
        public static PEImage Load(string path)
        {
            byte[] data = File.ReadAllBytes(path);
            if (data.Length < 0x40 || data[0] != (byte)'M' || data[1] != (byte)'Z')
                throw new PEFormatError("not a PE (missing MZ header)");

            uint peOff = BitConverter.ToUInt32(data, 0x3C);
            if (peOff + 4 > data.Length ||
                data[peOff] != (byte)'P' || data[peOff + 1] != (byte)'E' ||
                data[peOff + 2] != 0 || data[peOff + 3] != 0)
                throw new PEFormatError("not a PE (missing PE signature)");

            ushort machine = BitConverter.ToUInt16(data, (int)peOff + 4);
            ushort nsec = BitConverter.ToUInt16(data, (int)peOff + 6);
            ushort optSize = BitConverter.ToUInt16(data, (int)peOff + 20);
            int optOff = (int)peOff + 24;
            ushort magic = BitConverter.ToUInt16(data, optOff);
            if (magic != 0x20B)
                throw new PEFormatError(string.Format("unsupported optional header magic {0:X}", magic));

            ulong imageBase = BitConverter.ToUInt64(data, optOff + 24);
            uint entryRva = BitConverter.ToUInt32(data, optOff + 16);
            if (machine != 0x8664)
                throw new PEFormatError(string.Format("not x86-64 (machine={0:X})", machine));

            var img = new PEImage();
            img.Path = path;
            img.Data = data;
            img.ImageBase = imageBase;
            img.EntryPoint = entryRva;

            for (int i = 0; i < nsec; i++)
            {
                int off = optOff + optSize + 40 * i;
                if (off + 40 > data.Length) break;
                var sb = new StringBuilder();
                for (int k = 0; k < 8; k++)
                {
                    byte b = data[off + k];
                    if (b == 0) break;
                    sb.Append((char)b);
                }
                var sec = new Section();
                sec.Name = sb.ToString();
                sec.VirtualSize = BitConverter.ToUInt32(data, off + 8);
                sec.VirtualAddress = BitConverter.ToUInt32(data, off + 12);
                sec.RawSize = BitConverter.ToUInt32(data, off + 16);
                sec.RawOffset = BitConverter.ToUInt32(data, off + 20);
                sec.Characteristics = BitConverter.ToUInt32(data, off + 36);
                img.Sections.Add(sec);
            }
            return img;
        }
    }
}
