//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 NXP
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Collections.Generic;
using System.Security.Cryptography;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.Crypto;

// This is an implementation of the Caliptra AES engine (OpenTitan AES IP with the Caliptra AES_CLP wrapper):
// https://chipsalliance.github.io/caliptra-web/docs/2.1/hardware/hardware_spec.html#aes
// Register layout follows caliptra-rtl src/aes/data/aes.rdl, the register-level control flow
// (auto-start on the last DATA_IN word, GCM phase state machine, GHASH save/restore,
// big-endian IV[3] in GCM mode) follows the caliptra-sw software emulator (sw-emulator/lib/periph/src/aes.rs).
//
// The effective key is KEY_SHARE0 ^ KEY_SHARE1; masking countermeasures are not modeled.
// Supported modes: ECB, CBC, CTR and GCM with 128, 192 and 256-bit keys. Every operation completes synchronously and
// always starts on the last DATA_IN write; MANUAL_OPERATION and TRIGGER.START are not modeled.
public class Caliptra_AES : BasicDoubleWordPeripheral, IKnownSize
{
    public Caliptra_AES(IMachine machine, Caliptra_KeyVault keyVault = null) : base(machine)
    {
        this.keyVault = keyVault;

        DefineRegisters();
        Reset();
    }

    public override void Reset()
    {
        base.Reset();

        Array.Clear(keyShare0);
        Array.Clear(keyShare1);
        Array.Clear(iv);
        Array.Clear(dataIn);
        Array.Clear(dataOut);
        Array.Clear(dataInWritten);
        ctrlShadowed = 0;
        ctrlGcmShadowed = 0;
        cbcOutputQueue.Clear();
        MarkDataOutRead();
        ResetGhash();
    }

    public long Size => 0x1000;

    private void DefineRegisters()
    {
        Registers.KeyShare0.DefineMany(this, KeyWords, (register, idx) =>
        {
            register.WithValueField(0, 32, FieldMode.Write,
                writeCallback: (_, val) =>
                {
                    keyShare0[idx] = (uint)val;
                    OnKeyChanged();
                },
                name: $"KEY_SHARE0_{idx}");
        });

        Registers.KeyShare1.DefineMany(this, KeyWords, (register, idx) =>
        {
            register.WithValueField(0, 32, FieldMode.Write,
                writeCallback: (_, val) =>
                {
                    keyShare1[idx] = (uint)val;
                    OnKeyChanged();
                },
                name: $"KEY_SHARE1_{idx}");
        });

        Registers.IV.DefineMany(this, BlockWords, (register, idx) =>
        {
            register.WithValueField(0, 32,
                valueProviderCallback: _ => iv[idx],
                writeCallback: (_, val) => WriteIv(idx, (uint)val),
                name: $"IV_{idx}");
        });

        Registers.DataIn.DefineMany(this, BlockWords, (register, idx) =>
        {
            register.WithValueField(0, 32, FieldMode.Write,
                writeCallback: (_, val) => WriteDataIn(idx, (uint)val),
                name: $"DATA_IN_{idx}");
        });

        Registers.DataOut.DefineMany(this, BlockWords, (register, idx) =>
        {
            register.WithValueField(0, 32, FieldMode.Read,
                valueProviderCallback: _ => ReadDataOut(idx),
                name: $"DATA_OUT_{idx}");
        });

        Registers.CtrlShadowed.Define(this)
            .WithValueField(0, 32,
                valueProviderCallback: _ => ctrlShadowed,
                writeCallback: (_, val) => ctrlShadowed = (uint)val,
                name: "CTRL_SHADOWED");

        // Masking PRNG controls are stored but have no effect; reset values follow the OpenTitan AES IP
        Registers.CtrlAuxShadowed.Define(this, 0x1)
            .WithFlag(0, name: "KEY_TOUCH_FORCES_RESEED")
            .WithFlag(1, name: "FORCE_MASKS")
            .WithReservedBits(2, 30);

        Registers.CtrlAuxRegwen.Define(this, 0x1)
            .WithFlag(0, FieldMode.Read | FieldMode.WriteZeroToClear, name: "CTRL_AUX_REGWEN")
            .WithReservedBits(1, 31);

        Registers.Trigger.Define(this)
            .WithFlag(0, FieldMode.Write, name: "START")
            .WithFlag(1, FieldMode.Write,
                writeCallback: (_, val) =>
                {
                    if(val)
                    {
                        ClearKeyIvDataIn();
                    }
                },
                name: "KEY_IV_DATA_IN_CLEAR")
            .WithFlag(2, FieldMode.Write,
                writeCallback: (_, val) =>
                {
                    if(val)
                    {
                        Array.Clear(dataOut);
                    }
                },
                name: "DATA_OUT_CLEAR")
            .WithFlag(3, FieldMode.Write, name: "PRNG_RESEED")
            .WithReservedBits(4, 28);

        // Operations complete synchronously, so the engine is always idle and ready
        Registers.Status.Define(this)
            .WithFlag(0, FieldMode.Read, valueProviderCallback: _ => true, name: "IDLE")
            .WithFlag(1, FieldMode.Read, valueProviderCallback: _ => false, name: "STALL")
            .WithFlag(2, FieldMode.Read, valueProviderCallback: _ => false, name: "OUTPUT_LOST")
            .WithFlag(3, FieldMode.Read, valueProviderCallback: _ => true, name: "OUTPUT_VALID")
            .WithFlag(4, FieldMode.Read, valueProviderCallback: _ => true, name: "INPUT_READY")
            .WithFlag(5, FieldMode.Read, valueProviderCallback: _ => false, name: "ALERT_RECOV_CTRL_UPDATE_ERR")
            .WithFlag(6, FieldMode.Read, valueProviderCallback: _ => false, name: "ALERT_FATAL_FAULT")
            .WithReservedBits(7, 25);

        Registers.CtrlGcmShadowed.Define(this)
            .WithValueField(0, 32,
                valueProviderCallback: _ => ctrlGcmShadowed,
                writeCallback: (_, val) => WriteCtrlGcmShadowed((uint)val),
                name: "CTRL_GCM_SHADOWED");

        Registers.ClpName.DefineMany(this, 2, (register, idx) =>
        {
            register.WithValueField(0, 32, FieldMode.Read,
                valueProviderCallback: _ => (uint)(AesCoreName >> (idx * 32)),
                name: $"NAME_{idx}");
        });

        Registers.ClpVersion.DefineMany(this, 2, (register, idx) =>
        {
            register.WithValueField(0, 32, FieldMode.Read,
                valueProviderCallback: _ => (uint)(AesCoreVersion >> (idx * 32)),
                name: $"VERSION_{idx}");
        });

        // AES_CLP CTRL0: the wrapper byte-swaps DATA_IN and DATA_OUT words when ENDIAN_SWAP is set
        Registers.ClpCtrl0.Define(this)
            .WithFlag(0, out endianSwap, name: "ENDIAN_SWAP")
            .WithReservedBits(1, 31);

        // Seed for the masking PRNG; has no effect on the computed result
        Registers.ClpEntropySeed.DefineMany(this, 9, (register, idx) =>
        {
            register.WithValueField(0, 32, FieldMode.Write, name: $"ENTROPY_IF_SEED_{idx}");
        });

        Registers.ClpKeyVaultReadKeyControl.Define(this)
            .WithFlag(0,
                writeCallback: (_, val) =>
                {
                    if(val)
                    {
                        HandleKeyVaultKeyRead();
                    }
                },
                name: "read_en")
            .WithValueField(1, 5, out kvKeyReadSlot, name: "read_entry")
            .WithReservedBits(6, 26);

        Registers.ClpKeyVaultReadKeyStatus.Define(this)
            .WithFlag(0, FieldMode.Read, valueProviderCallback: _ => true, name: "ready")
            .WithFlag(1, out kvKeyReadValid, FieldMode.Read, name: "valid")
            .WithEnumField(2, 8, out kvKeyReadStatus, FieldMode.Read, name: "error")
            .WithReservedBits(10, 22);

        // Writing the AES output to the KeyVault is not implemented
        Registers.ClpKeyVaultWriteControl.Define(this)
            .WithTaggedFlag("write_en", 0)
            .WithTag("write_entry", 1, 5)
            .WithTag("dest_valid", 6, 9)
            .WithReservedBits(15, 17);

        Registers.ClpKeyVaultWriteStatus.Define(this)
            .WithFlag(0, FieldMode.Read, valueProviderCallback: _ => true, name: "ready")
            .WithTaggedFlag("valid", 1)
            .WithTag("error", 2, 8)
            .WithReservedBits(10, 22);
    }

    private void HandleKeyVaultKeyRead()
    {
        kvKeyReadValid.Value = true;
        if(keyVault == null)
        {
            kvKeyReadStatus.Value = KeyVaultOperationError.ReadFail;
            this.Log(LogLevel.Warning, "No KeyVault connected; reading key from slot {0} failed", kvKeyReadSlot.Value);
            return;
        }
        if(!keyVault.TryGetKey((uint)kvKeyReadSlot.Value, out var key, Caliptra_KeyVault.DestinationCode.AesKey))
        {
            kvKeyReadStatus.Value = KeyVaultOperationError.ReadFail;
            this.Log(LogLevel.Warning, "Reading key from KeyVault slot {0} failed", kvKeyReadSlot.Value);
            return;
        }

        // KeyVault words hold the key big-endian, while KEY_SHARE registers are little-endian
        Array.Clear(keyShare0);
        Array.Clear(keyShare1);
        for(var i = 0; i < Math.Min(key.Length, KeyWords); i++)
        {
            keyShare0[i] = BitHelper.ReverseBytes(key[i]);
        }
        OnKeyChanged();
        kvKeyReadStatus.Value = KeyVaultOperationError.Success;
    }

    private byte[] GetKeyBytes()
    {
        var key = new byte[KeyLengthInWords * 4];
        for(var i = 0; i < KeyLengthInWords; i++)
        {
            BitHelper.GetBytesFromValue(key, i * 4, keyShare0[i] ^ keyShare1[i], 4, reverse: true);
        }
        return key;
    }

    private byte[] GetIvBytes(int words)
    {
        var result = new byte[words * 4];
        for(var i = 0; i < words; i++)
        {
            BitHelper.GetBytesFromValue(result, i * 4, iv[i], 4, reverse: true);
        }
        return result;
    }

    private void OnKeyChanged()
    {
        // As in the reference, a key change in GCM mode restarts GHASH; H is derived lazily on first use
        if(Mode == ModeGcm)
        {
            ResetGhash();
        }
    }

    private void ResetGhash()
    {
        Array.Clear(ghashState);
        ghashKey = null;
    }

    private void WriteIv(int idx, uint value)
    {
        // In GCM mode IV[3] is loaded big-endian and 0 means the first text block counter (2)
        if(Mode == ModeGcm && idx == 3)
        {
            var swapped = BitHelper.ReverseBytes(value);
            iv[3] = swapped == 0 ? 2u : swapped;
            return;
        }
        iv[idx] = value;
    }

    private void ClearKeyIvDataIn()
    {
        // Hardware fills these with pseudo-random data
        Array.Clear(keyShare0);
        Array.Clear(keyShare1);
        Array.Clear(iv);
        Array.Clear(dataIn);
        Array.Clear(dataInWritten);
        ResetGhash();
        cbcOutputQueue.Clear();
        MarkDataOutRead();
    }

    private void MarkDataOutRead()
    {
        for(var i = 0; i < dataOutRead.Length; i++)
        {
            dataOutRead[i] = true;
        }
    }

    // Writing all DATA_IN words starts processing of a block
    private void WriteDataIn(int idx, uint value)
    {
        dataIn[idx] = endianSwap.Value ? BitHelper.ReverseBytes(value) : value;
        dataInWritten[idx] = true;
        if(Array.Exists(dataInWritten, written => !written))
        {
            return;
        }
        Array.Clear(dataInWritten);

        var buffer = new byte[BlockBytes];
        for(var i = 0; i < BlockWords; i++)
        {
            BitHelper.GetBytesFromValue(buffer, i * 4, dataIn[i], 4, reverse: true);
        }

        switch(Mode)
        {
        case ModeEcb:
            UpdateEcb(buffer);
            break;
        case ModeCbc:
            UpdateCbc(buffer);
            break;
        case ModeCtr:
            UpdateCtr(buffer);
            break;
        case ModeGcm:
            HandleGcmDataIn(buffer);
            break;
        default:
            this.Log(LogLevel.Warning, "DATA_IN written with unsupported MODE={0}", Mode);
            break;
        }
    }

    private void UpdateEcb(byte[] block)
    {
        aes.Key = GetKeyBytes();
        SetDataOutWords(IsEncrypt ? aes.EncryptEcb(block, PaddingMode.None) : aes.DecryptEcb(block, PaddingMode.None));
    }

    private void UpdateCbc(byte[] block)
    {
        aes.Key = GetKeyBytes();
        var ivBytes = GetIvBytes(BlockWords);
        var output = IsEncrypt ? aes.EncryptCbc(block, ivBytes, PaddingMode.None) : aes.DecryptCbc(block, ivBytes, PaddingMode.None);
        SetIvBytes(IsEncrypt ? output : block);

        // CBC results become visible on DATA_OUT only after all DATA_OUT registers have been read
        for(var i = 0; i < BlockWords; i++)
        {
            cbcOutputQueue.Enqueue(BitHelper.ToUInt32(output, i * 4, 4, reverse: true));
        }
    }

    private void UpdateCtr(byte[] block)
    {
        var keystream = EncryptBlock(GetKeyBytes(), GetIvBytes(BlockWords));
        var output = new byte[BlockBytes];
        for(var i = 0; i < BlockBytes; i++)
        {
            output[i] = (byte)(block[i] ^ keystream[i]);
        }
        SetDataOutWords(output);
        IncrementCounter();
    }

    private void IncrementCounter()
    {
        // 128-bit big-endian increment of the counter block
        for(var i = BlockWords - 1; i >= 0; i--)
        {
            var swapped = BitHelper.ReverseBytes(iv[i]) + 1;
            iv[i] = BitHelper.ReverseBytes(swapped);
            if(swapped != 0)
            {
                break;
            }
        }
    }

    private void SetIvBytes(byte[] bytes)
    {
        for(var i = 0; i < BlockWords; i++)
        {
            iv[i] = BitHelper.ToUInt32(bytes, i * 4, 4, reverse: true);
        }
    }

    private void SetDataOutWords(byte[] bytes)
    {
        for(var i = 0; i < BlockWords; i++)
        {
            dataOut[i] = BitHelper.ToUInt32(bytes, i * 4, 4, reverse: true);
        }
    }

    private uint ReadDataOut(int idx)
    {
        dataOutRead[idx] = true;
        if(Mode == ModeCbc && !Array.Exists(dataOutRead, read => !read) && cbcOutputQueue.Count >= BlockWords)
        {
            Array.Clear(dataOutRead);
            for(var i = 0; i < BlockWords; i++)
            {
                dataOut[i] = cbcOutputQueue.Dequeue();
            }
        }
        return endianSwap.Value ? BitHelper.ReverseBytes(dataOut[idx]) : dataOut[idx];
    }

    private void WriteCtrlGcmShadowed(uint value)
    {
        ctrlGcmShadowed = value;
        switch(GcmPhase)
        {
        case GcmPhaseInit:
            Array.Clear(dataIn);
            Array.Clear(dataInWritten);
            Array.Clear(dataOut);
            ResetGhash();
            Array.Clear(iv);
            iv[3] = 1;
            break;
        case GcmPhaseSave:
            SetDataOutWords(ghashState);
            break;
        default:
            // RESTORE, AAD, TEXT and TAG phases are driven by DATA_IN writes
            break;
        }
    }

    // In GCM mode DATA_IN carries AAD, text, the GHASH state to restore or the length block,
    // depending on the CTRL_GCM_SHADOWED.PHASE at the time of the write
    private void HandleGcmDataIn(byte[] rawBlock)
    {
        var numValid = (int)GcmNumValidBytes;
        if(numValid == 0 || numValid > BlockBytes)
        {
            numValid = BlockBytes;
        }
        var buffer = new byte[BlockBytes];
        Array.Copy(rawBlock, buffer, numValid);

        if(GcmPhase == GcmPhaseRestore)
        {
            // The whole DATA_IN block is the GHASH state, regardless of NUM_VALID_BYTES
            var state = (byte[])rawBlock.Clone();
            ghashState = Array.TrueForAll(state, b => b == 0) ? (byte[])SentinelState.Clone() : state;
            return;
        }

        var key = GetKeyBytes();
        var gcmIv = GetIvBytes(GcmIvWords);

        switch(GcmPhase)
        {
        case GcmPhaseAad:
            GhashUpdate(buffer);
            break;
        case GcmPhaseText:
        {
            // iv[3] holds the plain block counter; WriteIv already undid the byte swap
            if(iv[3] == 0)
            {
                iv[3] = 2;
            }
            var output = GcmCryptBlock(key, gcmIv, iv[3], buffer);
            SetDataOutWords(output);

            var ghashInput = new byte[BlockBytes];
            Array.Copy(IsEncrypt ? output : buffer, ghashInput, numValid);
            GhashUpdate(ghashInput);

            iv[3] += 1;
            break;
        }
        case GcmPhaseTag:
            GhashUpdate(buffer);
            SetDataOutWords(GhashFinalize(key, gcmIv));
            break;
        }
    }

    private void GhashUpdate(byte[] block)
    {
        ghashKey ??= EncryptBlock(GetKeyBytes(), new byte[BlockBytes]);
        var state = BytesToUInt128BigEndian(ghashState) ^ BytesToUInt128BigEndian(block);
        ghashState = UInt128ToBytesBigEndian(Gf128Multiply(state, BytesToUInt128BigEndian(ghashKey)));
    }

    private byte[] GhashFinalize(byte[] key, byte[] gcmIv)
    {
        var j0 = new byte[BlockBytes];
        Array.Copy(gcmIv, j0, gcmIv.Length);
        j0[15] = 1;
        var tag = BytesToUInt128BigEndian(ghashState) ^ BytesToUInt128BigEndian(EncryptBlock(key, j0));
        return UInt128ToBytesBigEndian(tag);
    }

    // 96-bit IV followed by a 32-bit big-endian counter; 1 is reserved for the tag
    private byte[] GcmCryptBlock(byte[] key, byte[] gcmIv, uint counter, byte[] input)
    {
        var counterBlock = new byte[BlockBytes];
        Array.Copy(gcmIv, counterBlock, gcmIv.Length);
        counterBlock[12] = (byte)(counter >> 24);
        counterBlock[13] = (byte)(counter >> 16);
        counterBlock[14] = (byte)(counter >> 8);
        counterBlock[15] = (byte)counter;

        var keystream = EncryptBlock(key, counterBlock);
        var output = new byte[BlockBytes];
        for(var i = 0; i < BlockBytes; i++)
        {
            output[i] = (byte)(input[i] ^ keystream[i]);
        }
        return output;
    }

    private byte[] EncryptBlock(byte[] key, byte[] block)
    {
        aes.Key = key;
        return aes.EncryptEcb(block, PaddingMode.None);
    }

    private static UInt128 BytesToUInt128BigEndian(byte[] bytes)
    {
        UInt128 result = 0;
        for(var i = 0; i < BlockBytes; i++)
        {
            result = (result << 8) | bytes[i];
        }
        return result;
    }

    private static byte[] UInt128ToBytesBigEndian(UInt128 value)
    {
        var result = new byte[BlockBytes];
        for(var i = BlockBytes - 1; i >= 0; i--)
        {
            result[i] = (byte)(value & 0xFF);
            value >>= 8;
        }
        return result;
    }

    // Multiplication in GF(2^128) as defined for GHASH (NIST SP 800-38D)
    private static UInt128 Gf128Multiply(UInt128 a, UInt128 b)
    {
        UInt128 result = 0;
        for(var i = 0; i < 128; i++)
        {
            if(((b >> (127 - i)) & 1) != 0)
            {
                result ^= a;
            }
            var lsbSet = (a & 1) != 0;
            a >>= 1;
            if(lsbSet)
            {
                a ^= Gf128Polynomial;
            }
        }
        return result;
    }

    private uint Operation => ctrlShadowed & 0x3;

    private uint Mode => (ctrlShadowed >> 2) & 0x3F;

    // Invalid OPERATION values resolve to encryption
    private bool IsEncrypt => Operation != OpDecrypt;

    private int KeyLengthInWords
    {
        get
        {
            var keyLength = (ctrlShadowed >> 8) & 0x7;
            switch(keyLength)
            {
            case KeyLength128:
                return 4;
            case KeyLength192:
                return 6;
            case KeyLength256:
                return 8;
            default:
                this.Log(LogLevel.Warning, "Invalid KEY_LEN value 0x{0:X}, using a 256-bit key", keyLength);
                return 8;
            }
        }
    }

    // Invalid PHASE values resolve to INIT
    private uint GcmPhase
    {
        get
        {
            var phase = ctrlGcmShadowed & 0x3F;
            switch(phase)
            {
            case GcmPhaseInit:
            case GcmPhaseRestore:
            case GcmPhaseAad:
            case GcmPhaseText:
            case GcmPhaseSave:
            case GcmPhaseTag:
                return phase;
            default:
                return GcmPhaseInit;
            }
        }
    }

    private uint GcmNumValidBytes => (ctrlGcmShadowed >> 6) & 0x1F;

    private IValueRegisterField kvKeyReadSlot;
    private IFlagRegisterField kvKeyReadValid;
    private IEnumRegisterField<KeyVaultOperationError> kvKeyReadStatus;
    private IFlagRegisterField endianSwap;

    private uint ctrlShadowed;
    private uint ctrlGcmShadowed;
    // GHASH subkey H, computed from the current key on first use
    private byte[] ghashKey;
    private byte[] ghashState = new byte[BlockBytes];

    private readonly Caliptra_KeyVault keyVault;
    private readonly Aes aes = Aes.Create();
    private readonly uint[] keyShare0 = new uint[KeyWords];
    private readonly uint[] keyShare1 = new uint[KeyWords];
    private readonly uint[] iv = new uint[BlockWords];
    private readonly uint[] dataIn = new uint[BlockWords];
    private readonly uint[] dataOut = new uint[BlockWords];
    private readonly bool[] dataInWritten = new bool[BlockWords];
    private readonly bool[] dataOutRead = new bool[BlockWords];
    private readonly Queue<uint> cbcOutputQueue = new Queue<uint>();

    // Value returned for a restored all-zero GHASH state, as in the caliptra-sw emulator
    private static readonly byte[] SentinelState =
    {
        0xfe, 0xed, 0xfa, 0xce, 0xde, 0xad, 0xbe, 0xef,
        0x0b, 0xad, 0xc0, 0xde, 0xca, 0xfe, 0xba, 0xbe,
    };

    private static readonly UInt128 Gf128Polynomial = ((UInt128)0xE1) << 120;

    private const int KeyWords = 8;
    private const int BlockWords = 4;
    private const int BlockBytes = 16;
    private const int GcmIvWords = 3;

    private const ulong AesCoreName = 0x434C500041455300; // "AES\0" "CLP\0"
    private const ulong AesCoreVersion = 0x1;

    private const uint OpDecrypt = 2;

    private const uint KeyLength128 = 1;
    private const uint KeyLength192 = 2;
    private const uint KeyLength256 = 4;

    private const uint ModeEcb = 1;
    private const uint ModeCbc = 2;
    private const uint ModeCtr = 16;
    private const uint ModeGcm = 32;

    private const uint GcmPhaseInit = 1;
    private const uint GcmPhaseRestore = 2;
    private const uint GcmPhaseAad = 4;
    private const uint GcmPhaseText = 8;
    private const uint GcmPhaseSave = 16;
    private const uint GcmPhaseTag = 32;

    private enum KeyVaultOperationError
    {
        Success,
        ReadFail,
        WriteFail,
    }

    private enum Registers
    {
        KeyShare0 = 0x004,
        KeyShare1 = 0x024,
        IV = 0x044,
        DataIn = 0x054,
        DataOut = 0x064,
        CtrlShadowed = 0x074,
        CtrlAuxShadowed = 0x078,
        CtrlAuxRegwen = 0x07C,
        Trigger = 0x080,
        Status = 0x084,
        CtrlGcmShadowed = 0x088,

        // AES_CLP wrapper registers
        ClpName = 0x800,
        ClpVersion = 0x808,
        ClpEntropySeed = 0x910,
        ClpCtrl0 = 0x934,
        ClpKeyVaultReadKeyControl = 0xA00,
        ClpKeyVaultReadKeyStatus = 0xA04,
        ClpKeyVaultWriteControl = 0xA08,
        ClpKeyVaultWriteStatus = 0xA0C,
    }
}
