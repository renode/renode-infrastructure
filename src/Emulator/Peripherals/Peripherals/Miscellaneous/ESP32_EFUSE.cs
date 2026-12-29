//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.IO;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // The eFuse controller of the ESP32 (the TRM's "eFuse Controller" chapter). The ESP32-S2 and ESP32-S3 have another
    // register layout and are not supported.
    //
    // The fuses are four blocks: BLK0 of 7 words (MAC address, chip revision, flash pins, ...) and BLK1..BLK3 of 8
    // words. LoadImage reads them from a 124-byte file in that order, the layout of the eFuse image of Espressif's QEMU.
    // They live as long as the emulation: neither a reset nor a program changes the file.
    //
    // The RDATA registers show the fuses as of the last read operation, and a reset does one. CMD READ_CMD and PGM_CMD
    // take effect at once and set READ_DONE_INT_RAW and PGM_DONE_INT_RAW; a write with both programs, then reads.
    // CMD reads the command back once, then 0: the ROM's reset handler (_reload_efuses_and_check) resets the chip
    // unless the first read after the command sees it still running. Programming ORs the WDATA registers into the
    // fuses, whatever OP_CODE and the coding scheme. INT_ST is INT_RAW masked with INT_ENA; there is no interrupt line.
    // The other registers are storage at the reset values of ESP-IDF's soc/efuse_reg.h; STATUS and DEC_STATUS read 0,
    // DATE reads 0x16042600 and ignores writes.
    [AllowedTranslations(AllowedTranslation.ByteToDoubleWord | AllowedTranslation.WordToDoubleWord)]
    public class ESP32_EFUSE : BasicDoubleWordPeripheral, IKnownSize
    {
        public ESP32_EFUSE(IMachine machine, ESP32Generation generation = ESP32Generation.ESP32) : base(machine)
        {
            if(generation != ESP32Generation.ESP32)
            {
                throw new ConstructionException(
                    $"{generation} is not supported by this model: its eFuse controller has another register layout");
            }
            DefineRegisters();
        }

        public override void Reset()
        {
            base.Reset();
            Array.Copy(fuses, readData, Words);
        }

        // The fuses from an image of BLK0..BLK3, 31 little-endian words, which the RDATA registers show at once
        public void LoadImage(ReadFilePath path)
        {
            var bytes = File.ReadAllBytes(path);
            if(bytes.Length != Words * 4)
            {
                throw new RecoverableException($"eFuse image {path}: {bytes.Length} bytes, expected {Words * 4}");
            }
            for(var i = 0; i < Words; i++)
            {
                fuses[i] = BitConverter.ToUInt32(bytes, i * 4);
            }
            Array.Copy(fuses, readData, Words);
        }

        public long Size => 0x200;

        // The name of the data register `index` of the run from BLK1 on: BLK1 words 0..7, then BLK2's and BLK3's
        private static string BlockRegisterName(string kind, int index) =>
            $"BLK{1 + index / BlockWords}_{kind}{index % BlockWords}";

        private void DefineRegisters()
        {
            Registers.Blk0Rdata0.DefineMany(this, Blk0Words, (register, i) => register
                .WithValueField(0, 32, FieldMode.Read, valueProviderCallback: _ => readData[i], name: $"BLK0_RDATA{i}"));

            Registers.Blk1Rdata0.DefineMany(this, Words - Blk0Words, (register, i) => register
                .WithValueField(0, 32, FieldMode.Read, valueProviderCallback: _ => readData[Blk0Words + i],
                    name: BlockRegisterName("RDATA", i)));

            Registers.Blk0Wdata0.DefineMany(this, Blk0Words, (register, i) => register
                .WithValueField(0, 32, out writeData[i], name: $"BLK0_WDATA{i}"));

            Registers.Blk1Wdata0.DefineMany(this, Words - Blk0Words, (register, i) => register
                .WithValueField(0, 32, out writeData[Blk0Words + i], name: BlockRegisterName("WDATA", i)));

            Registers.Clock.Define(this, 0x4052)
                .WithValueField(0, 8, name: "CLK_SEL0")
                .WithValueField(8, 8, name: "CLK_SEL1")
                .WithFlag(16, name: "CLK_EN")
                .WithReservedBits(17, 15);

            Registers.Config.Define(this, 0x10000)
                .WithValueField(0, 16, name: "OP_CODE")
                .WithFlag(16, name: "FORCE_NO_WR_RD_DIS")
                .WithReservedBits(17, 15);

            Registers.Status.Define(this)
                .WithValueField(0, 32, FieldMode.Read, name: "DEBUG");

            Registers.Command.Define(this)
                .WithFlag(0, out readCommand, name: "READ_CMD")
                .WithFlag(1, out programCommand, name: "PGM_CMD")
                .WithReservedBits(2, 30)
                .WithWriteCallback((_, __) => RunCommands())
                .WithReadCallback((_, __) =>
                {
                    readCommand.Value = false;
                    programCommand.Value = false;
                });

            Registers.IntRaw.Define(this)
                .WithFlag(0, out readDone, FieldMode.Read, name: "READ_DONE_INT_RAW")
                .WithFlag(1, out programDone, FieldMode.Read, name: "PGM_DONE_INT_RAW")
                .WithReservedBits(2, 30);

            Registers.IntStatus.Define(this)
                .WithFlag(0, FieldMode.Read, valueProviderCallback: _ => readDone.Value && readDoneEnabled.Value, name: "READ_DONE_INT_ST")
                .WithFlag(1, FieldMode.Read, valueProviderCallback: _ => programDone.Value && programDoneEnabled.Value, name: "PGM_DONE_INT_ST")
                .WithReservedBits(2, 30);

            Registers.IntEnable.Define(this)
                .WithFlag(0, out readDoneEnabled, name: "READ_DONE_INT_ENA")
                .WithFlag(1, out programDoneEnabled, name: "PGM_DONE_INT_ENA")
                .WithReservedBits(2, 30);

            Registers.IntClear.Define(this)
                .WithFlag(0, FieldMode.Write, writeCallback: (_, value) => { if(value) { readDone.Value = false; } }, name: "READ_DONE_INT_CLR")
                .WithFlag(1, FieldMode.Write, writeCallback: (_, value) => { if(value) { programDone.Value = false; } }, name: "PGM_DONE_INT_CLR")
                .WithReservedBits(2, 30);

            Registers.DacConfig.Define(this, 0x28)
                .WithValueField(0, 8, name: "DAC_CLK_DIV")
                .WithFlag(8, name: "DAC_CLK_PAD_SEL")
                .WithReservedBits(9, 23);

            Registers.DecodeStatus.Define(this)
                .WithValueField(0, 12, FieldMode.Read, name: "DEC_WARNINGS")
                .WithReservedBits(12, 20);

            Registers.Date.Define(this, 0x16042600)
                .WithValueField(0, 32, FieldMode.Read, name: "DATE");
        }

        private void RunCommands()
        {
            if(programCommand.Value)
            {
                for(var i = 0; i < Words; i++)
                {
                    fuses[i] |= (uint)writeData[i].Value;
                }
                programDone.Value = true;
            }
            if(readCommand.Value)
            {
                Array.Copy(fuses, readData, Words);
                readDone.Value = true;
            }
        }

        private IFlagRegisterField readCommand;
        private IFlagRegisterField programCommand;
        private IFlagRegisterField readDone;
        private IFlagRegisterField programDone;
        private IFlagRegisterField readDoneEnabled;
        private IFlagRegisterField programDoneEnabled;

        // The fuse words of BLK0..BLK3, and the words the RDATA registers show
        private readonly uint[] fuses = new uint[Words];
        private readonly uint[] readData = new uint[Words];
        private readonly IValueRegisterField[] writeData = new IValueRegisterField[Words];

        private const int Words = Blk0Words + 3 * BlockWords;
        private const int Blk0Words = 7;
        private const int BlockWords = 8;

        private enum Registers : long
        {
            Blk0Rdata0   = 0x000, // EFUSE_BLK0_RDATA0
            Blk0Rdata1   = 0x004, // EFUSE_BLK0_RDATA1
            Blk0Rdata2   = 0x008, // EFUSE_BLK0_RDATA2
            Blk0Rdata3   = 0x00C, // EFUSE_BLK0_RDATA3
            Blk0Rdata4   = 0x010, // EFUSE_BLK0_RDATA4
            Blk0Rdata5   = 0x014, // EFUSE_BLK0_RDATA5
            Blk0Rdata6   = 0x018, // EFUSE_BLK0_RDATA6
            Blk0Wdata0   = 0x01C, // EFUSE_BLK0_WDATA0
            Blk0Wdata1   = 0x020, // EFUSE_BLK0_WDATA1
            Blk0Wdata2   = 0x024, // EFUSE_BLK0_WDATA2
            Blk0Wdata3   = 0x028, // EFUSE_BLK0_WDATA3
            Blk0Wdata4   = 0x02C, // EFUSE_BLK0_WDATA4
            Blk0Wdata5   = 0x030, // EFUSE_BLK0_WDATA5
            Blk0Wdata6   = 0x034, // EFUSE_BLK0_WDATA6
            Blk1Rdata0   = 0x038, // EFUSE_BLK1_RDATA0
            Blk1Rdata1   = 0x03C, // EFUSE_BLK1_RDATA1
            Blk1Rdata2   = 0x040, // EFUSE_BLK1_RDATA2
            Blk1Rdata3   = 0x044, // EFUSE_BLK1_RDATA3
            Blk1Rdata4   = 0x048, // EFUSE_BLK1_RDATA4
            Blk1Rdata5   = 0x04C, // EFUSE_BLK1_RDATA5
            Blk1Rdata6   = 0x050, // EFUSE_BLK1_RDATA6
            Blk1Rdata7   = 0x054, // EFUSE_BLK1_RDATA7
            Blk2Rdata0   = 0x058, // EFUSE_BLK2_RDATA0
            Blk2Rdata1   = 0x05C, // EFUSE_BLK2_RDATA1
            Blk2Rdata2   = 0x060, // EFUSE_BLK2_RDATA2
            Blk2Rdata3   = 0x064, // EFUSE_BLK2_RDATA3
            Blk2Rdata4   = 0x068, // EFUSE_BLK2_RDATA4
            Blk2Rdata5   = 0x06C, // EFUSE_BLK2_RDATA5
            Blk2Rdata6   = 0x070, // EFUSE_BLK2_RDATA6
            Blk2Rdata7   = 0x074, // EFUSE_BLK2_RDATA7
            Blk3Rdata0   = 0x078, // EFUSE_BLK3_RDATA0
            Blk3Rdata1   = 0x07C, // EFUSE_BLK3_RDATA1
            Blk3Rdata2   = 0x080, // EFUSE_BLK3_RDATA2
            Blk3Rdata3   = 0x084, // EFUSE_BLK3_RDATA3
            Blk3Rdata4   = 0x088, // EFUSE_BLK3_RDATA4
            Blk3Rdata5   = 0x08C, // EFUSE_BLK3_RDATA5
            Blk3Rdata6   = 0x090, // EFUSE_BLK3_RDATA6
            Blk3Rdata7   = 0x094, // EFUSE_BLK3_RDATA7
            Blk1Wdata0   = 0x098, // EFUSE_BLK1_WDATA0
            Blk1Wdata1   = 0x09C, // EFUSE_BLK1_WDATA1
            Blk1Wdata2   = 0x0A0, // EFUSE_BLK1_WDATA2
            Blk1Wdata3   = 0x0A4, // EFUSE_BLK1_WDATA3
            Blk1Wdata4   = 0x0A8, // EFUSE_BLK1_WDATA4
            Blk1Wdata5   = 0x0AC, // EFUSE_BLK1_WDATA5
            Blk1Wdata6   = 0x0B0, // EFUSE_BLK1_WDATA6
            Blk1Wdata7   = 0x0B4, // EFUSE_BLK1_WDATA7
            Blk2Wdata0   = 0x0B8, // EFUSE_BLK2_WDATA0
            Blk2Wdata1   = 0x0BC, // EFUSE_BLK2_WDATA1
            Blk2Wdata2   = 0x0C0, // EFUSE_BLK2_WDATA2
            Blk2Wdata3   = 0x0C4, // EFUSE_BLK2_WDATA3
            Blk2Wdata4   = 0x0C8, // EFUSE_BLK2_WDATA4
            Blk2Wdata5   = 0x0CC, // EFUSE_BLK2_WDATA5
            Blk2Wdata6   = 0x0D0, // EFUSE_BLK2_WDATA6
            Blk2Wdata7   = 0x0D4, // EFUSE_BLK2_WDATA7
            Blk3Wdata0   = 0x0D8, // EFUSE_BLK3_WDATA0
            Blk3Wdata1   = 0x0DC, // EFUSE_BLK3_WDATA1
            Blk3Wdata2   = 0x0E0, // EFUSE_BLK3_WDATA2
            Blk3Wdata3   = 0x0E4, // EFUSE_BLK3_WDATA3
            Blk3Wdata4   = 0x0E8, // EFUSE_BLK3_WDATA4
            Blk3Wdata5   = 0x0EC, // EFUSE_BLK3_WDATA5
            Blk3Wdata6   = 0x0F0, // EFUSE_BLK3_WDATA6
            Blk3Wdata7   = 0x0F4, // EFUSE_BLK3_WDATA7
            Clock        = 0x0F8, // EFUSE_CLK
            Config       = 0x0FC, // EFUSE_CONF
            Status       = 0x100, // EFUSE_STATUS
            Command      = 0x104, // EFUSE_CMD
            IntRaw       = 0x108, // EFUSE_INT_RAW
            IntStatus    = 0x10C, // EFUSE_INT_ST
            IntEnable    = 0x110, // EFUSE_INT_ENA
            IntClear     = 0x114, // EFUSE_INT_CLR
            DacConfig    = 0x118, // EFUSE_DAC_CONF
            DecodeStatus = 0x11C, // EFUSE_DEC_STATUS
            Date         = 0x1FC, // EFUSE_DATE
        }
    }
}
