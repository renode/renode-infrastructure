//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 SHA accelerator: SHA-1, SHA-224, SHA-256, one block from registers or several blocks by GDMA.
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/hwcrypto_reg.h
//     MODE 0x00 (0 SHA-1, 1 SHA-224, 2 SHA-256), DMA_BLOCK_NUM 0x0C, START 0x10, CONTINUE 0x14, BUSY 0x18,
//     DMA_START 0x1C, DMA_CONTINUE 0x20, CLEAR_IRQ 0x24, IRQ_ENA 0x28, DATE 0x2C, H_MEM 0x40 (64 bytes),
//     M_MEM 0x80 (64 bytes)
//   ESP-IDF v5.3.1 components/hal/esp32c6/include/hal/sha_ll.h, components/mbedtls/port/sha/dma/esp_sha256.c:
//     M_MEM and H_MEM are used in memory order: the message bytes, and the digest bytes (big-endian words)
//   FIPS 180-4
//
// START / DMA_START hash from the initial values of the mode, CONTINUE / DMA_CONTINUE from H_MEM (which software may
// have written to resume a hash). DMA mode reads DMA_BLOCK_NUM blocks of 64 bytes from GDMA (peripheral 7).
// Everything completes at once: BUSY reads 0, the interrupt is raised if enabled. IRQ source 74.
//
using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.DMA;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public class ESP32C6_Sha : IDoubleWordPeripheral, IKnownSize
    {
        public ESP32C6_Sha(ESP32C6_Gdma dma = null, int dmaPeripheral = 7)
        {
            this.dma = dma;
            this.dmaPeripheral = dmaPeripheral;
            IRQ = new GPIO();
            Reset();
        }

        public uint ReadDoubleWord(long offset)
        {
            if(offset >= HMem && offset < HMem + 64)
            {
                return BitConverter.ToUInt32(h, (int)(offset - HMem));
            }
            if(offset >= MMem && offset < MMem + 64)
            {
                return BitConverter.ToUInt32(m, (int)(offset - MMem));
            }
            switch(offset)
            {
            case Mode: return mode;
            case Busy: return 0;
            case IrqEna: return irqEna;
            case DmaBlockNum: return blockNum;
            case Date: return 0x20201229;
            default: return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset >= HMem && offset < HMem + 64)
            {
                Array.Copy(BitConverter.GetBytes(value), 0, h, offset - HMem, 4);
                return;
            }
            if(offset >= MMem && offset < MMem + 64)
            {
                Array.Copy(BitConverter.GetBytes(value), 0, m, offset - MMem, 4);
                return;
            }
            switch(offset)
            {
            case Mode: mode = value & 0x7; break;
            case DmaBlockNum: blockNum = value; break;
            case IrqEna: irqEna = value & 1; break;
            case ClearIrq: irq = false; break;
            case Start: Hash(m, true); Done(); break;
            case Continue: Hash(m, false); Done(); break;
            case DmaStart: HashDma(true); Done(); break;
            case DmaContinue: HashDma(false); Done(); break;
            }
            UpdateInterrupt();
        }

        public void Reset()
        {
            Array.Clear(h, 0, h.Length);
            Array.Clear(m, 0, m.Length);
            mode = 0;
            blockNum = 0;
            irqEna = 0;
            irq = false;
            UpdateInterrupt();
        }

        public long Size => 0x1000;

        public GPIO IRQ { get; }

        /// <summary>Blocks hashed since the start.</summary>
        public ulong Blocks { get; private set; }

        private static uint BigEndian(byte[] b, int i) => (uint)(b[i] << 24 | b[i + 1] << 16 | b[i + 2] << 8 | b[i + 3]);

        private static uint Rol(uint x, int n) => (x << n) | (x >> (32 - n));

        private static uint Ror(uint x, int n) => (x >> n) | (x << (32 - n));

        private static void Sha1Compress(uint[] s, byte[] block)
        {
            var w = new uint[80];
            for(var i = 0; i < 16; i++)
            {
                w[i] = BigEndian(block, 4 * i);
            }
            for(var i = 16; i < 80; i++)
            {
                w[i] = Rol(w[i - 3] ^ w[i - 8] ^ w[i - 14] ^ w[i - 16], 1);
            }
            uint a = s[0], b = s[1], c = s[2], d = s[3], e = s[4];
            for(var i = 0; i < 80; i++)
            {
                uint f, k;
                if(i < 20) { f = (b & c) | (~b & d); k = 0x5A827999; }
                else if(i < 40) { f = b ^ c ^ d; k = 0x6ED9EBA1; }
                else if(i < 60) { f = (b & c) | (b & d) | (c & d); k = 0x8F1BBCDC; }
                else { f = b ^ c ^ d; k = 0xCA62C1D6; }
                var t = Rol(a, 5) + f + e + k + w[i];
                e = d; d = c; c = Rol(b, 30); b = a; a = t;
            }
            s[0] += a; s[1] += b; s[2] += c; s[3] += d; s[4] += e;
        }

        private static void Sha256Compress(uint[] s, byte[] block)
        {
            var w = new uint[64];
            for(var i = 0; i < 16; i++)
            {
                w[i] = BigEndian(block, 4 * i);
            }
            for(var i = 16; i < 64; i++)
            {
                var s0 = Ror(w[i - 15], 7) ^ Ror(w[i - 15], 18) ^ (w[i - 15] >> 3);
                var s1 = Ror(w[i - 2], 17) ^ Ror(w[i - 2], 19) ^ (w[i - 2] >> 10);
                w[i] = w[i - 16] + s0 + w[i - 7] + s1;
            }
            uint a = s[0], b = s[1], c = s[2], d = s[3], e = s[4], f = s[5], g = s[6], hh = s[7];
            for(var i = 0; i < 64; i++)
            {
                var t1 = hh + (Ror(e, 6) ^ Ror(e, 11) ^ Ror(e, 25)) + ((e & f) ^ (~e & g)) + K256[i] + w[i];
                var t2 = (Ror(a, 2) ^ Ror(a, 13) ^ Ror(a, 22)) + ((a & b) ^ (a & c) ^ (b & c));
                hh = g; g = f; f = e; e = d + t1; d = c; c = b; b = a; a = t1 + t2;
            }
            s[0] += a; s[1] += b; s[2] += c; s[3] += d; s[4] += e; s[5] += f; s[6] += g; s[7] += hh;
        }

        private static readonly uint[] Sha1Init = { 0x67452301, 0xEFCDAB89, 0x98BADCFE, 0x10325476, 0xC3D2E1F0 };

        private static readonly uint[] Sha224Init = { 0xC1059ED8, 0x367CD507, 0x3070DD17, 0xF70E5939, 0xFFC00B31, 0x68581511, 0x64F98FA7, 0xBEFA4FA4 };

        private static readonly uint[] Sha256Init = { 0x6A09E667, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A, 0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19 };

        private static readonly uint[] K256 =
        {
            0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
            0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
            0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
            0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
            0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
            0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
            0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
            0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
        };

        private void HashDma(bool first)
        {
            if(dma == null)
            {
                this.Log(LogLevel.Error, "DMA mode used without a GDMA");
                return;
            }
            var data = dma.ReadFromMemory(dmaPeripheral, (int)blockNum * 64, out var _);
            for(var b = 0; b < blockNum; b++)
            {
                var block = new byte[64];
                Array.Copy(data, b * 64, block, 0, Math.Max(0, Math.Min(64, data.Length - b * 64)));
                Hash(block, first && b == 0);
            }
        }

        private void Hash(byte[] block, bool first)
        {
            var sha1 = mode == 0;
            var words = sha1 ? 5 : 8;
            var state = new uint[8];
            if(first)
            {
                Array.Copy(mode == 0 ? Sha1Init : mode == 1 ? Sha224Init : Sha256Init, state, words);
            }
            else
            {
                for(var i = 0; i < words; i++)
                {
                    state[i] = BigEndian(h, 4 * i);
                }
            }
            if(sha1)
            {
                Sha1Compress(state, block);
            }
            else if(mode <= 2)
            {
                Sha256Compress(state, block);
            }
            else
            {
                this.Log(LogLevel.Warning, "SHA mode {0} not supported", mode);
                return;
            }
            for(var i = 0; i < words; i++)
            {
                h[4 * i] = (byte)(state[i] >> 24);
                h[4 * i + 1] = (byte)(state[i] >> 16);
                h[4 * i + 2] = (byte)(state[i] >> 8);
                h[4 * i + 3] = (byte)state[i];
            }
            Blocks++;
        }

        private void Done()
        {
            irq = true;
        }

        private void UpdateInterrupt()
        {
            IRQ.Set(irq && irqEna != 0);
        }

        private uint mode;

        private uint blockNum;

        private uint irqEna;

        private bool irq;

        private readonly ESP32C6_Gdma dma;

        private readonly int dmaPeripheral;

        private readonly byte[] h = new byte[64];

        private readonly byte[] m = new byte[64];

        private const long Mode = 0x00, DmaBlockNum = 0x0C, Start = 0x10, Continue = 0x14, Busy = 0x18, DmaStart = 0x1C,
            DmaContinue = 0x20, ClearIrq = 0x24, IrqEna = 0x28, Date = 0x2C, HMem = 0x40, MMem = 0x80;
    }
}
