//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 SPI_MEM1 controller (CPU flash access) with the SPI NOR flash behind it.
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/spi_mem_reg.h
//     CMD 0x00, ADDR 0x04, USER 0x18, USER1 0x1C, USER2 0x20, MOSI_DLEN 0x24, MISO_DLEN 0x28,
//     RD_STATUS 0x2C, W0..W15 0x58..0x94
//   ESP-IDF v5.3.1 components/hal/esp32c6/include/hal/spimem_flash_ll.h
//   ESP-IDF v5.3.1 components/hal/spi_flash_hal_iram.c, spi_flash_hal_common.inc
//   ESP32-C6 TRM, chapter "SPI0/1 Controller"; GD25Q32 flash datasheet (standard JEDEC opcodes)
//
// - a command starts when a CMD bit is set; it completes at once and CMD reads back 0
//   (spimem_flash_ll_cmd_is_done: "cmd.val == 0");
// - built-in commands: WREN, WRDI, RDID, RDSR, WRSR, PP, SE, BE, CE, READ, DP, RES;
// - user command (USR, bit 18): opcode = USER2.USR_COMMAND_VALUE, address = ADDR,
//   output = W0..W15 (MOSI), input = W0..W15 (MISO);
// - flash: byte array (0xFF when erased), loaded from an image (LoadImage). SFDP is not supported.
// Other registers are stored without effect.
//
using System;
using System.Collections.Generic;
using System.IO;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.SPI
{
    public class ESP32C6_SpiMemFlash : IDoubleWordPeripheral, IKnownSize
    {
        public ESP32C6_SpiMemFlash(long flashSize = 0x400000, uint jedecId = 0xC84016)
        {
            FlashSize = flashSize;
            JedecId = jedecId;
            flash = new byte[flashSize];
            EraseAll();
            Reset();
        }

        /// <summary>Loads a raw image (e.g. bootloader + partition table + application) at offset 0.</summary>
        public void LoadImage(ReadFilePath path)
        {
            var data = File.ReadAllBytes(path);
            if(data.Length > flash.Length)
            {
                throw new ArgumentException($"image of {data.Length} bytes > flash of {flash.Length} bytes");
            }
            Array.Copy(data, flash, data.Length);
            Changed?.Invoke(0, data.Length);
            this.Log(LogLevel.Info, "flash image loaded: {0} ({1} bytes)", path, data.Length);
        }

        /// <summary>Copy of a flash range.</summary>
        public byte[] ReadRange(long offset, int length)
        {
            var result = new byte[length];
            Array.Copy(flash, offset, result, 0, length);
            return result;
        }

        /// <summary>Saves the flash content to a file (to inspect NVS, etc.).</summary>
        public void SaveImage(string path)
        {
            File.WriteAllBytes(path, flash);
        }

        public byte ReadFlashByte(long address)
        {
            return flash[address % flash.Length];
        }

        public void Reset()
        {
            regs.Clear();
            statusRegister = 0;
        }

        public uint ReadDoubleWord(long offset)
        {
            if(offset == CmdOffset)
            {
                return 0; // every command is already done
            }
            if(offset == RdStatusOffset)
            {
                return Get(RdStatusOffset);
            }
            return Get(offset);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset != CmdOffset)
            {
                regs[offset] = value;
                return;
            }
            Execute(value);
        }

        public long Size => 0x1000;

        public long FlashSize { get; }

        /// <summary>24-bit JEDEC ID: manufacturer, type, capacity (default GD25Q32 4 MB = C8 40 16).</summary>
        public uint JedecId { get; set; }

        /// <summary>Flash content changed (offset, length): the MMU copies the mapped pages again.</summary>
        public event Action<long, long> Changed;

        private static byte[] Fill(int length, byte value)
        {
            var result = new byte[length];
            for(var i = 0; i < length; i++)
            {
                result[i] = value;
            }
            return result;
        }

        private void Execute(uint cmd)
        {
            var addrReg = Get(AddrOffset);
            if((cmd & FlashWren) != 0) { statusRegister |= Wel; }
            if((cmd & FlashWrdi) != 0) { statusRegister &= ~Wel; }
            if((cmd & FlashRdid) != 0)
            {
                // Built-in RDID: result in W0 (byte 0 = manufacturer), SPI_MEM_FLASH_RDID
                WriteBuffer(new[] { (byte)(JedecId >> 16), (byte)(JedecId >> 8), (byte)JedecId });
            }
            if((cmd & FlashRdsr) != 0)
            {
                Set(RdStatusOffset, (Get(RdStatusOffset) & 0xFFFF0000u) | statusRegister);
            }
            if((cmd & FlashWrsr) != 0)
            {
                if(CheckWel()) { statusRegister = (Get(RdStatusOffset) & 0xFFFF) & ~(Wel | Wip); }
            }
            if((cmd & FlashPp) != 0)
            {
                // spi_flash_hal_program_page: ADDR = address (23:0) | length << 24
                var address = addrReg & 0xFFFFFF;
                var length = (int)(addrReg >> 24);
                if(length == 0) { length = 64; }
                if(CheckWel()) { Program(address, ReadBuffer(length)); }
            }
            if((cmd & FlashSe) != 0) { if(CheckWel()) { Erase(addrReg & 0xFFFFFF, 0x1000); } }
            if((cmd & FlashBe) != 0) { if(CheckWel()) { Erase(addrReg & 0xFFFFFF, 0x10000); } }
            if((cmd & FlashCe) != 0) { if(CheckWel()) { EraseAll(); } }
            if((cmd & FlashRead) != 0)
            {
                // Built-in READ: length in ADDR (31:24) as for PP
                var length = (int)(addrReg >> 24);
                WriteBuffer(ReadFlash(addrReg & 0xFFFFFF, length == 0 ? 64 : length));
            }
            if((cmd & Usr) != 0)
            {
                ExecuteUser(addrReg);
            }
        }

        private void ExecuteUser(uint address)
        {
            var user = Get(UserOffset);
            var user2 = Get(User2Offset);
            var opcode = (user & UsrCommand) != 0 ? (int)(user2 & 0xFFFF) : -1;
            var misoBytes = (user & UsrMiso) != 0 ? (int)((Get(MisoDlenOffset) & 0x3FF) + 1 + 7) / 8 : 0;
            var mosiBytes = (user & UsrMosi) != 0 ? (int)((Get(MosiDlenOffset) & 0x3FF) + 1 + 7) / 8 : 0;
            var addrBits = (user & UsrAddr) != 0 ? (int)((Get(User1Offset) >> 26) & 0x3F) + 1 : 0;
            var addr = addrBits >= 32 ? address : address & 0xFFFFFF;

            switch(opcode)
            {
            case 0x9F: // RDID
                WriteBuffer(new[] { (byte)(JedecId >> 16), (byte)(JedecId >> 8), (byte)JedecId });
                break;
            case 0x05: // RDSR1
                WriteBuffer(new[] { (byte)statusRegister });
                break;
            case 0x35: // RDSR2
                WriteBuffer(new[] { (byte)(statusRegister >> 8) });
                break;
            case 0x15: // RDSR3
                WriteBuffer(new[] { (byte)0 });
                break;
            case 0x06: statusRegister |= Wel; break;            // WREN
            case 0x04: statusRegister &= ~Wel; break;           // WRDI
            case 0x01: // WRSR (1 or 2 bytes)
            case 0x31: // WRSR2
                if(CheckWel())
                {
                    var data = ReadBuffer(Math.Max(1, mosiBytes));
                    if(opcode == 0x01) { statusRegister = (statusRegister & 0xFF00) | (uint)(data[0] & 0xFC); if(data.Length > 1) { statusRegister = (statusRegister & 0xFF) | ((uint)data[1] << 8); } }
                    else { statusRegister = (statusRegister & 0xFF) | ((uint)data[0] << 8); }
                }
                break;
            case 0x03:
            case 0x0B:
            case 0x3B:
            case 0xBB:
            case 0x6B:
            case 0xEB: // reads (single, fast, dual, quad)
                WriteBuffer(ReadFlash(addr, misoBytes));
                break;
            case 0x02: // PP
                if(CheckWel()) { Program(addr, ReadBuffer(mosiBytes)); }
                break;
            case 0x20: if(CheckWel()) { Erase(addr, 0x1000); } break;   // SE 4 KB
            case 0x52: if(CheckWel()) { Erase(addr, 0x8000); } break;   // BE 32 KB
            case 0xD8: if(CheckWel()) { Erase(addr, 0x10000); } break;  // BE 64 KB
            case 0x60: case 0xC7: if(CheckWel()) { EraseAll(); } break; // CE
            case 0x5A: // SFDP: not supported, the flash answers 0xFF (ESP-IDF then detects by ID)
                WriteBuffer(Fill(misoBytes, 0xFF));
                break;
            case 0xAB:
            case 0xB9:
            case 0x66:
            case 0x99:
            case 0x75:
            case 0x7A:
            case 0xB0:
            case 0x30:
                // RES, DP, reset enable, reset, suspend, resume: no effect
                if(misoBytes > 0) { WriteBuffer(Fill(misoBytes, 0x00)); }
                break;
            case -1:
                // no opcode: raw transfer, nothing to do
                break;
            default:
                this.Log(LogLevel.Warning, "unhandled flash opcode 0x{0:X2} (addr 0x{1:X6}, miso {2} B, mosi {3} B)", opcode, addr, misoBytes, mosiBytes);
                if(misoBytes > 0) { WriteBuffer(Fill(misoBytes, 0xFF)); }
                break;
            }
        }

        private bool CheckWel()
        {
            if((statusRegister & Wel) == 0)
            {
                this.Log(LogLevel.Warning, "flash write rejected: WEL is 0 (no WREN)");
                return false;
            }
            statusRegister &= ~Wel; // a program/erase clears WEL
            return true;
        }

        private byte[] ReadFlash(uint address, int length)
        {
            var result = new byte[length];
            for(var i = 0; i < length; i++)
            {
                result[i] = flash[(address + i) % flash.Length];
            }
            return result;
        }

        private void Program(uint address, byte[] data)
        {
            // NOR program: bits only go from 1 to 0; wraps inside the 256-byte page
            var pageBase = address & ~0xFFu;
            for(var i = 0; i < data.Length; i++)
            {
                var a = pageBase + ((address + (uint)i) & 0xFF);
                flash[a % flash.Length] &= data[i];
            }
            Changed?.Invoke(pageBase, 256);
        }

        private void Erase(uint address, uint size)
        {
            var start = address & ~(size - 1);
            for(var a = start; a < start + size && a < flash.Length; a++)
            {
                flash[a] = 0xFF;
            }
            Changed?.Invoke(start, size);
        }

        private void EraseAll()
        {
            for(var i = 0; i < flash.Length; i++)
            {
                flash[i] = 0xFF;
            }
            Changed?.Invoke(0, flash.Length);
        }

        private byte[] ReadBuffer(int length)
        {
            var result = new byte[length];
            for(var i = 0; i < length && i < 64; i++)
            {
                result[i] = (byte)(Get(W0Offset + 4 * (i / 4)) >> (8 * (i % 4)));
            }
            return result;
        }

        private void WriteBuffer(byte[] data)
        {
            for(var w = 0; w < 16 && 4 * w < data.Length; w++)
            {
                uint v = 0;
                for(var b = 0; b < 4 && 4 * w + b < data.Length; b++)
                {
                    v |= (uint)data[4 * w + b] << (8 * b);
                }
                Set(W0Offset + 4 * w, v);
            }
        }

        private uint Get(long offset) => regs.TryGetValue(offset, out var v) ? v : 0;

        private void Set(long offset, uint value) => regs[offset] = value;

        private uint statusRegister;

        private readonly byte[] flash;

        private readonly Dictionary<long, uint> regs = new Dictionary<long, uint>();

        // Register offsets
        private const long CmdOffset = 0x00;

        private const long AddrOffset = 0x04;

        private const long UserOffset = 0x18;

        private const long User1Offset = 0x1C;

        private const long User2Offset = 0x20;

        private const long MosiDlenOffset = 0x24;

        private const long MisoDlenOffset = 0x28;

        private const long RdStatusOffset = 0x2C;

        private const long W0Offset = 0x58;

        // SPI_MEM_CMD_REG bits
        private const uint FlashRead = 1u << 31;

        private const uint FlashWren = 1u << 30;

        private const uint FlashWrdi = 1u << 29;

        private const uint FlashRdid = 1u << 28;

        private const uint FlashRdsr = 1u << 27;

        private const uint FlashWrsr = 1u << 26;

        private const uint FlashPp = 1u << 25;

        private const uint FlashSe = 1u << 24;

        private const uint FlashBe = 1u << 23;

        private const uint FlashCe = 1u << 22;

        private const uint Usr = 1u << 18;

        // SPI_MEM_USER_REG bits
        private const uint UsrCommand = 1u << 31;

        private const uint UsrAddr = 1u << 30;

        private const uint UsrMiso = 1u << 28;

        private const uint UsrMosi = 1u << 27;

        // Flash status register (JEDEC): WIP bit 0, WEL bit 1
        private const uint Wip = 1u << 0;

        private const uint Wel = 1u << 1;
    }
}
