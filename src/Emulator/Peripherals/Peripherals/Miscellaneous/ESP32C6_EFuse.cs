//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 eFuse controller and eFuse array (11 blocks).
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/efuse_reg.h
//     PGM_DATA0..7 0x00..0x1C, PGM_CHECK_VALUE0..2 0x20..0x28 (Reed-Solomon code, not checked),
//     read registers: block 0 0x2C (WR_DIS, REPEAT_DATA0..4), block 1 0x44 (MAC_SPI_SYS0..5),
//     block 2 0x5C (SYS_PART1), block 3 0x7C (USR_DATA), blocks 4..9 0x9C + 0x20 * (n - 4) (KEY0..5),
//     block 10 0x15C (SYS_PART2), error registers 0x17C..0x1C4 (always 0),
//     CONF 0x1CC (OP_CODE), STATUS 0x1D0 (STATE 3:0, 1 = idle), CMD 0x1D4 (READ_CMD 0, PGM_CMD 1,
//     BLK_NUM 5:2), INT_RAW 0x1D8 (READ_DONE 0, PGM_DONE 1), INT_ST, INT_ENA, INT_CLR, DATE 0x1FC
//   ESP-IDF v5.3.1 components/hal/esp32c6/efuse_hal.c, components/efuse/esp32c6/esp_efuse_table.csv
//
// PGM_CMD ORs PGM_DATA into the selected block (eFuse bits only go from 0 to 1). READ_CMD copies the array
// into the read registers, as the chip does at power-on. Both complete at once. The array is non-volatile:
// it survives resets. Default content: factory MAC 40:4C:CA:12:34:56 and chip revision v0.1, everything else 0.
// Write protection (WR_DIS) and read protection of key blocks are not enforced.
//
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public class ESP32C6_EFuse : IDoubleWordPeripheral, IKnownSize
    {
        public ESP32C6_EFuse()
        {
            for(var b = 0; b < BlockCount; b++)
            {
                array[b] = new uint[BlockWords(b)];
                readRegisters[b] = new uint[BlockWords(b)];
            }
            MacAddress = "40:4C:CA:12:34:56";
            ChipRevision = 1;
            Reset();
        }

        /// <summary>Word of the eFuse array (block 0..10).</summary>
        public uint GetWord(int block, int word)
        {
            return array[block][word];
        }

        /// <summary>Burns bits into a word of the eFuse array (OR, like programming).</summary>
        public void BurnWord(int block, int word, uint value)
        {
            array[block][word] |= value;
            Refresh();
        }

        public uint ReadDoubleWord(long offset)
        {
            if(offset < PgmDataEnd)
            {
                return pgmData[offset / 4];
            }
            if(TryGetReadRegister(offset, out var block, out var word))
            {
                return readRegisters[block][word];
            }
            switch(offset)
            {
            case Status:
                return StateIdle;
            case Cmd:
                return 0;                       // commands complete at once
            case IntSt:
                return intRaw & intEna;
            case IntRaw:
                return intRaw;
            case IntEna:
                return intEna;
            case Date:
                return 0x2206300;
            default:
                return registers.TryGetValue(offset, out var v) ? v : 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset < PgmDataEnd)
            {
                pgmData[offset / 4] = value;
                return;
            }
            switch(offset)
            {
            case Cmd:
                if((value & ProgramCommand) != 0)
                {
                    Program((int)((value >> 2) & 0xF));
                }
                if((value & ReadCommand) != 0)
                {
                    Refresh();
                    intRaw |= ReadDone;
                }
                return;
            case IntClr:
                intRaw &= ~value;
                return;
            case IntEna:
                intEna = value;
                return;
            default:
                registers[offset] = value;
                return;
            }
        }

        // The eFuse array is not touched: only the controller is reset, then it reads the array as at power-on
        public void Reset()
        {
            Array.Clear(pgmData, 0, pgmData.Length);
            registers.Clear();
            intRaw = 0;
            intEna = 0;
            Refresh();
        }

        public long Size => 0x200;

        /// <summary>Factory MAC address (eFuse block 1, bits 0..47), "aa:bb:cc:dd:ee:ff".</summary>
        public string MacAddress
        {
            get
            {
                var w0 = array[1][0];
                var w1 = array[1][1];
                var bytes = new[] { (byte)(w1 >> 8), (byte)w1, (byte)(w0 >> 24), (byte)(w0 >> 16), (byte)(w0 >> 8), (byte)w0 };
                return string.Join(":", bytes.Select(x => x.ToString("X2")));
            }
            set
            {
                var b = value.Split(':').Select(x => byte.Parse(x, NumberStyles.HexNumber)).ToArray();
                if(b.Length != 6)
                {
                    throw new ArgumentException("MAC address must have 6 bytes");
                }
                array[1][0] = (uint)(b[5] | (b[4] << 8) | (b[3] << 16) | (b[2] << 24));
                array[1][1] = (array[1][1] & 0xFFFF0000) | (uint)(b[1] | (b[0] << 8));
                Refresh();
            }
        }

        /// <summary>Chip revision as major * 100 + minor (WAFER_VERSION, eFuse block 1 bits 114..119).</summary>
        public int ChipRevision
        {
            get => (int)(((array[1][3] >> 22) & 0x3) * 100 + ((array[1][3] >> 18) & 0xF));
            set
            {
                var major = (uint)(value / 100) & 0x3;
                var minor = (uint)(value % 100) & 0xF;
                array[1][3] = (array[1][3] & ~(0x3Fu << 18)) | (minor << 18) | (major << 22);
                Refresh();
            }
        }

        private static bool TryGetReadRegister(long offset, out int block, out int word)
        {
            for(block = 0; block < BlockCount; block++)
            {
                var start = ReadBase[block];
                if(offset >= start && offset < start + 4 * BlockWords(block))
                {
                    word = (int)((offset - start) / 4);
                    return true;
                }
            }
            block = word = 0;
            return false;
        }

        // Blocks 0 and 1 have 6 words in the read registers, the others 8
        private static int BlockWords(int block) => block <= 1 ? 6 : 8;

        private void Program(int block)
        {
            if(block >= BlockCount)
            {
                this.Log(LogLevel.Warning, "program: no block {0}", block);
                return;
            }
            if(registers.TryGetValue(Conf, out var opCode) && (opCode & 0xFFFF) != WriteOpCode)
            {
                this.Log(LogLevel.Warning, "program: OP_CODE 0x{0:X4} is not the write code 0x{1:X4}", opCode & 0xFFFF, WriteOpCode);
            }
            for(var w = 0; w < array[block].Length; w++)
            {
                array[block][w] |= pgmData[w];
            }
            intRaw |= ProgramDone;
            this.Log(LogLevel.Info, "block {0} programmed", block);
        }

        private void Refresh()
        {
            for(var b = 0; b < BlockCount; b++)
            {
                Array.Copy(array[b], readRegisters[b], array[b].Length);
            }
        }

        private uint intRaw;

        private uint intEna;

        private readonly uint[][] array = new uint[BlockCount][];

        private readonly uint[][] readRegisters = new uint[BlockCount][];

        private readonly uint[] pgmData = new uint[11];

        private readonly Dictionary<long, uint> registers = new Dictionary<long, uint>();

        private const int BlockCount = 11;

        private const long PgmDataEnd = 0x2C;

        private const long Conf = 0x1CC, Status = 0x1D0, Cmd = 0x1D4, IntRaw = 0x1D8, IntSt = 0x1DC, IntEna = 0x1E0,
            IntClr = 0x1E4, Date = 0x1FC;

        private const uint ReadCommand = 1u << 0, ProgramCommand = 1u << 1;

        private const uint ReadDone = 1u << 0, ProgramDone = 1u << 1;

        private const uint StateIdle = 1;

        private const uint WriteOpCode = 0x5A5A;

        private static readonly long[] ReadBase = { 0x2C, 0x44, 0x5C, 0x7C, 0x9C, 0xBC, 0xDC, 0xFC, 0x11C, 0x13C, 0x15C };
    }
}
