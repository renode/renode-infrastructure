//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // The SHA accelerator of the ESP32 (the TRM's "SHA Accelerator" chapter): SHA-1, SHA-256, SHA-384 and SHA-512 on
    // the 512-bit or 1024-bit block in SHA_TEXT, word i being the big-endian word i of the block. Writing 1 to an
    // algorithm's START begins a hash with the block, to CONTINUE adds the block to the hash, to LOAD puts the hash
    // into SHA_TEXT, SHA-384 and SHA-512 as 64-bit words, the high word first. SHA-384 and SHA-512 share their hash.
    // Every operation completes at once, so BUSY reads 0. Padding is the software's, as on the chip. The ESP32-S2 and
    // ESP32-S3 have another SHA accelerator (SHA_MODE, one START and CONTINUE, DMA) and are not supported.
    //
    // The compression functions (FIPS 180-4) are written here rather than taken from BouncyCastle, which Renode uses
    // for its other hash engines: the engine compresses raw blocks into a hash state the software can read between
    // them, and Renode's BouncyCastle gives access to that state (GetCurrentDigest, SetCurrentDigest) only for
    // SHA-384 and SHA-512 (LongDigest), not for SHA-1 and SHA-256, which only hash whole padded messages.
    [AllowedTranslations(AllowedTranslation.ByteToDoubleWord | AllowedTranslation.WordToDoubleWord)]
    public class ESP32_SHA : BasicDoubleWordPeripheral, IKnownSize
    {
        public ESP32_SHA(IMachine machine, ESP32Generation generation = ESP32Generation.ESP32) : base(machine)
        {
            if(generation != ESP32Generation.ESP32)
            {
                throw new ConstructionException(
                    $"{generation} is not supported by this model: its SHA accelerator has another register layout");
            }
            DefineRegisters();
        }

        public override void Reset()
        {
            base.Reset();
            Array.Clear(sha1State, 0, sha1State.Length);
            Array.Clear(sha256State, 0, sha256State.Length);
            Array.Clear(sha512State, 0, sha512State.Length);
        }

        public long Size => 0x100;

        private static uint Rol(uint x, int n) => (x << n) | (x >> (32 - n));

        private static uint Ror(uint x, int n) => (x >> n) | (x << (32 - n));

        private static ulong Ror(ulong x, int n) => (x >> n) | (x << (64 - n));

        // A hash begins at the algorithm's initial value, with the block in SHA_TEXT
        private static void Start<T>(T[] initialValue, T[] state, Action compress)
        {
            Array.Copy(initialValue, state, state.Length);
            compress();
        }

        private void DefineRegisters()
        {
            Registers.Text.DefineMany(this, TextWords, (register, i) => register
                .WithValueField(0, 32, out text[i], name: $"SHA_TEXT_{i}"));

            DefineCommand(Registers.Sha1Start, "SHA1_START", () => Start(Sha1Init, sha1State, CompressSha1));
            DefineCommand(Registers.Sha1Continue, "SHA1_CONTINUE", CompressSha1);
            DefineCommand(Registers.Sha1Load, "SHA1_LOAD", () => LoadHash(sha1State));
            DefineBusy(Registers.Sha1Busy, "SHA1_BUSY");

            DefineCommand(Registers.Sha256Start, "SHA256_START", () => Start(Sha256Init, sha256State, CompressSha256));
            DefineCommand(Registers.Sha256Continue, "SHA256_CONTINUE", CompressSha256);
            DefineCommand(Registers.Sha256Load, "SHA256_LOAD", () => LoadHash(sha256State));
            DefineBusy(Registers.Sha256Busy, "SHA256_BUSY");

            DefineCommand(Registers.Sha384Start, "SHA384_START", () => Start(Sha384Init, sha512State, CompressSha512));
            DefineCommand(Registers.Sha384Continue, "SHA384_CONTINUE", CompressSha512);
            DefineCommand(Registers.Sha384Load, "SHA384_LOAD", LoadSha512Hash);
            DefineBusy(Registers.Sha384Busy, "SHA384_BUSY");

            DefineCommand(Registers.Sha512Start, "SHA512_START", () => Start(Sha512Init, sha512State, CompressSha512));
            DefineCommand(Registers.Sha512Continue, "SHA512_CONTINUE", CompressSha512);
            DefineCommand(Registers.Sha512Load, "SHA512_LOAD", LoadSha512Hash);
            DefineBusy(Registers.Sha512Busy, "SHA512_BUSY");
        }

        // A command register: writing 1 to bit 0 runs the operation, which completes at once
        private void DefineCommand(Registers register, string name, Action operation)
        {
            register.Define(this)
                .WithFlag(0, FieldMode.Write, writeCallback: (_, value) => { if(value) { operation(); } }, name: name)
                .WithReservedBits(1, 31);
        }

        private void DefineBusy(Registers register, string name)
        {
            register.Define(this)
                .WithFlag(0, FieldMode.Read, name: name)
                .WithReservedBits(1, 31);
        }

        private void LoadHash(uint[] state)
        {
            for(var i = 0; i < state.Length; i++)
            {
                text[i].Value = state[i];
            }
        }

        private void LoadSha512Hash()
        {
            for(var i = 0; i < Sha512Words; i++)
            {
                text[2 * i].Value = (uint)(sha512State[i] >> 32);
                text[2 * i + 1].Value = (uint)sha512State[i];
            }
        }

        private void CompressSha1()
        {
            var w = new uint[80];
            for(var i = 0; i < 16; i++)
            {
                w[i] = (uint)text[i].Value;
            }
            for(var i = 16; i < 80; i++)
            {
                w[i] = Rol(w[i - 3] ^ w[i - 8] ^ w[i - 14] ^ w[i - 16], 1);
            }
            uint a = sha1State[0], b = sha1State[1], c = sha1State[2], d = sha1State[3], e = sha1State[4];
            for(var i = 0; i < 80; i++)
            {
                uint f, k;
                if(i < 20)
                {
                    f = (b & c) | (~b & d);
                    k = 0x5A827999;
                }
                else if(i < 40)
                {
                    f = b ^ c ^ d;
                    k = 0x6ED9EBA1;
                }
                else if(i < 60)
                {
                    f = (b & c) | (b & d) | (c & d);
                    k = 0x8F1BBCDC;
                }
                else
                {
                    f = b ^ c ^ d;
                    k = 0xCA62C1D6;
                }
                var t = Rol(a, 5) + f + e + k + w[i];
                e = d;
                d = c;
                c = Rol(b, 30);
                b = a;
                a = t;
            }
            sha1State[0] += a;
            sha1State[1] += b;
            sha1State[2] += c;
            sha1State[3] += d;
            sha1State[4] += e;
        }

        private void CompressSha256()
        {
            var w = new uint[64];
            for(var i = 0; i < 16; i++)
            {
                w[i] = (uint)text[i].Value;
            }
            for(var i = 16; i < 64; i++)
            {
                var s0 = Ror(w[i - 15], 7) ^ Ror(w[i - 15], 18) ^ (w[i - 15] >> 3);
                var s1 = Ror(w[i - 2], 17) ^ Ror(w[i - 2], 19) ^ (w[i - 2] >> 10);
                w[i] = w[i - 16] + s0 + w[i - 7] + s1;
            }
            var h = (uint[])sha256State.Clone();
            for(var i = 0; i < 64; i++)
            {
                var s1 = Ror(h[4], 6) ^ Ror(h[4], 11) ^ Ror(h[4], 25);
                var ch = (h[4] & h[5]) ^ (~h[4] & h[6]);
                var t1 = h[7] + s1 + ch + Sha256K[i] + w[i];
                var s0 = Ror(h[0], 2) ^ Ror(h[0], 13) ^ Ror(h[0], 22);
                var maj = (h[0] & h[1]) ^ (h[0] & h[2]) ^ (h[1] & h[2]);
                var t2 = s0 + maj;
                h[7] = h[6];
                h[6] = h[5];
                h[5] = h[4];
                h[4] = h[3] + t1;
                h[3] = h[2];
                h[2] = h[1];
                h[1] = h[0];
                h[0] = t1 + t2;
            }
            for(var i = 0; i < Sha256Words; i++)
            {
                sha256State[i] += h[i];
            }
        }

        private void CompressSha512()
        {
            var w = new ulong[80];
            for(var i = 0; i < 16; i++)
            {
                w[i] = (text[2 * i].Value << 32) | text[2 * i + 1].Value;
            }
            for(var i = 16; i < 80; i++)
            {
                var s0 = Ror(w[i - 15], 1) ^ Ror(w[i - 15], 8) ^ (w[i - 15] >> 7);
                var s1 = Ror(w[i - 2], 19) ^ Ror(w[i - 2], 61) ^ (w[i - 2] >> 6);
                w[i] = w[i - 16] + s0 + w[i - 7] + s1;
            }
            var h = (ulong[])sha512State.Clone();
            for(var i = 0; i < 80; i++)
            {
                var s1 = Ror(h[4], 14) ^ Ror(h[4], 18) ^ Ror(h[4], 41);
                var ch = (h[4] & h[5]) ^ (~h[4] & h[6]);
                var t1 = h[7] + s1 + ch + Sha512K[i] + w[i];
                var s0 = Ror(h[0], 28) ^ Ror(h[0], 34) ^ Ror(h[0], 39);
                var maj = (h[0] & h[1]) ^ (h[0] & h[2]) ^ (h[1] & h[2]);
                var t2 = s0 + maj;
                h[7] = h[6];
                h[6] = h[5];
                h[5] = h[4];
                h[4] = h[3] + t1;
                h[3] = h[2];
                h[2] = h[1];
                h[1] = h[0];
                h[0] = t1 + t2;
            }
            for(var i = 0; i < Sha512Words; i++)
            {
                sha512State[i] += h[i];
            }
        }

        private readonly IValueRegisterField[] text = new IValueRegisterField[TextWords];
        private readonly uint[] sha1State = new uint[Sha1Words];
        private readonly uint[] sha256State = new uint[Sha256Words];
        // SHA-384 and SHA-512
        private readonly ulong[] sha512State = new ulong[Sha512Words];

        private const int TextWords = 32;
        private const int Sha1Words = 5;
        private const int Sha256Words = 8;
        private const int Sha512Words = 8;

        private static readonly uint[] Sha1Init = { 0x67452301, 0xEFCDAB89, 0x98BADCFE, 0x10325476, 0xC3D2E1F0 };
        private static readonly uint[] Sha256Init =
        {
            0x6A09E667, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A, 0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19
        };

        private static readonly ulong[] Sha384Init =
        {
            0xCBBB9D5DC1059ED8, 0x629A292A367CD507, 0x9159015A3070DD17, 0x152FECD8F70E5939,
            0x67332667FFC00B31, 0x8EB44A8768581511, 0xDB0C2E0D64F98FA7, 0x47B5481DBEFA4FA4
        };

        private static readonly ulong[] Sha512Init =
        {
            0x6A09E667F3BCC908, 0xBB67AE8584CAA73B, 0x3C6EF372FE94F82B, 0xA54FF53A5F1D36F1,
            0x510E527FADE682D1, 0x9B05688C2B3E6C1F, 0x1F83D9ABFB41BD6B, 0x5BE0CD19137E2179
        };

        private static readonly uint[] Sha256K =
        {
            0x428A2F98, 0x71374491, 0xB5C0FBCF, 0xE9B5DBA5, 0x3956C25B, 0x59F111F1, 0x923F82A4, 0xAB1C5ED5,
            0xD807AA98, 0x12835B01, 0x243185BE, 0x550C7DC3, 0x72BE5D74, 0x80DEB1FE, 0x9BDC06A7, 0xC19BF174,
            0xE49B69C1, 0xEFBE4786, 0x0FC19DC6, 0x240CA1CC, 0x2DE92C6F, 0x4A7484AA, 0x5CB0A9DC, 0x76F988DA,
            0x983E5152, 0xA831C66D, 0xB00327C8, 0xBF597FC7, 0xC6E00BF3, 0xD5A79147, 0x06CA6351, 0x14292967,
            0x27B70A85, 0x2E1B2138, 0x4D2C6DFC, 0x53380D13, 0x650A7354, 0x766A0ABB, 0x81C2C92E, 0x92722C85,
            0xA2BFE8A1, 0xA81A664B, 0xC24B8B70, 0xC76C51A3, 0xD192E819, 0xD6990624, 0xF40E3585, 0x106AA070,
            0x19A4C116, 0x1E376C08, 0x2748774C, 0x34B0BCB5, 0x391C0CB3, 0x4ED8AA4A, 0x5B9CCA4F, 0x682E6FF3,
            0x748F82EE, 0x78A5636F, 0x84C87814, 0x8CC70208, 0x90BEFFFA, 0xA4506CEB, 0xBEF9A3F7, 0xC67178F2
        };

        private static readonly ulong[] Sha512K =
        {
            0x428A2F98D728AE22, 0x7137449123EF65CD, 0xB5C0FBCFEC4D3B2F, 0xE9B5DBA58189DBBC, 0x3956C25BF348B538,
            0x59F111F1B605D019, 0x923F82A4AF194F9B, 0xAB1C5ED5DA6D8118, 0xD807AA98A3030242, 0x12835B0145706FBE,
            0x243185BE4EE4B28C, 0x550C7DC3D5FFB4E2, 0x72BE5D74F27B896F, 0x80DEB1FE3B1696B1, 0x9BDC06A725C71235,
            0xC19BF174CF692694, 0xE49B69C19EF14AD2, 0xEFBE4786384F25E3, 0x0FC19DC68B8CD5B5, 0x240CA1CC77AC9C65,
            0x2DE92C6F592B0275, 0x4A7484AA6EA6E483, 0x5CB0A9DCBD41FBD4, 0x76F988DA831153B5, 0x983E5152EE66DFAB,
            0xA831C66D2DB43210, 0xB00327C898FB213F, 0xBF597FC7BEEF0EE4, 0xC6E00BF33DA88FC2, 0xD5A79147930AA725,
            0x06CA6351E003826F, 0x142929670A0E6E70, 0x27B70A8546D22FFC, 0x2E1B21385C26C926, 0x4D2C6DFC5AC42AED,
            0x53380D139D95B3DF, 0x650A73548BAF63DE, 0x766A0ABB3C77B2A8, 0x81C2C92E47EDAEE6, 0x92722C851482353B,
            0xA2BFE8A14CF10364, 0xA81A664BBC423001, 0xC24B8B70D0F89791, 0xC76C51A30654BE30, 0xD192E819D6EF5218,
            0xD69906245565A910, 0xF40E35855771202A, 0x106AA07032BBD1B8, 0x19A4C116B8D2D0C8, 0x1E376C085141AB53,
            0x2748774CDF8EEB99, 0x34B0BCB5E19B48A8, 0x391C0CB3C5C95A63, 0x4ED8AA4AE3418ACB, 0x5B9CCA4F7763E373,
            0x682E6FF3D6B2B8A3, 0x748F82EE5DEFB2FC, 0x78A5636F43172F60, 0x84C87814A1F0AB72, 0x8CC702081A6439EC,
            0x90BEFFFA23631E28, 0xA4506CEBDE82BDE9, 0xBEF9A3F7B2C67915, 0xC67178F2E372532B, 0xCA273ECEEA26619C,
            0xD186B8C721C0C207, 0xEADA7DD6CDE0EB1E, 0xF57D4F7FEE6ED178, 0x06F067AA72176FBA, 0x0A637DC5A2C898A6,
            0x113F9804BEF90DAE, 0x1B710B35131C471B, 0x28DB77F523047D84, 0x32CAAB7B40C72493, 0x3C9EBE0A15C9BEBC,
            0x431D67C49C100D4C, 0x4CC5D4BECB3E42B6, 0x597F299CFC657E2A, 0x5FCB6FAB3AD6FAEC, 0x6C44198C4A475817
        };

        private enum Registers : long
        {
            Text           = 0x00, // SHA_TEXT_BASE: SHA_TEXT_0..31
            Sha1Start      = 0x80, // SHA_1_START
            Sha1Continue   = 0x84, // SHA_1_CONTINUE
            Sha1Load       = 0x88, // SHA_1_LOAD
            Sha1Busy       = 0x8C, // SHA_1_BUSY
            Sha256Start    = 0x90, // SHA_256_START
            Sha256Continue = 0x94, // SHA_256_CONTINUE
            Sha256Load     = 0x98, // SHA_256_LOAD
            Sha256Busy     = 0x9C, // SHA_256_BUSY
            Sha384Start    = 0xA0, // SHA_384_START
            Sha384Continue = 0xA4, // SHA_384_CONTINUE
            Sha384Load     = 0xA8, // SHA_384_LOAD
            Sha384Busy     = 0xAC, // SHA_384_BUSY
            Sha512Start    = 0xB0, // SHA_512_START
            Sha512Continue = 0xB4, // SHA_512_CONTINUE
            Sha512Load     = 0xB8, // SHA_512_LOAD
            Sha512Busy     = 0xBC, // SHA_512_BUSY
        }
    }
}
