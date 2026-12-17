//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 NXP
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.Crypto;

// This is an implementation of: https://chipsalliance.github.io/caliptra-web/docs/2.1/hardware/hardware_spec.html#sha3
// Caliptra reuses the OpenTitan KMAC IP for SHA3 and SHAKE. Register offsets follow caliptra-rtl (src/sha3/rtl/kmac_reg.rdl),
// command semantics follow the caliptra-sw software emulator (sw-emulator/lib/periph/src/hash_sha3.rs).
// Only plain SHA3/SHAKE hashing is modeled; KMAC/cSHAKE, interrupts and alerts are not.
// The STATE window exposes the raw 1600-bit Keccak state, so after CMD_PROCESS the first `rate` bytes hold the digest
// and every CMD_RUN applies one more permutation to squeeze the next `rate` bytes.
// Commands complete synchronously and the message FIFO is always reported as empty.
public class Caliptra_KMAC : BasicDoubleWordPeripheral, IWordPeripheral, IBytePeripheral, IKnownSize
{
    public Caliptra_KMAC(IMachine machine) : base(machine)
    {
        DefineRegisters();
        Reset();
    }

    public override void Reset()
    {
        base.Reset();

        Array.Clear(lanes);
        message.Clear();
        rate = 0;
        idle.Value = true;
    }

    public override void WriteDoubleWord(long offset, uint value)
    {
        if(IsInFifoWindow(offset))
        {
            PushMessage(value, 4);
            return;
        }
        base.WriteDoubleWord(offset, value);
    }

    // Firmware writes the trailing bytes of a message with byte or halfword stores
    public void WriteWord(long offset, ushort value)
    {
        if(IsInFifoWindow(offset))
        {
            PushMessage(value, 2);
            return;
        }
        this.Log(LogLevel.Warning, "Tried to write value 0x{0:X} at offset 0x{1:X}, but word access to registers is not supported", value, offset);
    }

    public void WriteByte(long offset, byte value)
    {
        if(IsInFifoWindow(offset))
        {
            PushMessage(value, 1);
            return;
        }
        this.Log(LogLevel.Warning, "Tried to write value 0x{0:X} at offset 0x{1:X}, but byte access to registers is not supported", value, offset);
    }

    public ushort ReadWord(long offset)
    {
        this.Log(LogLevel.Warning, "Tried to read value at offset 0x{0:X}, but word access to registers is not supported", offset);
        return 0;
    }

    public byte ReadByte(long offset)
    {
        this.Log(LogLevel.Warning, "Tried to read value at offset 0x{0:X}, but byte access to registers is not supported", offset);
        return 0;
    }

    public long Size => 0x1000;

    private static bool IsInFifoWindow(long offset)
    {
        return offset >= (long)Registers.MessageFifo && offset < (long)Registers.MessageFifo + MessageFifoWindowSizeInBytes;
    }

    private static int GetRateInBytes(KeccakMode mode, KeccakStrength strength)
    {
        switch(mode)
        {
        case KeccakMode.Sha3:
            switch(strength)
            {
            case KeccakStrength.L224:
                return 1152 / 8;
            case KeccakStrength.L256:
                return 1088 / 8;
            case KeccakStrength.L384:
                return 832 / 8;
            case KeccakStrength.L512:
                return 576 / 8;
            }
            break;
        case KeccakMode.Shake:
            switch(strength)
            {
            case KeccakStrength.L128:
                return 1344 / 8;
            case KeccakStrength.L256:
                return 1088 / 8;
            }
            break;
        }
        return 0;
    }

    private void DefineRegisters()
    {
        Registers.InterruptState.Define(this)
            .WithTaggedFlag("kmac_done", 0)
            .WithTaggedFlag("fifo_empty", 1)
            .WithTaggedFlag("kmac_err", 2)
            .WithReservedBits(3, 29);

        Registers.InterruptEnable.Define(this)
            .WithTaggedFlag("kmac_done", 0)
            .WithTaggedFlag("fifo_empty", 1)
            .WithTaggedFlag("kmac_err", 2)
            .WithReservedBits(3, 29);

        Registers.InterruptTest.Define(this)
            .WithTaggedFlag("kmac_done", 0)
            .WithTaggedFlag("fifo_empty", 1)
            .WithTaggedFlag("kmac_err", 2)
            .WithReservedBits(3, 29);

        Registers.AlertTest.Define(this)
            .WithTaggedFlag("recov_operation_err", 0)
            .WithTaggedFlag("fatal_fault_err", 1)
            .WithReservedBits(2, 30);

        // Write protection of CFG_SHADOWED is not modeled
        Registers.ConfigurationWriteEnable.Define(this)
            .WithFlag(0, FieldMode.Read, valueProviderCallback: _ => true, name: "en")
            .WithReservedBits(1, 31);

        // Shadow register redundancy is not modeled, a single write takes effect
        Registers.ConfigurationShadowed.Define(this)
            .WithReservedBits(0, 1)
            .WithEnumField(1, 3, out strength, name: "kstrength")
            .WithEnumField(4, 2, out mode, name: "mode")
            .WithReservedBits(6, 2)
            .WithFlag(8, out messageBigEndian, name: "msg_endianness")
            .WithFlag(9, out stateBigEndian, name: "state_endianness")
            .WithReservedBits(10, 22);

        Registers.Command.Define(this)
            .WithEnumField<DoubleWordRegister, Command>(0, 6, FieldMode.Write, writeCallback: (_, cmd) => HandleCommand(cmd), name: "cmd")
            .WithReservedBits(6, 4)
            .WithFlag(10, FieldMode.Write, writeCallback: (_, val) => { if(val) errorCode.Value = 0; }, name: "err_processed")
            .WithReservedBits(11, 21);

        Registers.Status.Define(this)
            .WithFlag(0, out idle, FieldMode.Read, name: "sha3_idle")
            .WithFlag(1, out absorb, FieldMode.Read, name: "sha3_absorb")
            .WithFlag(2, out squeeze, FieldMode.Read, name: "sha3_squeeze")
            .WithReservedBits(3, 5)
            .WithValueField(8, 5, FieldMode.Read, valueProviderCallback: _ => 0, name: "fifo_depth")
            .WithReservedBits(13, 1)
            .WithFlag(14, FieldMode.Read, valueProviderCallback: _ => true, name: "fifo_empty")
            .WithFlag(15, FieldMode.Read, valueProviderCallback: _ => false, name: "fifo_full")
            .WithFlag(16, FieldMode.Read, valueProviderCallback: _ => false, name: "alert_fatal_fault")
            .WithFlag(17, FieldMode.Read, valueProviderCallback: _ => false, name: "alert_recov_ctrl_update_err")
            .WithReservedBits(18, 14);

        // cSHAKE prefix is accepted but not used
        Registers.Prefix.DefineMany(this, PrefixCount, (register, idx) =>
        {
            register.WithValueField(0, 32, name: $"PREFIX_{idx}");
        });

        Registers.ErrorCode.Define(this)
            .WithValueField(0, 32, out errorCode, FieldMode.Read, name: "err_code");

        // The STATE window is 256 bytes but the Keccak state is only 200 bytes
        Registers.State.DefineMany(this, StateWindowSizeInBytes / 4, (register, idx) =>
        {
            register.WithValueField(0, 32, FieldMode.Read, valueProviderCallback: _ => ReadStateWord(idx * 4), name: $"STATE_{idx}");
        });
    }

    private void PushMessage(uint value, int width)
    {
        // MSG_ENDIANNESS swaps the bytes within each word or halfword written to the FIFO
        message.AddRange(BitHelper.GetBytesFromValue(value, width, reverse: !messageBigEndian.Value));
    }

    private uint ReadStateWord(int offset)
    {
        if(offset + 4 > StateSizeInBytes)
        {
            return 0;
        }
        // The state is a little-endian byte stream of the 25 lanes; STATE_ENDIANNESS selects how it is packed into words
        var lane = lanes[offset / 8] >> (8 * (offset % 8));
        var bytes = BitHelper.GetBytesFromValue((uint)lane, 4, reverse: true);
        return BitHelper.ToUInt32(bytes, 0, 4, reverse: !stateBigEndian.Value);
    }

    private void HandleCommand(Command command)
    {
        switch(command)
        {
        case Command.None:
            break;
        case Command.Start:
            rate = GetRateInBytes(mode.Value, strength.Value);
            if(rate == 0)
            {
                this.Log(LogLevel.Warning, "Unsupported mode/strength combination (mode: {0}, strength: {1}), ignoring CMD_START", mode.Value, strength.Value);
                errorCode.Value = ErrorUnexpectedModeStrength;
                break;
            }
            message.Clear();
            Array.Clear(lanes);
            idle.Value = false;
            absorb.Value = true;
            squeeze.Value = false;
            break;
        case Command.Process:
            if(!absorb.Value)
            {
                this.Log(LogLevel.Warning, "CMD_PROCESS issued outside of the absorb phase, ignoring");
                break;
            }
            absorb.Value = false;
            squeeze.Value = true;
            Keccak.Absorb(lanes, message.ToArray(), rate, mode.Value == KeccakMode.Shake ? ShakeDomainSuffix : Sha3DomainSuffix);
            message.Clear();
            break;
        case Command.Run:
            if(!squeeze.Value)
            {
                this.Log(LogLevel.Warning, "CMD_RUN issued outside of the squeeze phase, ignoring");
                break;
            }
            Keccak.Permute(lanes);
            break;
        case Command.Done:
            idle.Value = true;
            absorb.Value = false;
            squeeze.Value = false;
            Array.Clear(lanes);
            break;
        default:
            this.Log(LogLevel.Warning, "Unknown command: 0x{0:X}", (uint)command);
            break;
        }
    }

    private IEnumRegisterField<KeccakMode> mode;
    private IEnumRegisterField<KeccakStrength> strength;
    private IFlagRegisterField messageBigEndian;
    private IFlagRegisterField stateBigEndian;
    private IFlagRegisterField idle;
    private IFlagRegisterField absorb;
    private IFlagRegisterField squeeze;
    private IValueRegisterField errorCode;
    private int rate;

    private readonly ulong[] lanes = new ulong[StateSizeInBytes / 8];
    private readonly List<byte> message = new List<byte>();

    private const int StateSizeInBytes = 200;
    private const int StateWindowSizeInBytes = 0x100;
    private const int MessageFifoWindowSizeInBytes = 0x800;
    private const int PrefixCount = 11;
    private const byte Sha3DomainSuffix = 0x06;
    private const byte ShakeDomainSuffix = 0x1F;
    // ERR_CODE layout is {code[31:24], info[23:0]}; 0x06 is ErrUnexpectedModeStrength
    private const uint ErrorUnexpectedModeStrength = 0x06u << 24;

    // Keccak-p[1600,24] sponge (FIPS 202) with a byte-aligned rate. A custom implementation is used instead of
    // BouncyCastle, because the hardware exposes the raw Keccak state rather than just the squeezed output.
    private static class Keccak
    {
        public static void Absorb(ulong[] lanes, byte[] message, int rateInBytes, byte domainSuffix)
        {
            // pad10*1 with the domain suffix folded into the first padding byte
            var paddingLength = rateInBytes - (message.Length % rateInBytes);
            var padded = new byte[message.Length + paddingLength];
            Array.Copy(message, padded, message.Length);
            padded[message.Length] ^= domainSuffix;
            padded[padded.Length - 1] ^= 0x80;

            for(var offset = 0; offset < padded.Length; offset += rateInBytes)
            {
                for(var i = 0; i < rateInBytes / 8; i++)
                {
                    lanes[i] ^= BitHelper.ToUInt64(padded, offset + i * 8, 8, reverse: true);
                }
                Permute(lanes);
            }
        }

        public static void Permute(ulong[] a)
        {
            var c = new ulong[5];
            var d = new ulong[5];
            var b = new ulong[25];
            for(var round = 0; round < 24; round++)
            {
                // Theta
                for(var x = 0; x < 5; x++)
                {
                    c[x] = a[x] ^ a[x + 5] ^ a[x + 10] ^ a[x + 15] ^ a[x + 20];
                }
                for(var x = 0; x < 5; x++)
                {
                    d[x] = c[(x + 4) % 5] ^ RotateLeft(c[(x + 1) % 5], 1);
                }
                for(var x = 0; x < 5; x++)
                {
                    for(var y = 0; y < 5; y++)
                    {
                        a[x + 5 * y] ^= d[x];
                    }
                }

                // Rho and Pi
                for(var x = 0; x < 5; x++)
                {
                    for(var y = 0; y < 5; y++)
                    {
                        b[y + 5 * ((2 * x + 3 * y) % 5)] = RotateLeft(a[x + 5 * y], RotationOffsets[x + 5 * y]);
                    }
                }

                // Chi
                for(var x = 0; x < 5; x++)
                {
                    for(var y = 0; y < 5; y++)
                    {
                        a[x + 5 * y] = b[x + 5 * y] ^ (~b[(x + 1) % 5 + 5 * y] & b[(x + 2) % 5 + 5 * y]);
                    }
                }

                // Iota
                a[0] ^= RoundConstants[round];
            }
        }

        private static ulong RotateLeft(ulong x, int n)
        {
            n &= 63;
            return n == 0 ? x : (x << n) | (x >> (64 - n));
        }

        private static readonly int[] RotationOffsets =
        {
            0, 1, 62, 28, 27,
            36, 44, 6, 55, 20,
            3, 10, 43, 25, 39,
            41, 45, 15, 21, 8,
            18, 2, 61, 56, 14,
        };

        private static readonly ulong[] RoundConstants =
        {
            0x0000000000000001, 0x0000000000008082, 0x800000000000808A, 0x8000000080008000,
            0x000000000000808B, 0x0000000080000001, 0x8000000080008081, 0x8000000000008009,
            0x000000000000008A, 0x0000000000000088, 0x0000000080008009, 0x000000008000000A,
            0x000000008000808B, 0x800000000000008B, 0x8000000000008089, 0x8000000000008003,
            0x8000000000008002, 0x8000000000000080, 0x000000000000800A, 0x800000008000000A,
            0x8000000080008081, 0x8000000000008080, 0x0000000080000001, 0x8000000080008008,
        };
    }

    private enum KeccakMode
    {
        Sha3 = 0x0,
        Shake = 0x2,
        CShake = 0x3,
    }

    private enum KeccakStrength
    {
        L128 = 0x0,
        L224 = 0x1,
        L256 = 0x2,
        L384 = 0x3,
        L512 = 0x4,
    }

    private enum Command
    {
        None = 0x00,
        Start = 0x1D,
        Process = 0x2E,
        Run = 0x31,
        Done = 0x16,
    }

    private enum Registers
    {
        InterruptState = 0x000,
        InterruptEnable = 0x004,
        InterruptTest = 0x008,
        AlertTest = 0x00C,
        ConfigurationWriteEnable = 0x010,
        ConfigurationShadowed = 0x014,
        Command = 0x018,
        Status = 0x01C,
        Prefix = 0x020,
        ErrorCode = 0x04C,
        State = 0x400,
        MessageFifo = 0x800,
    }
}
