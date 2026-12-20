//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 SPI_MEM0 block (flash cache / MMU), reduced to the MMU.
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/spi_mem_reg.h
//     MMU_ITEM_CONTENT 0x37C, MMU_ITEM_INDEX 0x380, MMU_POWER_CTRL 0x384
//     (MMU_PAGE_SIZE bits 4:3: 0 = 64 KB, 1 = 32 KB, 2 = 16 KB, 3 = 8 KB)
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/ext_mem_defs.h
//     SOC_MMU_VALID = bit 9, SOC_MMU_VALID_VAL_MASK = 0x1FF (flash page number), SOC_MMU_ENTRY_NUM = 256
//   ESP-IDF v5.3.1 components/hal/esp32c6/include/hal/mmu_ll.h
//   ESP32-C6 TRM, chapter "System and Memory", section "MMU"
//
// Entry i maps virtual page 0x4200_0000 + i * P to flash page n * P (P = page size).
// Renode runs code from memory only: the 0x4200_0000 window stays a MappedMemory and, on every write of a
// valid entry, the flash page is copied into the window. Flash writes and erases through SPI1 copy the affected
// pages again (no cache to invalidate). The cache itself is not modeled. Other SPI_MEM0 registers are stored
// without effect.
//
using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.SPI;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public class ESP32C6_FlashMmu : IDoubleWordPeripheral, IKnownSize
    {
        public ESP32C6_FlashMmu(IMachine machine, ESP32C6_SpiMemFlash flash, long windowBase = 0x42000000)
        {
            this.machine = machine;
            this.flash = flash;
            this.windowBase = windowBase;
            flash.Changed += OnFlashChanged;
            Reset();
        }

        /// <summary>Valid MMU entries, for the monitor.</summary>
        public string Dump()
        {
            var lines = new List<string>();
            for(var i = 0; i < EntryCount; i++)
            {
                if((entries[i] & Valid) != 0)
                {
                    lines.Add($"{i,3}: 0x{windowBase + (long)i * PageSize:X8} -> flash 0x{(entries[i] & PageMask) * (uint)PageSize:X6}");
                }
            }
            return string.Join("\n", lines);
        }

        public void Reset()
        {
            regs.Clear();
            Array.Clear(entries, 0, entries.Length);
            index = 0;
            powerCtrl = 0;
        }

        public uint ReadDoubleWord(long offset)
        {
            switch(offset)
            {
            case ItemContent: return index < EntryCount ? entries[index] : 0;
            case ItemIndex: return index;
            case PowerCtrl: return powerCtrl;
            }
            return regs.TryGetValue(offset, out var v) ? v : 0;
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            switch(offset)
            {
            case ItemContent:
                if(index < EntryCount)
                {
                    entries[index] = value;
                    Remap((int)index);
                }
                return;
            case ItemIndex:
                index = value;
                return;
            case PowerCtrl:
                var oldPage = PageSize;
                powerCtrl = value;
                if(PageSize != oldPage)
                {
                    this.Log(LogLevel.Info, "MMU page size: {0} KB", PageSize / 1024);
                    for(var i = 0; i < EntryCount; i++)
                    {
                        Remap(i);
                    }
                }
                return;
            }
            regs[offset] = value;
        }

        public long Size => 0x1000;

        public int PageSize => 0x10000 >> (int)((powerCtrl >> 3) & 0x3);

        private void Remap(int entry)
        {
            var value = entries[entry];
            if((value & Valid) == 0)
            {
                return;
            }
            var size = PageSize;
            var flashOffset = (long)(value & PageMask) * size;
            if(flashOffset + size > flash.FlashSize)
            {
                this.Log(LogLevel.Warning, "entry {0}: flash page 0x{1:X} outside the flash", entry, flashOffset);
                return;
            }
            var data = flash.ReadRange(flashOffset, size);
            machine.GetSystemBus(this).WriteBytes(data, (ulong)(windowBase + (long)entry * size));
        }

        private void OnFlashChanged(long offset, long length)
        {
            var size = PageSize;
            for(var i = 0; i < EntryCount; i++)
            {
                if((entries[i] & Valid) == 0)
                {
                    continue;
                }
                var start = (long)(entries[i] & PageMask) * size;
                if(start < offset + length && offset < start + size)
                {
                    Remap(i);
                }
            }
        }

        private uint index;

        private uint powerCtrl;

        private readonly IMachine machine;

        private readonly ESP32C6_SpiMemFlash flash;

        private readonly long windowBase;

        private readonly Dictionary<long, uint> regs = new Dictionary<long, uint>();

        private readonly uint[] entries = new uint[EntryCount];

        private const int EntryCount = 256;          // SOC_MMU_ENTRY_NUM

        private const uint Valid = 1u << 9;          // SOC_MMU_VALID

        private const uint PageMask = 0x1FF;         // SOC_MMU_VALID_VAL_MASK

        private const long ItemContent = 0x37C, ItemIndex = 0x380, PowerCtrl = 0x384;
    }
}
