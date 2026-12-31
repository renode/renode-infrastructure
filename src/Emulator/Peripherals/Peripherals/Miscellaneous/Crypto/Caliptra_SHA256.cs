//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 NXP
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.Crypto;

// This is an implementation of: https://chipsalliance.github.io/caliptra-web/docs/2.1/hardware/hardware_spec.html#sha256
// Register semantics follow the caliptra-sw software emulator (sw-emulator/lib/periph/src/hash_sha256.rs).
// Software drives the core one 64-byte block at a time with INIT/NEXT. The Winternitz accelerator mode
// (WNTZ_MODE/WNTZ_W/WNTZ_N_MODE), used for LMS signature verification, iterates the hash chain within a single
// CONTROL write. All operations complete synchronously.
public class Caliptra_SHA256 : BasicDoubleWordPeripheral, IKnownSize
{
    public Caliptra_SHA256(IMachine machine) : base(machine)
    {
        DefineRegisters();
        Reset();
    }

    public override void Reset()
    {
        base.Reset();

        Array.Clear(block);
        Array.Clear(digest);
        hash = null;
        mode224 = false;
        ready.Value = true;
    }

    public long Size => 0x1000;

    private void DefineRegisters()
    {
        Registers.Name.DefineMany(this, 2, (register, idx) =>
        {
            register.WithValueField(0, 32, FieldMode.Read,
                valueProviderCallback: _ => (uint)(ShaCoreName >> (idx * 32)),
                name: $"NAME_{idx}");
        });

        Registers.Version.DefineMany(this, 2, (register, idx) =>
        {
            register.WithValueField(0, 32, FieldMode.Read,
                valueProviderCallback: _ => (uint)(ShaCoreVersion >> (idx * 32)),
                name: $"VERSION_{idx}");
        });

        // Fields are evaluated together in the register write callback, since the operation depends on all of them
        Registers.Control.Define(this)
            .WithFlag(0, out var init, FieldMode.Write, name: "INIT")
            .WithFlag(1, out var next, FieldMode.Write, name: "NEXT")
            .WithFlag(2, out var mode, FieldMode.Write, name: "MODE")
            .WithFlag(3, out var zeroize, FieldMode.Write, name: "ZEROIZE")
            .WithFlag(4, out var wntzMode, FieldMode.Write, name: "WNTZ_MODE")
            .WithValueField(5, 4, out var wntzW, FieldMode.Write, name: "WNTZ_W")
            .WithFlag(9, out var wntzNMode, FieldMode.Write, name: "WNTZ_N_MODE")
            .WithReservedBits(10, 22)
            .WithWriteCallback((_, __) =>
            {
                // MODE: 0 selects SHA-224, 1 selects SHA-256
                mode224 = !mode.Value;

                if(wntzMode.Value && init.Value && IsValidWinternitzW((uint)wntzW.Value))
                {
                    RunWinternitz((uint)wntzW.Value, wntzNMode.Value);
                }
                else if(init.Value || next.Value)
                {
                    ProcessBlock(init.Value);
                }

                if(zeroize.Value)
                {
                    Array.Clear(block);
                    Array.Clear(digest);
                }
            });

        Registers.Status.Define(this)
            .WithFlag(0, out ready, FieldMode.Read, name: "READY")
            .WithFlag(1, out valid, FieldMode.Read, name: "VALID")
            // The Winternitz chain completes within the CONTROL write, so the accelerator is never observed busy
            .WithFlag(2, FieldMode.Read, valueProviderCallback: _ => false, name: "WNTZ_BUSY")
            .WithReservedBits(3, 29);

        // BLOCK and DIGEST hold big-endian words
        Registers.Block.DefineMany(this, BlockSizeInBytes / 4, (register, idx) =>
        {
            register.WithValueField(0, 32,
                valueProviderCallback: _ => BitHelper.ToUInt32(block, idx * 4, 4, reverse: false),
                writeCallback: (_, val) => BitHelper.GetBytesFromValue(block, idx * 4, val, 4),
                name: $"BLOCK_{idx}");
        });

        Registers.Digest.DefineMany(this, DigestSizeInBytes / 4, (register, idx) =>
        {
            register.WithValueField(0, 32, FieldMode.Read,
                valueProviderCallback: _ => BitHelper.ToUInt32(digest, idx * 4, 4, reverse: false),
                name: $"DIGEST_{idx}");
        });

        Registers.GlobalIntrEn.Define(this)
            .WithTaggedFlag("error_en", 0)
            .WithTaggedFlag("notif_en", 1)
            .WithReservedBits(2, 30);

        Registers.ErrorIntrEn.Define(this)
            .WithTaggedFlag("error0_en", 0)
            .WithTaggedFlag("error1_en", 1)
            .WithTaggedFlag("error2_en", 2)
            .WithTaggedFlag("error3_en", 3)
            .WithReservedBits(4, 28);

        Registers.NotifIntrEn.Define(this)
            .WithTaggedFlag("notif_cmd_done_en", 0)
            .WithReservedBits(1, 31);

        Registers.ErrorGlobalIntr.Define(this)
            .WithTaggedFlag("agg_sts", 0)
            .WithReservedBits(1, 31);

        Registers.NotifGlobalIntr.Define(this)
            .WithTaggedFlag("agg_sts", 0)
            .WithReservedBits(1, 31);

        Registers.ErrorInternalIntr.Define(this)
            .WithTaggedFlag("error0_sts", 0)
            .WithTaggedFlag("error1_sts", 1)
            .WithTaggedFlag("error2_sts", 2)
            .WithTaggedFlag("error3_sts", 3)
            .WithReservedBits(4, 28);

        Registers.NotifInternalIntr.Define(this)
            .WithTaggedFlag("notif_cmd_done_sts", 0)
            .WithReservedBits(1, 31);

        Registers.ErrorIntrTrig.Define(this)
            .WithTaggedFlag("error0_trig", 0)
            .WithTaggedFlag("error1_trig", 1)
            .WithTaggedFlag("error2_trig", 2)
            .WithTaggedFlag("error3_trig", 3)
            .WithReservedBits(4, 28);

        Registers.NotifIntrTrig.Define(this)
            .WithTaggedFlag("notif_cmd_done_trig", 0)
            .WithReservedBits(1, 31);
    }

    private static bool IsValidWinternitzW(uint w)
    {
        return w == 1 || w == 2 || w == 4 || w == 8;
    }

    private void ProcessBlock(bool initEngine)
    {
        ready.Value = false;
        valid.Value = false;

        // NEXT without a preceding INIT is treated as a fresh block
        if(initEngine || hash == null)
        {
            hash = Sha256Core.InitialHash(mode224);
        }

        Sha256Core.Compress(hash, block);
        PublishDigest();
    }

    private void RunWinternitz(uint w, bool nMode)
    {
        // Byte WinternitzCoefficientOffset of the block holds the chain step counter, and the previous digest
        // is placed right after it on each iteration (see on_write_control in hash_sha256.rs).
        // A coefficient already at the end of the chain leaves the engine untouched, as in the reference.
        var iterations = (1u << (int)w) - 1;
        var coefficient = block[WinternitzCoefficientOffset];
        if(coefficient >= iterations)
        {
            return;
        }

        ready.Value = false;
        valid.Value = false;

        var hashLength = nMode ? 32 : 24;
        for(var j = coefficient; j < iterations; j++)
        {
            if(j != coefficient)
            {
                // In SHA-224 mode the digest is zero-extended to 32 bytes, as in the reference
                var digestBytes = new byte[DigestSizeInBytes];
                var hashBytes = Sha256Core.HashToBytes(hash, mode224);
                Array.Copy(hashBytes, digestBytes, hashBytes.Length);
                block[WinternitzCoefficientOffset] = (byte)j;
                Array.Copy(digestBytes, 0, block, WinternitzCoefficientOffset + 1, hashLength);
            }
            hash = Sha256Core.InitialHash(mode224);
            Sha256Core.Compress(hash, block);
        }

        PublishDigest();
    }

    private void PublishDigest()
    {
        var digestBytes = Sha256Core.HashToBytes(hash, mode224);
        Array.Clear(digest);
        Array.Copy(digestBytes, digest, digestBytes.Length);
        ready.Value = true;
        valid.Value = true;
    }

    private IFlagRegisterField ready;
    private IFlagRegisterField valid;

    private uint[] hash;
    private bool mode224;

    private readonly byte[] block = new byte[BlockSizeInBytes];
    private readonly byte[] digest = new byte[DigestSizeInBytes];

    private const int BlockSizeInBytes = 64;
    private const int DigestSizeInBytes = 32;
    private const int WinternitzCoefficientOffset = 22;
    private const ulong ShaCoreName = 0x32616873_00363532; // "sha2", "256"
    private const ulong ShaCoreVersion = 0x00000000_30302E31; // "1.00"

    // Single-block SHA-256/SHA-224 compression (FIPS 180-4). The peripheral exposes the raw block-at-a-time
    // interface with a selectable IV and no padding, and the Winternitz chain hashes unpadded blocks; neither
    // System.Security.Cryptography nor BouncyCastle's Sha256Digest provide that, hence the custom core.
    private static class Sha256Core
    {
        public static uint[] InitialHash(bool mode224)
        {
            return (uint[])(mode224 ? Iv224 : Iv256).Clone();
        }

        public static byte[] HashToBytes(uint[] hash, bool mode224)
        {
            var length = mode224 ? 28 : 32;
            var result = new byte[length];
            for(var i = 0; i < length; i++)
            {
                result[i] = (byte)(hash[i / 4] >> (24 - 8 * (i % 4)));
            }
            return result;
        }

        public static void Compress(uint[] hash, byte[] block)
        {
            var w = new uint[64];
            for(var i = 0; i < 16; i++)
            {
                w[i] = BitHelper.ToUInt32(block, i * 4, 4, reverse: false);
            }
            for(var i = 16; i < 64; i++)
            {
                var s0 = RotateRight(w[i - 15], 7) ^ RotateRight(w[i - 15], 18) ^ (w[i - 15] >> 3);
                var s1 = RotateRight(w[i - 2], 17) ^ RotateRight(w[i - 2], 19) ^ (w[i - 2] >> 10);
                w[i] = w[i - 16] + s0 + w[i - 7] + s1;
            }

            uint a = hash[0], b = hash[1], c = hash[2], d = hash[3];
            uint e = hash[4], f = hash[5], g = hash[6], h = hash[7];

            for(var i = 0; i < 64; i++)
            {
                var s1 = RotateRight(e, 6) ^ RotateRight(e, 11) ^ RotateRight(e, 25);
                var ch = (e & f) ^ (~e & g);
                var temp1 = h + s1 + ch + K[i] + w[i];
                var s0 = RotateRight(a, 2) ^ RotateRight(a, 13) ^ RotateRight(a, 22);
                var maj = (a & b) ^ (a & c) ^ (b & c);
                var temp2 = s0 + maj;

                h = g;
                g = f;
                f = e;
                e = d + temp1;
                d = c;
                c = b;
                b = a;
                a = temp1 + temp2;
            }

            hash[0] += a;
            hash[1] += b;
            hash[2] += c;
            hash[3] += d;
            hash[4] += e;
            hash[5] += f;
            hash[6] += g;
            hash[7] += h;
        }

        private static uint RotateRight(uint x, int n)
        {
            return (x >> n) | (x << (32 - n));
        }

        private static readonly uint[] Iv256 =
        {
            0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a,
            0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19,
        };

        private static readonly uint[] Iv224 =
        {
            0xc1059ed8, 0x367cd507, 0x3070dd17, 0xf70e5939,
            0xffc00b31, 0x68581511, 0x64f98fa7, 0xbefa4fa4,
        };

        private static readonly uint[] K =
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
    }

    private enum Registers
    {
        Name = 0x000,
        Version = 0x008,
        Control = 0x010,
        Status = 0x018,
        Block = 0x080,
        Digest = 0x100,

        // Interrupt Register Block
        GlobalIntrEn = 0x800,
        ErrorIntrEn = 0x804,
        NotifIntrEn = 0x808,
        ErrorGlobalIntr = 0x80C,
        NotifGlobalIntr = 0x810,
        ErrorInternalIntr = 0x814,
        NotifInternalIntr = 0x818,
        ErrorIntrTrig = 0x81C,
        NotifIntrTrig = 0x820,
    }
}
