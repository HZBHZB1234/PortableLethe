// Sha256Pure.cs - 纯托管 SHA-256（FIPS 180-4）。
//
// 为什么不用 System.Security.Cryptography：
//   游戏内 shim 运行在 UnityDoorstop 托管的 CoreCLR 中，而 doorstop 对
//   kernelbase!GetProcAddress 装了 MinHook 内联钩（实测 trampoline 为 0），
//   System.Security.Cryptography 首次使用会加载新的原生模块（bcrypt 等），
//   加载过程中的 GetProcAddress 走到坏钩子 → 访问违例 → 整进程被干掉
//   （实测：trace 停在“开始计算 GameAssembly SHA-256”后进程立即消失）。
//   本实现只用整数运算，不产生任何新的原生依赖。
using System;
using System.IO;

namespace PortableLethe.Shim.Metadata
{
    public sealed class Sha256Pure
    {
        private static readonly uint[] K = new uint[]
        {
            0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
            0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
            0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
            0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
            0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
            0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
            0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
            0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2
        };

        private readonly uint[] _h = new uint[]
        {
            0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19
        };

        private readonly byte[] _buf = new byte[64];
        private readonly uint[] _w = new uint[64];
        private int _bufLen;
        private ulong _totalBytes;

        public void Update(byte[] data, int offset, int count)
        {
            _totalBytes += (ulong)count;
            int i = offset;
            int end = offset + count;

            if (_bufLen > 0)
            {
                int need = 64 - _bufLen;
                int take = count < need ? count : need;
                Buffer.BlockCopy(data, i, _buf, _bufLen, take);
                _bufLen += take;
                i += take;
                if (_bufLen == 64)
                {
                    Block(_buf, 0);
                    _bufLen = 0;
                }
            }

            while (end - i >= 64)
            {
                Block(data, i);
                i += 64;
            }

            if (end - i > 0)
            {
                Buffer.BlockCopy(data, i, _buf, 0, end - i);
                _bufLen = end - i;
            }
        }

        public byte[] Finish()
        {
            ulong bitLen = _totalBytes * 8UL;
            int padLen = _bufLen < 56 ? 56 - _bufLen : 120 - _bufLen;
            var pad = new byte[padLen + 8];
            pad[0] = 0x80;
            for (int k = 0; k < 8; k++) pad[padLen + k] = (byte)(bitLen >> (56 - 8 * k));
            // 直接喂 padding（不再计入 _totalBytes）
            ulong saved = _totalBytes;
            Update(pad, 0, pad.Length);
            _totalBytes = saved;

            var outp = new byte[32];
            for (int k = 0; k < 8; k++)
            {
                outp[k * 4] = (byte)(_h[k] >> 24);
                outp[k * 4 + 1] = (byte)(_h[k] >> 16);
                outp[k * 4 + 2] = (byte)(_h[k] >> 8);
                outp[k * 4 + 3] = (byte)_h[k];
            }
            return outp;
        }

        private static uint Ror(uint x, int n) { return (x >> n) | (x << (32 - n)); }

        private void Block(byte[] d, int off)
        {
            for (int t = 0; t < 16; t++)
                _w[t] = (uint)((d[off + t * 4] << 24) | (d[off + t * 4 + 1] << 16) | (d[off + t * 4 + 2] << 8) | d[off + t * 4 + 3]);
            for (int t = 16; t < 64; t++)
            {
                uint s0 = Ror(_w[t - 15], 7) ^ Ror(_w[t - 15], 18) ^ (_w[t - 15] >> 3);
                uint s1 = Ror(_w[t - 2], 17) ^ Ror(_w[t - 2], 19) ^ (_w[t - 2] >> 10);
                _w[t] = _w[t - 16] + s0 + _w[t - 7] + s1;
            }

            uint a = _h[0], b = _h[1], c = _h[2], dd = _h[3], e = _h[4], f = _h[5], g = _h[6], hh = _h[7];
            for (int t = 0; t < 64; t++)
            {
                uint S1 = Ror(e, 6) ^ Ror(e, 11) ^ Ror(e, 25);
                uint ch = (e & f) ^ (~e & g);
                uint t1 = hh + S1 + ch + K[t] + _w[t];
                uint S0 = Ror(a, 2) ^ Ror(a, 13) ^ Ror(a, 22);
                uint maj = (a & b) ^ (a & c) ^ (b & c);
                uint t2 = S0 + maj;
                hh = g; g = f; f = e; e = dd + t1;
                dd = c; c = b; b = a; a = t1 + t2;
            }
            _h[0] += a; _h[1] += b; _h[2] += c; _h[3] += dd;
            _h[4] += e; _h[5] += f; _h[6] += g; _h[7] += hh;
        }

        public static byte[] HashFileBytes(string path, int bufferSize = 1 << 20)
        {
            var sha = new Sha256Pure();
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize))
            {
                var buf = new byte[bufferSize];
                int n;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                    sha.Update(buf, 0, n);
            }
            return sha.Finish();
        }

        public static string HashFileHex(string path)
        {
            var h = HashFileBytes(path);
            var sb = new System.Text.StringBuilder(h.Length * 2);
            foreach (var b in h) sb.Append(b.ToString("X2"));
            return sb.ToString();
        }

        public static string HashBytesHex(byte[] data)
        {
            var sha = new Sha256Pure();
            sha.Update(data, 0, data.Length);
            var h = sha.Finish();
            var sb = new System.Text.StringBuilder(h.Length * 2);
            foreach (var b in h) sb.Append(b.ToString("X2"));
            return sb.ToString();
        }
    }
}
