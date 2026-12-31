//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 NXP
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Utilities;

using Range = Antmicro.Renode.Core.Range;

namespace Antmicro.Renode.Peripherals.Miscellaneous;

// Caliptra Subsystem OTP fuse controller (otp_ctrl), as seen by the MCU.
// Register layout follows caliptra-mcu-sw registers/generated-firmware/src/otp_ctrl.rs,
// behaviour follows caliptra-mcu-sw emulator/periph/src/otp.rs.
//
// Only the Direct Access Interface (DAI) is modeled, which is what the MCU ROM
// uses (romtime/src/otp.rs). Commands complete synchronously, so DAI_IDLE always
// reads 1. Each fuse address belongs either to a 32-bit or to a 64-bit access
// granule. A 32-bit access uses WDATA_0/RDATA_0 only (RDATA_1 reads 0), a 64-bit
// access is aligned down to 8 bytes and uses both data registers. Writes OR bits
// in (OTP can only burn 0 -> 1); a write that would clear a burned bit is refused
// with DAI_ERROR and ERR_CODE_0 = MacroWriteBlankError, as in the reference.
// The address register, and after a write the write data registers, are cleared
// once a command completes. A command addressing past the end of the fuse array
// fails with DAI_ERROR and ERR_CODE_0 = AccessError (the reference instead drops
// such address writes, leaving the previous address in place).
//
// The 64-bit granule regions are given by `wideGranuleRanges`, a comma separated
// list of `offset:size` pairs (e.g. "0x48:0x50,0x98:0x18"). By default the
// caliptra-ss fuse map is used: secret partitions, partition digests and the
// trailing zeroization markers of the zeroizable non-secret partitions.
//
// The fuse array is a flat byte image of the OTP partitions, by default sized
// to the end of the LIFE_CYCLE partition. It starts blank and survives resets.
//
// Not modeled: secret partition scrambling, partition digests (DIGEST commands
// are accepted and ignored, digest registers read 0), read locks, the background
// integrity and consistency checks (their configuration registers are kept, but
// no check ever runs) and interrupts.
public class Caliptra_OTP_Controller : BasicDoubleWordPeripheral, IKnownSize
{
    public Caliptra_OTP_Controller(IMachine machine, int fuseArraySize = DefaultFuseArraySize, string wideGranuleRanges = null) : base(machine)
    {
        if(fuseArraySize <= 0 || fuseArraySize % 8 != 0 || fuseArraySize > MaxFuseArraySize)
        {
            throw new ConstructionException($"fuseArraySize must be a positive multiple of 8 no larger than 0x{MaxFuseArraySize:X}, got 0x{fuseArraySize:X}");
        }
        fuses = new byte[fuseArraySize];
        wideGranules = wideGranuleRanges == null ? DefaultWideGranules : ParseRanges(wideGranuleRanges);
        DefineRegisters();
        Reset();
    }

    public override void Reset()
    {
        base.Reset();
        // The fuse array is non-volatile, so it is not cleared here.
    }

    // Replaces the start of the fuse array with the contents of a raw binary file.
    public void LoadImage(string path)
    {
        byte[] data;
        try
        {
            data = File.ReadAllBytes(path);
        }
        catch(Exception e)
        {
            throw new RecoverableException($"Cannot read OTP image {path}: {e.Message}");
        }
        if(data.Length > fuses.Length)
        {
            throw new RecoverableException($"OTP image {path} is {data.Length} bytes, larger than the {fuses.Length}-byte fuse array");
        }
        Array.Clear(fuses, 0, fuses.Length);
        Array.Copy(data, fuses, data.Length);
        this.InfoLog("Loaded {0} bytes of OTP from {1}", data.Length, path);
    }

    // Dumps the whole fuse array to a raw binary file, in the LoadImage format.
    public void SaveImage(string path)
    {
        try
        {
            File.WriteAllBytes(path, fuses);
        }
        catch(Exception e)
        {
            throw new RecoverableException($"Cannot write OTP image {path}: {e.Message}");
        }
    }

    public uint ReadFuseWord(uint byteAddress)
    {
        CheckFuseAddress(byteAddress);
        return GetWord(byteAddress & ~3u);
    }

    // Backdoor access for provisioning from scripts: the word is replaced as-is,
    // without the DAI blank check, so it can also clear burned bits.
    public void WriteFuseWord(uint byteAddress, uint value)
    {
        CheckFuseAddress(byteAddress);
        SetWord(byteAddress & ~3u, value);
    }

    public long Size => 0x1000;

    private void DefineRegisters()
    {
        Registers.InterruptState.Define(this)
            .WithFlag(0, FieldMode.Read | FieldMode.WriteOneToClear, name: "OTP_OPERATION_DONE")
            .WithFlag(1, FieldMode.Read | FieldMode.WriteOneToClear, name: "OTP_ERROR")
            .WithReservedBits(2, 30);

        Registers.InterruptEnable.Define(this)
            .WithFlag(0, name: "OTP_OPERATION_DONE")
            .WithFlag(1, name: "OTP_ERROR")
            .WithReservedBits(2, 30);

        Registers.InterruptTest.Define(this)
            .WithFlag(0, FieldMode.Write, name: "OTP_OPERATION_DONE")
            .WithFlag(1, FieldMode.Write, name: "OTP_ERROR")
            .WithReservedBits(2, 30);

        Registers.AlertTest.Define(this)
            .WithValueField(0, 32, FieldMode.Write, name: "ALERT_TEST");

        Registers.Status.Define(this)
            .WithReservedBits(0, 24)
            .WithFlag(24, out daiError, FieldMode.Read, name: "DAI_ERROR")
            .WithReservedBits(25, 5)
            .WithFlag(30, FieldMode.Read, valueProviderCallback: _ => true, name: "DAI_IDLE")
            .WithFlag(31, FieldMode.Read, valueProviderCallback: _ => false, name: "CHECK_PENDING");

        // Only the DAI error code is ever set; it is reported in ERR_CODE_0 as in the reference.
        Registers.ErrorCode0.DefineMany(this, ErrorCodeCount, (register, idx) =>
        {
            if(idx == 0)
            {
                register.WithEnumField(0, 3, out daiErrorCode, FieldMode.Read, name: "ERR_CODE");
            }
            else
            {
                register.WithTag("ERR_CODE", 0, 3);
            }
            register.WithReservedBits(3, 29);
        }, name: "ERR_CODE");

        Registers.DirectAccessRegwen.Define(this, 0x1)
            .WithFlag(0, out directAccessEnabled, FieldMode.Read | FieldMode.WriteZeroToClear, name: "REGWEN")
            .WithReservedBits(1, 31);

        Registers.DirectAccessCommand.Define(this)
            .WithValueField(0, 3, FieldMode.Write, writeCallback: (_, value) => ExecuteCommand((uint)value), name: "CMD")
            .WithReservedBits(3, 29);

        Registers.DirectAccessAddress.Define(this)
            .WithValueField(0, 12, out directAccessAddress, writeCallback: (previous, value) => DirectAccessWriteGuard(directAccessAddress, previous, value), name: "ADDRESS")
            .WithReservedBits(12, 20);

        Registers.DirectAccessWriteData0.Define(this)
            .WithValueField(0, 32, out writeData0, writeCallback: (previous, value) => DirectAccessWriteGuard(writeData0, previous, value), name: "WDATA_0");

        Registers.DirectAccessWriteData1.Define(this)
            .WithValueField(0, 32, out writeData1, writeCallback: (previous, value) => DirectAccessWriteGuard(writeData1, previous, value), name: "WDATA_1");

        Registers.DirectAccessReadData0.Define(this)
            .WithValueField(0, 32, out readData0, FieldMode.Read, name: "RDATA_0");

        Registers.DirectAccessReadData1.Define(this)
            .WithValueField(0, 32, out readData1, FieldMode.Read, name: "RDATA_1");

        Registers.CheckTriggerRegwen.Define(this, 0x1)
            .WithFlag(0, FieldMode.Read | FieldMode.WriteZeroToClear, name: "REGWEN")
            .WithReservedBits(1, 31);

        Registers.CheckTrigger.Define(this)
            .WithFlag(0, FieldMode.Write, writeCallback: (_, value) => { if(value) this.DebugLog("Integrity check trigger ignored, checks are not modeled"); }, name: "INTEGRITY")
            .WithFlag(1, FieldMode.Write, writeCallback: (_, value) => { if(value) this.DebugLog("Consistency check trigger ignored, checks are not modeled"); }, name: "CONSISTENCY")
            .WithReservedBits(2, 30);

        Registers.CheckRegwen.Define(this, 0x1)
            .WithFlag(0, out checkConfigurationEnabled, FieldMode.Read | FieldMode.WriteZeroToClear, name: "REGWEN")
            .WithReservedBits(1, 31);

        Registers.CheckTimeout.Define(this)
            .WithValueField(0, 32, out checkTimeout, writeCallback: (previous, value) => CheckConfigurationWriteGuard(checkTimeout, previous, value), name: "CHECK_TIMEOUT");

        Registers.IntegrityCheckPeriod.Define(this)
            .WithValueField(0, 32, out integrityCheckPeriod, writeCallback: (previous, value) => CheckConfigurationWriteGuard(integrityCheckPeriod, previous, value), name: "INTEGRITY_CHECK_PERIOD");

        Registers.ConsistencyCheckPeriod.Define(this)
            .WithValueField(0, 32, out consistencyCheckPeriod, writeCallback: (previous, value) => CheckConfigurationWriteGuard(consistencyCheckPeriod, previous, value), name: "CONSISTENCY_CHECK_PERIOD");

        // Software read locks of the non-secret partitions; stored, but not enforced.
        Registers.SwManufPartitionReadLock.DefineMany(this, ReadLockCount, (register, idx) =>
        {
            register
                .WithFlag(0, FieldMode.Read | FieldMode.WriteZeroToClear, name: "READ_LOCK")
                .WithReservedBits(1, 31);
        }, resetValue: 0x1, name: "READ_LOCK");

        Registers.VendorPkHashVolatileLock.Define(this)
            .WithValueField(0, 32, name: "VENDOR_PK_HASH_VOLATILE_LOCK");

        Registers.RatchetSeedVolatileLock.Define(this)
            .WithValueField(0, 32, name: "RATCHET_SEED_VOLATILE_LOCK");

        Registers.PartitionDigest0.DefineMany(this, PartitionDigestRegisterCount, (register, idx) =>
        {
            register.WithValueField(0, 32, FieldMode.Read, valueProviderCallback: _ => 0, name: "DIGEST");
        }, name: "DIGEST");

        // Vendor-specific macro configuration, kept as plain storage.
        Registers.Csr0.DefineMany(this, CsrCount, (register, idx) =>
        {
            register.WithValueField(0, 32, idx == CsrCount - 1 ? FieldMode.Read : FieldMode.Read | FieldMode.Write, name: "CSR");
        }, name: "CSR");
    }

    private void DirectAccessWriteGuard(IValueRegisterField field, ulong previous, ulong value)
    {
        if(!directAccessEnabled.Value)
        {
            this.WarningLog("DAI register write 0x{0:X} ignored, DIRECT_ACCESS_REGWEN is cleared", value);
            field.Value = previous;
        }
    }

    private void CheckConfigurationWriteGuard(IValueRegisterField field, ulong previous, ulong value)
    {
        if(!checkConfigurationEnabled.Value)
        {
            this.WarningLog("Check configuration write 0x{0:X} ignored, CHECK_REGWEN is cleared", value);
            field.Value = previous;
        }
    }

    private void ExecuteCommand(uint command)
    {
        if(!directAccessEnabled.Value)
        {
            this.WarningLog("DAI command 0x{0:X} ignored, DIRECT_ACCESS_REGWEN is cleared", command);
            return;
        }
        if(command == 0)
        {
            return;
        }
        if((command & (command - 1)) != 0)
        {
            // As in the reference, a command with more than one bit set is dropped.
            this.WarningLog("DAI command 0x{0:X} ignored, only one of RD, WR and DIGEST may be set", command);
            return;
        }

        daiError.Value = false;
        daiErrorCode.Value = ErrorCode.NoError;
        var rawAddress = (uint)directAccessAddress.Value;
        var wide = IsWideGranule(rawAddress);
        var address = rawAddress & (wide ? ~7u : ~3u);
        if((ulong)address + (wide ? 8u : 4u) > (ulong)fuses.Length)
        {
            this.WarningLog("DAI access at 0x{0:X} outside the {1}-byte fuse array", rawAddress, fuses.Length);
            SetError(ErrorCode.AccessError);
        }
        else if(command == CommandRead)
        {
            readData0.Value = GetWord(address);
            readData1.Value = wide ? GetWord(address + 4) : 0;
            this.NoisyLog("DAI read 0x{0:X} -> 0x{1:X8} 0x{2:X8}", address, readData0.Value, readData1.Value);
        }
        else if(command == CommandWrite)
        {
            if(!Burn(address, wide))
            {
                SetError(ErrorCode.MacroWriteBlankError);
            }
        }
        else
        {
            this.DebugLog("DAI digest command for 0x{0:X} ignored, digests are not modeled", rawAddress);
        }

        directAccessAddress.Value = 0;
        if(command == CommandWrite)
        {
            writeData0.Value = 0;
            writeData1.Value = 0;
        }
    }

    private bool Burn(uint address, bool wide)
    {
        var low = (uint)writeData0.Value;
        var high = (uint)writeData1.Value;
        if(!CanBurn(address, low) || (wide && !CanBurn(address + 4, high)))
        {
            return false;
        }
        SetWord(address, GetWord(address) | low);
        if(wide)
        {
            SetWord(address + 4, GetWord(address + 4) | high);
        }
        return true;
    }

    private bool CanBurn(uint address, uint value)
    {
        var current = GetWord(address);
        if((current & value) != current)
        {
            this.WarningLog("DAI write 0x{0:X8} to 0x{1:X} would clear burned bits (0x{2:X8})", value, address, current);
            return false;
        }
        return true;
    }

    private void SetError(ErrorCode code)
    {
        daiError.Value = true;
        daiErrorCode.Value = code;
    }

    private bool IsWideGranule(uint address)
    {
        foreach(var range in wideGranules)
        {
            if(range.Contains(address))
            {
                return true;
            }
        }
        return false;
    }

    private void CheckFuseAddress(uint byteAddress)
    {
        if((ulong)(byteAddress & ~3u) + 4 > (ulong)fuses.Length)
        {
            throw new RecoverableException($"Fuse address 0x{byteAddress:X} is outside the {fuses.Length}-byte fuse array");
        }
    }

    private uint GetWord(uint address)
    {
        return BitHelper.ToUInt32(fuses, (int)address, 4, reverse: true);
    }

    private void SetWord(uint address, uint value)
    {
        BitHelper.GetBytesFromValue(fuses, (int)address, value, 4, reverse: true);
    }

    private static Range[] ParseRanges(string description)
    {
        var ranges = new List<Range>();
        foreach(var entry in description.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = entry.Split(':');
            if(parts.Length != 2 || !TryParseNumber(parts[0], out var start) || !TryParseNumber(parts[1], out var size)
                || start % 8 != 0 || size == 0 || size % 8 != 0)
            {
                throw new ConstructionException($"Invalid 64-bit granule range '{entry.Trim()}', expected 8-byte aligned offset:size");
            }
            ranges.Add(new Range(start, size));
        }
        return ranges.ToArray();
    }

    private static bool TryParseNumber(string text, out ulong value)
    {
        text = text.Trim();
        if(text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return ulong.TryParse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }
        return ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private IFlagRegisterField daiError;
    private IEnumRegisterField<ErrorCode> daiErrorCode;
    private IFlagRegisterField directAccessEnabled;
    private IFlagRegisterField checkConfigurationEnabled;
    private IValueRegisterField directAccessAddress;
    private IValueRegisterField writeData0;
    private IValueRegisterField writeData1;
    private IValueRegisterField readData0;
    private IValueRegisterField readData1;
    private IValueRegisterField checkTimeout;
    private IValueRegisterField integrityCheckPeriod;
    private IValueRegisterField consistencyCheckPeriod;

    private readonly byte[] fuses;
    private readonly Range[] wideGranules;

    // 64-bit granule regions of the caliptra-ss fuse map (caliptra-mcu-sw
    // registers/generated-firmware/src/fuses.rs).
    private static readonly Range[] DefaultWideGranules =
    {
        // SW_TEST_UNLOCK_PARTITION digest
        new Range(0x040, 0x8),
        // SECRET_MANUF_PARTITION and SECRET_PROD_PARTITION_0..3
        new Range(0x048, 0x50),
        new Range(0x098, 0x18),
        new Range(0x0B0, 0x18),
        new Range(0x0C8, 0x18),
        new Range(0x0E0, 0x18),
        // SW_MANUF_PARTITION digest
        new Range(0x2F8, 0x8),
        // SECRET_LC_TRANSITION_PARTITION
        new Range(0x300, 0xB8),
        // VENDOR_TEST, VENDOR_HASHES_MANUF, VENDOR_HASHES_PROD and VENDOR_REVOCATIONS_PROD digests
        new Range(0x418, 0x8),
        new Range(0x458, 0x8),
        new Range(0x7B8, 0x8),
        new Range(0x890, 0x8),
        // VENDOR_SECRET_PROD_PARTITION
        new Range(0x898, 0x210),
        // VENDOR_NON_SECRET_PROD_PARTITION digest
        new Range(0xCA8, 0x8),
        // CPTRA_SS_LOCK_HEK_PROD_0..7 digests and zeroization markers
        new Range(0xCD0, 0x10),
        new Range(0xD00, 0x10),
        new Range(0xD30, 0x10),
        new Range(0xD60, 0x10),
        new Range(0xD90, 0x10),
        new Range(0xDC0, 0x10),
        new Range(0xDF0, 0x10),
        new Range(0xE20, 0x10),
    };

    // End of the LIFE_CYCLE partition (offset 0xE30, size 0x58).
    private const int DefaultFuseArraySize = 0xE30 + 0x58;
    // DIRECT_ACCESS_ADDRESS is 12 bits wide.
    private const int MaxFuseArraySize = 0x1000;

    private const uint CommandRead = 0x1;
    private const uint CommandWrite = 0x2;

    private const uint ErrorCodeCount = 26;
    private const uint ReadLockCount = 15;
    private const uint PartitionDigestRegisterCount = 44;
    private const uint CsrCount = 8;

    private enum ErrorCode
    {
        NoError = 0,
        MacroError = 1,
        MacroEccCorrError = 2,
        MacroEccUncorrError = 3,
        MacroWriteBlankError = 4,
        AccessError = 5,
        CheckFailError = 6,
        FsmStateError = 7,
    }

    private enum Registers
    {
        InterruptState = 0x00,
        InterruptEnable = 0x04,
        InterruptTest = 0x08,
        AlertTest = 0x0C,
        Status = 0x10,
        ErrorCode0 = 0x14,
        DirectAccessRegwen = 0x7C,
        DirectAccessCommand = 0x80,
        DirectAccessAddress = 0x84,
        DirectAccessWriteData0 = 0x88,
        DirectAccessWriteData1 = 0x8C,
        DirectAccessReadData0 = 0x90,
        DirectAccessReadData1 = 0x94,
        CheckTriggerRegwen = 0x98,
        CheckTrigger = 0x9C,
        CheckRegwen = 0xA0,
        CheckTimeout = 0xA4,
        IntegrityCheckPeriod = 0xA8,
        ConsistencyCheckPeriod = 0xAC,
        SwManufPartitionReadLock = 0xB0,
        VendorPkHashVolatileLock = 0xEC,
        RatchetSeedVolatileLock = 0xF0,
        PartitionDigest0 = 0xF4,
        Csr0 = 0x1A4,
    }
}
