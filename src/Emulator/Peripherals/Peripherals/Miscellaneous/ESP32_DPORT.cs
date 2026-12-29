//
// Copyright (c) 2010-2026 Antmicro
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
using Antmicro.Renode.Peripherals.Memory;
using Antmicro.Renode.Peripherals.SPI;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // The DPORT register block of the ESP32 with the interrupt matrix (the TRM's "Interrupt Matrix" chapter), the
    // flash cache MMU and the peripheral resets; the other registers are storage at the reset values of ESP-IDF's
    // soc/dport_reg.h. The interrupt matrix is part of this model rather than a peripheral of its own: its
    // registers (CPU_INTR_FROM_CPU_n, PRO/APP_INTR_STATUS_n, PRO_*_MAP, APP_*_MAP) lie inside the DPORT block, and the
    // system bus does not register two peripherals at overlapping addresses.
    //
    // Interrupt matrix: GPIO inputs 0..68 are the peripheral interrupt sources (soc/interrupts.h ETS_*_SOURCE), held
    // as levels, and CPU_INTR_FROM_CPU_0..3 are the sources 24..27. PRO_*_MAP routes a source to a PRO CPU interrupt,
    // GPIO outputs 0..31, APP_*_MAP to an APP CPU interrupt, outputs 32..63; a CPU interrupt is the OR of the sources
    // routed to it. Only the CPU's external interrupts are driven: 6, 7, 11, 15, 16 and 29 are the core's own timer,
    // software and profiling interrupts, and a source mapped to one of them is not routed - every map is 16 after a
    // reset, and ESP-IDF maps a source to 6 (ETS_INVALID_INUM) to disconnect it. PRO/APP_INTR_STATUS_0..2 show the
    // levels of the sources. APP_GPIO_INTERRUPT_MAP and APP_GPIO_INTERRUPT_NMI_MAP route inputs 22 and 23 as well,
    // though on the chip they select the GPIO's APP CPU interrupts, which are sources of their own.
    //
    // Flash cache: the cache itself is not modelled. Entry n of the PRO CPU's MMU table (region "mmu", at 0x3FF10000)
    // maps the 64 KiB flash page in its bits 7:0 unless its bit 8 (invalid) is set: entries 0..63 into the DROM0
    // window at 0x3F400000, entries 64..255 into the instruction space from 0x40000000. The model keeps a copy of each
    // mapped page in `dromWindow`, the memory at 0x3F400000, or `iromWindow`, the memory from 0x400D0000, where the
    // ROM and the internal RAM end (the entries below it copy nothing). An entry is copied when it is written while
    // PRO_CACHE_CTRL CACHE_ENABLE is set, and every entry when the cache gets enabled or flushed. A page the flash
    // reports programmed or erased (MemoryChanged) makes every entry that holds a copy of it forget the copy, valid or
    // not, and the page is copied again at the next enable or flush - ESP-IDF flushes the cache after it writes the
    // flash - or when the entry is written. PRO/APP_DCACHE_DBUG0 report the cache idle (CACHE_STATE 1), which the
    // ROM's Cache_Read_Enable waits for, and a flush completes at once: FLUSH_ENA reads 0 and FLUSH_DONE 1 after it.
    // The APP CPU's MMU table is storage.
    //
    // Peripheral resets: PERI_RST_EN, PERIP_RST_EN and CORE_RST_EN are storage, and a write that sets the reset bit of
    // a block in ResetLines resets the peripheral at that block's address. These are the bits ESP-IDF pulses on a
    // restart (esp_system_reset_modules_on_exit(), before RTC_CNTL SW_PROCPU_RST restarts the core alone) and that its
    // drivers pulse before they set a block up. A block stays in reset on the chip while its bit is set; here every
    // write with the bit set resets it again, which is the same as long as nothing accesses a block held in reset, and
    // ESP-IDF does not. ESP-IDF's Ethernet driver pulses EMAC_RST and enables the MAC's interrupt before it sets up its
    // descriptors, so the MAC must not carry its DMA and interrupt state over a restart.
    [AllowedTranslations(AllowedTranslation.ByteToDoubleWord | AllowedTranslation.WordToDoubleWord)]
    public class ESP32_DPORT : BasicDoubleWordPeripheral, IKnownSize, IGPIOReceiver, INumberedGPIOOutput
    {
        public ESP32_DPORT(IMachine machine, GenericSpiFlash flash, MappedMemory dromWindow, MappedMemory iromWindow)
            : base(machine)
        {
            flashMemory = flash.UnderlyingMemory;
            flashPages = (int)(flashMemory.Size / PageSize);
            this.dromWindow = dromWindow;
            this.iromWindow = iromWindow;
            var outputs = new Dictionary<int, IGPIO>();
            for(var i = 0; i < OutputCount; i++)
            {
                outputs[i] = new GPIO();
            }
            Connections = outputs;
            flash.MemoryChanged += ForgetChangedPages;
            DefineRegisters();
            Reset();
        }

        public override void Reset()
        {
            base.Reset();
            Array.Clear(sources, 0, sources.Length);
            for(var i = 0; i < mmu.Length; i++)
            {
                mmu[i] = MmuInvalid;
            }
            for(var i = 0; i < windowPages.Length; i++)
            {
                windowPages[i] = NoPage;
            }
            lines = 0;
            foreach(var output in Connections.Values)
            {
                output.Unset();
            }
        }

        public void OnGPIO(int number, bool value)
        {
            if(number < 0 || number >= SourceCount)
            {
                this.Log(LogLevel.Error, "GPIO number {0} is out of range [0; {1})", number, SourceCount);
                return;
            }
            SetSource(number, value);
        }

        // The flash page whose copy the window page of MMU entry `entry` holds, -1 for none
        public int WindowPage(int entry) => windowPages[entry];

        [ConnectionRegion("mmu")]
        public uint ReadDoubleWordFromMmu(long offset)
        {
            return mmu[MmuIndex(offset)];
        }

        [ConnectionRegion("mmu")]
        public void WriteDoubleWordToMmu(long offset, uint value)
        {
            var entry = MmuIndex(offset);
            mmu[entry] = value & MmuEntryMask;
            if(entry < ProMmuEntries && proCacheEnabled.Value)
            {
                CopyPage(entry);
            }
        }

        public long Size => 0x1000;

        public IReadOnlyDictionary<int, IGPIO> Connections { get; }

        // A flush completes at once
        private static void CompleteFlush(IFlagRegisterField flushEnable, IFlagRegisterField flushDone)
        {
            flushEnable.Value = false;
            flushDone.Value = true;
        }

        // dport_reg.h: IMMU_TABLEn and DMMU_TABLEn reset to n, ROM_MPU_TABLEn and SHROM_MPU_TABLEn to 1, the others to
        // their value in StorageResetValues or 0
        private static uint StorageResetValue(Registers register)
        {
            if(register >= Registers.ImmuTable0 && register <= Registers.ImmuTable15)
            {
                return (uint)((register - Registers.ImmuTable0) / 4);
            }
            if(register >= Registers.DmmuTable0 && register <= Registers.DmmuTable15)
            {
                return (uint)((register - Registers.DmmuTable0) / 4);
            }
            if(register >= Registers.RomMpuTable0 && register <= Registers.ShromMpuTable23)
            {
                return 1;
            }
            return StorageResetValues.TryGetValue(register, out var value) ? value : 0;
        }

        // The output bit a raised source sets through `map`: none when it maps the source to an internal interrupt
        private static ulong RoutedOutput(IValueRegisterField map, int firstOutput)
        {
            var interrupt = (int)map.Value;
            return ((ExternalInterrupts >> interrupt) & 1) != 0 ? 1UL << (firstOutput + interrupt) : 0;
        }

        private static string RegisterName(Registers first, int index) => ((Registers)((long)first + 4 * index)).ToString();

        private void DefineRegisters()
        {
            DefineCacheRegisters();
            DefineInterruptMatrixRegisters();

            Registers.PeriResetEnable.Define(this)
                .WithValueField(0, 32, writeCallback: (_, value) => ResetBlocks(Registers.PeriResetEnable, value),
                    name: "PERI_RST_EN");

            Registers.PeripResetEnable.Define(this)
                .WithValueField(0, 32, writeCallback: (_, value) => ResetBlocks(Registers.PeripResetEnable, value),
                    name: "PERIP_RST");

            Registers.CoreResetEnable.Define(this)
                .WithValueField(0, 32, writeCallback: (_, value) => ResetBlocks(Registers.CoreResetEnable, value),
                    name: "CORE_RST");

            Registers.Date.Define(this, DateValue)
                .WithValueField(0, 28, FieldMode.Read, name: "DATE")
                .WithReservedBits(28, 4);

            DefineRemainingRegistersAsStorage();
        }

        private void DefineCacheRegisters()
        {
            Registers.ProCacheControl.Define(this, CacheControlResetValue)
                .WithReservedBits(0, 2)
                .WithFlag(2, name: "PRO_CACHE_MODE")
                .WithFlag(3, out proCacheEnabled, changeCallback: (_, enabled) => { if(enabled) { CopyPages(); } }, name: "PRO_CACHE_ENABLE")
                .WithFlag(4, out proCacheFlushEnable, writeCallback: (_, value) => { if(value) { FlushProCache(); } }, name: "PRO_CACHE_FLUSH_ENA")
                .WithFlag(5, out proCacheFlushDone, FieldMode.Read, name: "PRO_CACHE_FLUSH_DONE")
                .WithFlag(6, name: "PRO_CACHE_LOCK_0_EN")
                .WithFlag(7, name: "PRO_CACHE_LOCK_1_EN")
                .WithFlag(8, name: "PRO_CACHE_LOCK_2_EN")
                .WithFlag(9, name: "PRO_CACHE_LOCK_3_EN")
                .WithFlag(10, name: "PRO_SINGLE_IRAM_ENA")
                .WithFlag(11, name: "PRO_DRAM_SPLIT")
                .WithFlag(12, FieldMode.Read, name: "PRO_AHB_SPI_REQ")
                .WithFlag(13, FieldMode.Read, name: "PRO_SLAVE_REQ")
                .WithFlag(14, FieldMode.Read, name: "AHB_SPI_REQ")
                .WithFlag(15, FieldMode.Read, name: "SLAVE_REQ")
                .WithFlag(16, name: "PRO_DRAM_HL")
                .WithReservedBits(17, 15);

            Registers.AppCacheControl.Define(this, CacheControlResetValue)
                .WithReservedBits(0, 2)
                .WithFlag(2, name: "APP_CACHE_MODE")
                .WithFlag(3, name: "APP_CACHE_ENABLE")
                .WithFlag(4, out appCacheFlushEnable, writeCallback: (_, value) => { if(value) { CompleteFlush(appCacheFlushEnable, appCacheFlushDone); } }, name: "APP_CACHE_FLUSH_ENA")
                .WithFlag(5, out appCacheFlushDone, FieldMode.Read, name: "APP_CACHE_FLUSH_DONE")
                .WithFlag(6, name: "APP_CACHE_LOCK_0_EN")
                .WithFlag(7, name: "APP_CACHE_LOCK_1_EN")
                .WithFlag(8, name: "APP_CACHE_LOCK_2_EN")
                .WithFlag(9, name: "APP_CACHE_LOCK_3_EN")
                .WithFlag(10, name: "APP_SINGLE_IRAM_ENA")
                .WithFlag(11, name: "APP_DRAM_SPLIT")
                .WithFlag(12, FieldMode.Read, name: "APP_AHB_SPI_REQ")
                .WithFlag(13, FieldMode.Read, name: "APP_SLAVE_REQ")
                .WithFlag(14, name: "APP_DRAM_HL")
                .WithReservedBits(15, 17);

            DefineCacheDebug0(Registers.ProDcacheDebug0, "PRO");
            DefineCacheDebug0(Registers.AppDcacheDebug0, "APP");
        }

        private void DefineCacheDebug0(Registers register, string cpu)
        {
            register.Define(this)
                .WithFlag(0, FieldMode.Read, name: $"{cpu}_CACHE_MMU_IA")
                .WithValueField(1, 6, FieldMode.Read, name: $"{cpu}_CACHE_IA")
                .WithValueField(7, 12, FieldMode.Read, valueProviderCallback: _ => CacheStateIdle, name: $"{cpu}_CACHE_STATE")
                .WithFlag(19, FieldMode.Read, name: $"{cpu}_WR_BAK_TO_READ")
                .WithFlag(20, FieldMode.Read, name: $"{cpu}_TX_END")
                .WithFlag(21, FieldMode.Read, name: $"{cpu}_SLAVE_WR")
                .WithFlag(22, FieldMode.Read, name: $"{cpu}_SLAVE_WDATA_V")
                .WithFlag(23, FieldMode.Read, name: $"{cpu}_RX_END")
                .WithReservedBits(24, 8);
        }

        private void DefineInterruptMatrixRegisters()
        {
            Registers.CpuInterruptFromCpu0.DefineMany(this, FromCpuCount, (register, i) => register
                .WithFlag(0, changeCallback: (_, value) => SetSource(FromCpuFirstSource + i, value), name: $"CPU_INTR_FROM_CPU_{i}")
                .WithReservedBits(1, 31));

            Registers.ProInterruptStatus0.DefineMany(this, StatusCount, (register, i) => register
                .WithValueField(0, 32, FieldMode.Read, valueProviderCallback: _ => SourceLevels(i), name: $"PRO_INTR_STATUS_{i}"));

            Registers.AppInterruptStatus0.DefineMany(this, StatusCount, (register, i) => register
                .WithValueField(0, 32, FieldMode.Read, valueProviderCallback: _ => SourceLevels(i), name: $"APP_INTR_STATUS_{i}"));

            Registers.ProMacInterruptMap.DefineMany(this, SourceCount, (register, i) => register
                .WithValueField(0, 5, out proMaps[i], changeCallback: (_, __) => UpdateInterrupts(),
                    name: RegisterName(Registers.ProMacInterruptMap, i))
                .WithReservedBits(5, 27), resetValue: MapResetValue);

            Registers.AppMacInterruptMap.DefineMany(this, SourceCount, (register, i) => register
                .WithValueField(0, 5, out appMaps[i], changeCallback: (_, __) => UpdateInterrupts(),
                    name: RegisterName(Registers.AppMacInterruptMap, i))
                .WithReservedBits(5, 27), resetValue: MapResetValue);
        }

        // The registers the model takes nothing from: storage, at their reset values
        private void DefineRemainingRegistersAsStorage()
        {
            foreach(Registers register in Enum.GetValues(typeof(Registers)))
            {
                if(!RegistersCollection.HasRegisterAtOffset((long)register))
                {
                    register.Define(this, StorageResetValue(register))
                        .WithValueField(0, 32, name: register.ToString());
                }
            }
        }

        private void SetSource(int source, bool level)
        {
            sources[source] = level;
            UpdateInterrupts();
        }

        // The levels of the sources 32 * word .. 32 * word + 31
        private ulong SourceLevels(int word)
        {
            ulong levels = 0;
            for(var bit = 0; bit < 32 && word * 32 + bit < SourceCount; bit++)
            {
                if(sources[word * 32 + bit])
                {
                    levels |= 1UL << bit;
                }
            }
            return levels;
        }

        private void UpdateInterrupts()
        {
            ulong next = 0;
            for(var source = 0; source < SourceCount; source++)
            {
                if(sources[source])
                {
                    next |= RoutedOutput(proMaps[source], 0) | RoutedOutput(appMaps[source], CpuInterruptCount);
                }
            }
            var changed = next ^ lines;
            lines = next;
            for(var output = 0; output < OutputCount; output++)
            {
                if(((changed >> output) & 1) != 0)
                {
                    Connections[output].Set(((next >> output) & 1) != 0);
                }
            }
        }

        private void ResetBlocks(Registers register, ulong value)
        {
            foreach(var line in ResetLines)
            {
                if(line.Register == register && (value & line.Bit) != 0)
                {
                    BusController.WhatPeripheralIsAt(line.Address)?.Reset();
                }
            }
        }

        private int MmuIndex(long offset) => (int)(offset / 4) % mmu.Length;

        private void FlushProCache()
        {
            CompleteFlush(proCacheFlushEnable, proCacheFlushDone);
            CopyPages();
        }

        private void CopyPages()
        {
            for(var entry = 0; entry < ProMmuEntries; entry++)
            {
                CopyPage(entry);
            }
        }

        private void CopyPage(int entry)
        {
            var value = mmu[entry];
            if((value & MmuInvalid) != 0)
            {
                return;
            }
            var page = (int)(value & MmuPageMask) % flashPages;
            if(windowPages[entry] == page)
            {
                return;
            }
            MappedMemory window;
            long windowOffset;
            if(entry < DromEntries)
            {
                window = dromWindow;
                windowOffset = entry * PageSize;
            }
            else
            {
                var address = InstructionSpaceStart + (entry - DromEntries) * PageSize;
                if(address < IromWindowStart)
                {
                    return;
                }
                window = iromWindow;
                windowOffset = address - IromWindowStart;
            }
            if(windowOffset + PageSize > window.Size)
            {
                return;
            }
            window.WriteBytes(windowOffset, flashMemory.ReadBytes(page * PageSize, (int)PageSize));
            windowPages[entry] = page;
        }

        // The flash reports a program or an erase: the window pages that hold a copy of a page it changed forget it
        private void ForgetChangedPages(long offset, long length)
        {
            var first = offset / PageSize;
            var last = (offset + length - 1) / PageSize;
            for(var i = 0; i < windowPages.Length; i++)
            {
                if(windowPages[i] >= first && windowPages[i] <= last)
                {
                    windowPages[i] = NoPage;
                }
            }
        }

        private ulong lines;
        private IFlagRegisterField proCacheEnabled;
        private IFlagRegisterField proCacheFlushEnable;
        private IFlagRegisterField proCacheFlushDone;
        private IFlagRegisterField appCacheFlushEnable;
        private IFlagRegisterField appCacheFlushDone;

        private readonly MappedMemory flashMemory;
        private readonly int flashPages;
        private readonly MappedMemory dromWindow;
        private readonly MappedMemory iromWindow;
        private readonly bool[] sources = new bool[SourceCount];
        private readonly IValueRegisterField[] proMaps = new IValueRegisterField[SourceCount];
        private readonly IValueRegisterField[] appMaps = new IValueRegisterField[SourceCount];
        private readonly uint[] mmu = new uint[MmuTableEntries];
        // The flash page each PRO MMU entry's window page holds a copy of, NoPage for none
        private readonly int[] windowPages = new int[ProMmuEntries];

        private const int SourceCount = 69;                     // ETS_MAX_INTR_SOURCE
        private const int CpuInterruptCount = 32;
        private const int OutputCount = 2 * CpuInterruptCount;  // the PRO CPU's interrupts, then the APP CPU's
        // All CPU interrupts but the core's internal ones: 6 (timer 0), 7 (software), 11 (profiling), 15, 16 (timers 1,
        // 2), 29 (software)
        private const uint ExternalInterrupts = ~((1u << 6) | (1u << 7) | (1u << 11) | (1u << 15) | (1u << 16) | (1u << 29));
        private const int FromCpuFirstSource = 24;              // ETS_FROM_CPU_INTR0_SOURCE
        private const int FromCpuCount = 4;
        private const int StatusCount = 3;
        private const uint MapResetValue = 16;
        private const uint CacheControlResetValue = 0x10;       // CACHE_FLUSH_ENA
        private const ulong CacheStateIdle = 1;
        private const uint DateValue = 0x1605190;
        // Two MMU tables of 0x2000 bytes, the PRO CPU's at 0x3FF10000 and the APP CPU's at 0x3FF12000; the first 256
        // entries of the PRO CPU's map the flash (DPORT_FLASH_MMU_TABLE_SIZE)
        private const int MmuTableEntries = 0x4000 / 4;
        private const int ProMmuEntries = 256;
        private const int DromEntries = 64;
        private const uint MmuEntryMask = 0x1FF;
        private const uint MmuInvalid = 0x100;                  // DPORT_FLASH_MMU_TABLE_INVALID_VAL
        private const uint MmuPageMask = 0xFF;
        private const long PageSize = 0x10000;
        private const long InstructionSpaceStart = 0x40000000;
        private const long IromWindowStart = 0x400D0000;
        private const int NoPage = -1;

        // The reset bit of a block (soc/dport_reg.h) and the block's address (the TRM's peripheral address map)
        private static readonly (Registers Register, uint Bit, ulong Address)[] ResetLines =
        {
            (Registers.CoreResetEnable, 1u << 7, 0x3FF69000),       // EMAC_RST: the Ethernet MAC, at its DMA registers
            (Registers.PeripResetEnable, 1u << 2, 0x3FF40000),      // UART_RST: UART0
            (Registers.PeripResetEnable, 1u << 4, 0x3FF4F000),      // I2S0_RST
            (Registers.PeripResetEnable, 1u << 5, 0x3FF50000),      // UART1_RST
            (Registers.PeripResetEnable, 1u << 23, 0x3FF6E000),     // UART2_RST
            (Registers.PeriResetEnable, 1u << 1, 0x3FF03000),       // DPORT_PERI_EN_SHA
        };

        // The reset values of dport_reg.h that are not 0, of the storage registers StorageResetValue does not compute
        private static readonly Dictionary<Registers, uint> StorageResetValues = new Dictionary<Registers, uint>
        {
            { Registers.AppcpuControlA, 0x1 },
            { Registers.ProCacheControl1, 0x8FF },
            { Registers.AppCacheControl1, 0x8FF },
            { Registers.MemPdMask, 0x1 },
            { Registers.RomFoControl, 0x3 },
            { Registers.SramFoControl0, 0xFFFFFFFF },
            { Registers.SramFoControl1, 0x1 },
            { Registers.TagFoControl, 0x101 },
            { Registers.AhbMpuTable0, 0xFFFFFFFF },
            { Registers.AhbMpuTable1, 0x1FF },
            { Registers.PeripClockEnable, 0xF9C1E06F },
            { Registers.WifiClockEnable, 0xFFFCE030 },
            { Registers.BtLpckDivInteger, 0xFF },
            { Registers.BtLpckDivFrac, 0x2001001 },
            { Registers.ProCpuRecordControl, 0x100 },
            { Registers.AppCpuRecordControl, 0x100 },
            { Registers.ProIntrusionControl, 0x1 },
            { Registers.AppIntrusionControl, 0x1 },
            { Registers.FrontEndMemPd, 0x5 },
        };

        private enum Registers : long
        {
            ProBootRemapControl         = 0x000, // DPORT_PRO_BOOT_REMAP_CTRL
            AppBootRemapControl         = 0x004, // DPORT_APP_BOOT_REMAP_CTRL
            AccessCheck                 = 0x008, // DPORT_ACCESS_CHECK
            ProDportApbMask0            = 0x00C, // DPORT_PRO_DPORT_APB_MASK0
            ProDportApbMask1            = 0x010, // DPORT_PRO_DPORT_APB_MASK1
            AppDportApbMask0            = 0x014, // DPORT_APP_DPORT_APB_MASK0
            AppDportApbMask1            = 0x018, // DPORT_APP_DPORT_APB_MASK1
            PeriClockEnable             = 0x01C, // DPORT_PERI_CLK_EN
            PeriResetEnable             = 0x020, // DPORT_PERI_RST_EN
            WifiBbCfg                   = 0x024, // DPORT_WIFI_BB_CFG
            WifiBbCfg2                  = 0x028, // DPORT_WIFI_BB_CFG_2
            AppcpuControlA              = 0x02C, // DPORT_APPCPU_CTRL_A
            AppcpuControlB              = 0x030, // DPORT_APPCPU_CTRL_B
            AppcpuControlC              = 0x034, // DPORT_APPCPU_CTRL_C
            AppcpuControlD              = 0x038, // DPORT_APPCPU_CTRL_D
            CpuPerConfig                = 0x03C, // DPORT_CPU_PER_CONF
            ProCacheControl             = 0x040, // DPORT_PRO_CACHE_CTRL
            ProCacheControl1            = 0x044, // DPORT_PRO_CACHE_CTRL1
            ProCacheLock0Addr           = 0x048, // DPORT_PRO_CACHE_LOCK_0_ADDR
            ProCacheLock1Addr           = 0x04C, // DPORT_PRO_CACHE_LOCK_1_ADDR
            ProCacheLock2Addr           = 0x050, // DPORT_PRO_CACHE_LOCK_2_ADDR
            ProCacheLock3Addr           = 0x054, // DPORT_PRO_CACHE_LOCK_3_ADDR
            AppCacheControl             = 0x058, // DPORT_APP_CACHE_CTRL
            AppCacheControl1            = 0x05C, // DPORT_APP_CACHE_CTRL1
            AppCacheLock0Addr           = 0x060, // DPORT_APP_CACHE_LOCK_0_ADDR
            AppCacheLock1Addr           = 0x064, // DPORT_APP_CACHE_LOCK_1_ADDR
            AppCacheLock2Addr           = 0x068, // DPORT_APP_CACHE_LOCK_2_ADDR
            AppCacheLock3Addr           = 0x06C, // DPORT_APP_CACHE_LOCK_3_ADDR
            TracememMuxMode             = 0x070, // DPORT_TRACEMEM_MUX_MODE
            ProTracememEnable           = 0x074, // DPORT_PRO_TRACEMEM_ENA
            AppTracememEnable           = 0x078, // DPORT_APP_TRACEMEM_ENA
            CacheMuxMode                = 0x07C, // DPORT_CACHE_MUX_MODE
            ImmuPageMode                = 0x080, // DPORT_IMMU_PAGE_MODE
            DmmuPageMode                = 0x084, // DPORT_DMMU_PAGE_MODE
            RomMpuEnable                = 0x088, // DPORT_ROM_MPU_ENA
            MemPdMask                   = 0x08C, // DPORT_MEM_PD_MASK
            RomPdControl                = 0x090, // DPORT_ROM_PD_CTRL
            RomFoControl                = 0x094, // DPORT_ROM_FO_CTRL
            SramPdControl0              = 0x098, // DPORT_SRAM_PD_CTRL_0
            SramPdControl1              = 0x09C, // DPORT_SRAM_PD_CTRL_1
            SramFoControl0              = 0x0A0, // DPORT_SRAM_FO_CTRL_0
            SramFoControl1              = 0x0A4, // DPORT_SRAM_FO_CTRL_1
            IramDramAhbSel              = 0x0A8, // DPORT_IRAM_DRAM_AHB_SEL
            TagFoControl                = 0x0AC, // DPORT_TAG_FO_CTRL
            AhbLiteMask                 = 0x0B0, // DPORT_AHB_LITE_MASK
            AhbMpuTable0                = 0x0B4, // DPORT_AHB_MPU_TABLE_0
            AhbMpuTable1                = 0x0B8, // DPORT_AHB_MPU_TABLE_1
            HostInfSel                  = 0x0BC, // DPORT_HOST_INF_SEL
            PeripClockEnable            = 0x0C0, // DPORT_PERIP_CLK_EN
            PeripResetEnable            = 0x0C4, // DPORT_PERIP_RST_EN
            SlaveSpiConfig              = 0x0C8, // DPORT_SLAVE_SPI_CONFIG
            WifiClockEnable             = 0x0CC, // DPORT_WIFI_CLK_EN
            CoreResetEnable             = 0x0D0, // DPORT_CORE_RST_EN
            BtLpckDivInteger            = 0x0D4, // DPORT_BT_LPCK_DIV_INT
            BtLpckDivFrac               = 0x0D8, // DPORT_BT_LPCK_DIV_FRAC
            CpuInterruptFromCpu0        = 0x0DC, // DPORT_CPU_INTR_FROM_CPU_0
            CpuInterruptFromCpu1        = 0x0E0, // DPORT_CPU_INTR_FROM_CPU_1
            CpuInterruptFromCpu2        = 0x0E4, // DPORT_CPU_INTR_FROM_CPU_2
            CpuInterruptFromCpu3        = 0x0E8, // DPORT_CPU_INTR_FROM_CPU_3
            ProInterruptStatus0         = 0x0EC, // DPORT_PRO_INTR_STATUS_0
            ProInterruptStatus1         = 0x0F0, // DPORT_PRO_INTR_STATUS_1
            ProInterruptStatus2         = 0x0F4, // DPORT_PRO_INTR_STATUS_2
            AppInterruptStatus0         = 0x0F8, // DPORT_APP_INTR_STATUS_0
            AppInterruptStatus1         = 0x0FC, // DPORT_APP_INTR_STATUS_1
            AppInterruptStatus2         = 0x100, // DPORT_APP_INTR_STATUS_2
            ProMacInterruptMap          = 0x104, // DPORT_PRO_MAC_INTR_MAP
            ProMacNmiMap                = 0x108, // DPORT_PRO_MAC_NMI_MAP
            ProBbInterruptMap           = 0x10C, // DPORT_PRO_BB_INT_MAP
            ProBtMacInterruptMap        = 0x110, // DPORT_PRO_BT_MAC_INT_MAP
            ProBtBbInterruptMap         = 0x114, // DPORT_PRO_BT_BB_INT_MAP
            ProBtBbNmiMap               = 0x118, // DPORT_PRO_BT_BB_NMI_MAP
            ProRwbtIrqMap               = 0x11C, // DPORT_PRO_RWBT_IRQ_MAP
            ProRwbleIrqMap              = 0x120, // DPORT_PRO_RWBLE_IRQ_MAP
            ProRwbtNmiMap               = 0x124, // DPORT_PRO_RWBT_NMI_MAP
            ProRwbleNmiMap              = 0x128, // DPORT_PRO_RWBLE_NMI_MAP
            ProSlc0InterruptMap         = 0x12C, // DPORT_PRO_SLC0_INTR_MAP
            ProSlc1InterruptMap         = 0x130, // DPORT_PRO_SLC1_INTR_MAP
            ProUhci0InterruptMap        = 0x134, // DPORT_PRO_UHCI0_INTR_MAP
            ProUhci1InterruptMap        = 0x138, // DPORT_PRO_UHCI1_INTR_MAP
            ProTgT0LevelInterruptMap    = 0x13C, // DPORT_PRO_TG_T0_LEVEL_INT_MAP
            ProTgT1LevelInterruptMap    = 0x140, // DPORT_PRO_TG_T1_LEVEL_INT_MAP
            ProTgWdtLevelInterruptMap   = 0x144, // DPORT_PRO_TG_WDT_LEVEL_INT_MAP
            ProTgLactLevelInterruptMap  = 0x148, // DPORT_PRO_TG_LACT_LEVEL_INT_MAP
            ProTg1T0LevelInterruptMap   = 0x14C, // DPORT_PRO_TG1_T0_LEVEL_INT_MAP
            ProTg1T1LevelInterruptMap   = 0x150, // DPORT_PRO_TG1_T1_LEVEL_INT_MAP
            ProTg1WdtLevelInterruptMap  = 0x154, // DPORT_PRO_TG1_WDT_LEVEL_INT_MAP
            ProTg1LactLevelInterruptMap = 0x158, // DPORT_PRO_TG1_LACT_LEVEL_INT_MAP
            ProGpioInterruptMap         = 0x15C, // DPORT_PRO_GPIO_INTERRUPT_MAP
            ProGpioInterruptNmiMap      = 0x160, // DPORT_PRO_GPIO_INTERRUPT_NMI_MAP
            ProCpuInterruptFromCpu0Map  = 0x164, // DPORT_PRO_CPU_INTR_FROM_CPU_0_MAP
            ProCpuInterruptFromCpu1Map  = 0x168, // DPORT_PRO_CPU_INTR_FROM_CPU_1_MAP
            ProCpuInterruptFromCpu2Map  = 0x16C, // DPORT_PRO_CPU_INTR_FROM_CPU_2_MAP
            ProCpuInterruptFromCpu3Map  = 0x170, // DPORT_PRO_CPU_INTR_FROM_CPU_3_MAP
            ProSpiInterrupt0Map         = 0x174, // DPORT_PRO_SPI_INTR_0_MAP
            ProSpiInterrupt1Map         = 0x178, // DPORT_PRO_SPI_INTR_1_MAP
            ProSpiInterrupt2Map         = 0x17C, // DPORT_PRO_SPI_INTR_2_MAP
            ProSpiInterrupt3Map         = 0x180, // DPORT_PRO_SPI_INTR_3_MAP
            ProI2s0InterruptMap         = 0x184, // DPORT_PRO_I2S0_INT_MAP
            ProI2s1InterruptMap         = 0x188, // DPORT_PRO_I2S1_INT_MAP
            ProUartInterruptMap         = 0x18C, // DPORT_PRO_UART_INTR_MAP
            ProUart1InterruptMap        = 0x190, // DPORT_PRO_UART1_INTR_MAP
            ProUart2InterruptMap        = 0x194, // DPORT_PRO_UART2_INTR_MAP
            ProSdioHostInterruptMap     = 0x198, // DPORT_PRO_SDIO_HOST_INTERRUPT_MAP
            ProEmacInterruptMap         = 0x19C, // DPORT_PRO_EMAC_INT_MAP
            ProPwm0InterruptMap         = 0x1A0, // DPORT_PRO_PWM0_INTR_MAP
            ProPwm1InterruptMap         = 0x1A4, // DPORT_PRO_PWM1_INTR_MAP
            ProPwm2InterruptMap         = 0x1A8, // DPORT_PRO_PWM2_INTR_MAP
            ProPwm3InterruptMap         = 0x1AC, // DPORT_PRO_PWM3_INTR_MAP
            ProLedcInterruptMap         = 0x1B0, // DPORT_PRO_LEDC_INT_MAP
            ProEfuseInterruptMap        = 0x1B4, // DPORT_PRO_EFUSE_INT_MAP
            ProCanInterruptMap          = 0x1B8, // DPORT_PRO_CAN_INT_MAP
            ProRtcCoreInterruptMap      = 0x1BC, // DPORT_PRO_RTC_CORE_INTR_MAP
            ProRmtInterruptMap          = 0x1C0, // DPORT_PRO_RMT_INTR_MAP
            ProPcntInterruptMap         = 0x1C4, // DPORT_PRO_PCNT_INTR_MAP
            ProI2cExt0InterruptMap      = 0x1C8, // DPORT_PRO_I2C_EXT0_INTR_MAP
            ProI2cExt1InterruptMap      = 0x1CC, // DPORT_PRO_I2C_EXT1_INTR_MAP
            ProRsaInterruptMap          = 0x1D0, // DPORT_PRO_RSA_INTR_MAP
            ProSpi1DmaInterruptMap      = 0x1D4, // DPORT_PRO_SPI1_DMA_INT_MAP
            ProSpi2DmaInterruptMap      = 0x1D8, // DPORT_PRO_SPI2_DMA_INT_MAP
            ProSpi3DmaInterruptMap      = 0x1DC, // DPORT_PRO_SPI3_DMA_INT_MAP
            ProWdgInterruptMap          = 0x1E0, // DPORT_PRO_WDG_INT_MAP
            ProTimerInterrupt1Map       = 0x1E4, // DPORT_PRO_TIMER_INT1_MAP
            ProTimerInterrupt2Map       = 0x1E8, // DPORT_PRO_TIMER_INT2_MAP
            ProTgT0EdgeInterruptMap     = 0x1EC, // DPORT_PRO_TG_T0_EDGE_INT_MAP
            ProTgT1EdgeInterruptMap     = 0x1F0, // DPORT_PRO_TG_T1_EDGE_INT_MAP
            ProTgWdtEdgeInterruptMap    = 0x1F4, // DPORT_PRO_TG_WDT_EDGE_INT_MAP
            ProTgLactEdgeInterruptMap   = 0x1F8, // DPORT_PRO_TG_LACT_EDGE_INT_MAP
            ProTg1T0EdgeInterruptMap    = 0x1FC, // DPORT_PRO_TG1_T0_EDGE_INT_MAP
            ProTg1T1EdgeInterruptMap    = 0x200, // DPORT_PRO_TG1_T1_EDGE_INT_MAP
            ProTg1WdtEdgeInterruptMap   = 0x204, // DPORT_PRO_TG1_WDT_EDGE_INT_MAP
            ProTg1LactEdgeInterruptMap  = 0x208, // DPORT_PRO_TG1_LACT_EDGE_INT_MAP
            ProMmuIaInterruptMap        = 0x20C, // DPORT_PRO_MMU_IA_INT_MAP
            ProMpuIaInterruptMap        = 0x210, // DPORT_PRO_MPU_IA_INT_MAP
            ProCacheIaInterruptMap      = 0x214, // DPORT_PRO_CACHE_IA_INT_MAP
            AppMacInterruptMap          = 0x218, // DPORT_APP_MAC_INTR_MAP
            AppMacNmiMap                = 0x21C, // DPORT_APP_MAC_NMI_MAP
            AppBbInterruptMap           = 0x220, // DPORT_APP_BB_INT_MAP
            AppBtMacInterruptMap        = 0x224, // DPORT_APP_BT_MAC_INT_MAP
            AppBtBbInterruptMap         = 0x228, // DPORT_APP_BT_BB_INT_MAP
            AppBtBbNmiMap               = 0x22C, // DPORT_APP_BT_BB_NMI_MAP
            AppRwbtIrqMap               = 0x230, // DPORT_APP_RWBT_IRQ_MAP
            AppRwbleIrqMap              = 0x234, // DPORT_APP_RWBLE_IRQ_MAP
            AppRwbtNmiMap               = 0x238, // DPORT_APP_RWBT_NMI_MAP
            AppRwbleNmiMap              = 0x23C, // DPORT_APP_RWBLE_NMI_MAP
            AppSlc0InterruptMap         = 0x240, // DPORT_APP_SLC0_INTR_MAP
            AppSlc1InterruptMap         = 0x244, // DPORT_APP_SLC1_INTR_MAP
            AppUhci0InterruptMap        = 0x248, // DPORT_APP_UHCI0_INTR_MAP
            AppUhci1InterruptMap        = 0x24C, // DPORT_APP_UHCI1_INTR_MAP
            AppTgT0LevelInterruptMap    = 0x250, // DPORT_APP_TG_T0_LEVEL_INT_MAP
            AppTgT1LevelInterruptMap    = 0x254, // DPORT_APP_TG_T1_LEVEL_INT_MAP
            AppTgWdtLevelInterruptMap   = 0x258, // DPORT_APP_TG_WDT_LEVEL_INT_MAP
            AppTgLactLevelInterruptMap  = 0x25C, // DPORT_APP_TG_LACT_LEVEL_INT_MAP
            AppTg1T0LevelInterruptMap   = 0x260, // DPORT_APP_TG1_T0_LEVEL_INT_MAP
            AppTg1T1LevelInterruptMap   = 0x264, // DPORT_APP_TG1_T1_LEVEL_INT_MAP
            AppTg1WdtLevelInterruptMap  = 0x268, // DPORT_APP_TG1_WDT_LEVEL_INT_MAP
            AppTg1LactLevelInterruptMap = 0x26C, // DPORT_APP_TG1_LACT_LEVEL_INT_MAP
            AppGpioInterruptMap         = 0x270, // DPORT_APP_GPIO_INTERRUPT_MAP
            AppGpioInterruptNmiMap      = 0x274, // DPORT_APP_GPIO_INTERRUPT_NMI_MAP
            AppCpuInterruptFromCpu0Map  = 0x278, // DPORT_APP_CPU_INTR_FROM_CPU_0_MAP
            AppCpuInterruptFromCpu1Map  = 0x27C, // DPORT_APP_CPU_INTR_FROM_CPU_1_MAP
            AppCpuInterruptFromCpu2Map  = 0x280, // DPORT_APP_CPU_INTR_FROM_CPU_2_MAP
            AppCpuInterruptFromCpu3Map  = 0x284, // DPORT_APP_CPU_INTR_FROM_CPU_3_MAP
            AppSpiInterrupt0Map         = 0x288, // DPORT_APP_SPI_INTR_0_MAP
            AppSpiInterrupt1Map         = 0x28C, // DPORT_APP_SPI_INTR_1_MAP
            AppSpiInterrupt2Map         = 0x290, // DPORT_APP_SPI_INTR_2_MAP
            AppSpiInterrupt3Map         = 0x294, // DPORT_APP_SPI_INTR_3_MAP
            AppI2s0InterruptMap         = 0x298, // DPORT_APP_I2S0_INT_MAP
            AppI2s1InterruptMap         = 0x29C, // DPORT_APP_I2S1_INT_MAP
            AppUartInterruptMap         = 0x2A0, // DPORT_APP_UART_INTR_MAP
            AppUart1InterruptMap        = 0x2A4, // DPORT_APP_UART1_INTR_MAP
            AppUart2InterruptMap        = 0x2A8, // DPORT_APP_UART2_INTR_MAP
            AppSdioHostInterruptMap     = 0x2AC, // DPORT_APP_SDIO_HOST_INTERRUPT_MAP
            AppEmacInterruptMap         = 0x2B0, // DPORT_APP_EMAC_INT_MAP
            AppPwm0InterruptMap         = 0x2B4, // DPORT_APP_PWM0_INTR_MAP
            AppPwm1InterruptMap         = 0x2B8, // DPORT_APP_PWM1_INTR_MAP
            AppPwm2InterruptMap         = 0x2BC, // DPORT_APP_PWM2_INTR_MAP
            AppPwm3InterruptMap         = 0x2C0, // DPORT_APP_PWM3_INTR_MAP
            AppLedcInterruptMap         = 0x2C4, // DPORT_APP_LEDC_INT_MAP
            AppEfuseInterruptMap        = 0x2C8, // DPORT_APP_EFUSE_INT_MAP
            AppCanInterruptMap          = 0x2CC, // DPORT_APP_CAN_INT_MAP
            AppRtcCoreInterruptMap      = 0x2D0, // DPORT_APP_RTC_CORE_INTR_MAP
            AppRmtInterruptMap          = 0x2D4, // DPORT_APP_RMT_INTR_MAP
            AppPcntInterruptMap         = 0x2D8, // DPORT_APP_PCNT_INTR_MAP
            AppI2cExt0InterruptMap      = 0x2DC, // DPORT_APP_I2C_EXT0_INTR_MAP
            AppI2cExt1InterruptMap      = 0x2E0, // DPORT_APP_I2C_EXT1_INTR_MAP
            AppRsaInterruptMap          = 0x2E4, // DPORT_APP_RSA_INTR_MAP
            AppSpi1DmaInterruptMap      = 0x2E8, // DPORT_APP_SPI1_DMA_INT_MAP
            AppSpi2DmaInterruptMap      = 0x2EC, // DPORT_APP_SPI2_DMA_INT_MAP
            AppSpi3DmaInterruptMap      = 0x2F0, // DPORT_APP_SPI3_DMA_INT_MAP
            AppWdgInterruptMap          = 0x2F4, // DPORT_APP_WDG_INT_MAP
            AppTimerInterrupt1Map       = 0x2F8, // DPORT_APP_TIMER_INT1_MAP
            AppTimerInterrupt2Map       = 0x2FC, // DPORT_APP_TIMER_INT2_MAP
            AppTgT0EdgeInterruptMap     = 0x300, // DPORT_APP_TG_T0_EDGE_INT_MAP
            AppTgT1EdgeInterruptMap     = 0x304, // DPORT_APP_TG_T1_EDGE_INT_MAP
            AppTgWdtEdgeInterruptMap    = 0x308, // DPORT_APP_TG_WDT_EDGE_INT_MAP
            AppTgLactEdgeInterruptMap   = 0x30C, // DPORT_APP_TG_LACT_EDGE_INT_MAP
            AppTg1T0EdgeInterruptMap    = 0x310, // DPORT_APP_TG1_T0_EDGE_INT_MAP
            AppTg1T1EdgeInterruptMap    = 0x314, // DPORT_APP_TG1_T1_EDGE_INT_MAP
            AppTg1WdtEdgeInterruptMap   = 0x318, // DPORT_APP_TG1_WDT_EDGE_INT_MAP
            AppTg1LactEdgeInterruptMap  = 0x31C, // DPORT_APP_TG1_LACT_EDGE_INT_MAP
            AppMmuIaInterruptMap        = 0x320, // DPORT_APP_MMU_IA_INT_MAP
            AppMpuIaInterruptMap        = 0x324, // DPORT_APP_MPU_IA_INT_MAP
            AppCacheIaInterruptMap      = 0x328, // DPORT_APP_CACHE_IA_INT_MAP
            AhbliteMpuTableUart         = 0x32C, // DPORT_AHBLITE_MPU_TABLE_UART
            AhbliteMpuTableSpi1         = 0x330, // DPORT_AHBLITE_MPU_TABLE_SPI1
            AhbliteMpuTableSpi0         = 0x334, // DPORT_AHBLITE_MPU_TABLE_SPI0
            AhbliteMpuTableGpio         = 0x338, // DPORT_AHBLITE_MPU_TABLE_GPIO
            AhbliteMpuTableFe2          = 0x33C, // DPORT_AHBLITE_MPU_TABLE_FE2
            AhbliteMpuTableFe           = 0x340, // DPORT_AHBLITE_MPU_TABLE_FE
            AhbliteMpuTableTimer        = 0x344, // DPORT_AHBLITE_MPU_TABLE_TIMER
            AhbliteMpuTableRtc          = 0x348, // DPORT_AHBLITE_MPU_TABLE_RTC
            AhbliteMpuTableIoMux        = 0x34C, // DPORT_AHBLITE_MPU_TABLE_IO_MUX
            AhbliteMpuTableWdg          = 0x350, // DPORT_AHBLITE_MPU_TABLE_WDG
            AhbliteMpuTableHinf         = 0x354, // DPORT_AHBLITE_MPU_TABLE_HINF
            AhbliteMpuTableUhci1        = 0x358, // DPORT_AHBLITE_MPU_TABLE_UHCI1
            AhbliteMpuTableMisc         = 0x35C, // DPORT_AHBLITE_MPU_TABLE_MISC
            AhbliteMpuTableI2c          = 0x360, // DPORT_AHBLITE_MPU_TABLE_I2C
            AhbliteMpuTableI2s0         = 0x364, // DPORT_AHBLITE_MPU_TABLE_I2S0
            AhbliteMpuTableUart1        = 0x368, // DPORT_AHBLITE_MPU_TABLE_UART1
            AhbliteMpuTableBt           = 0x36C, // DPORT_AHBLITE_MPU_TABLE_BT
            AhbliteMpuTableBtBuffer     = 0x370, // DPORT_AHBLITE_MPU_TABLE_BT_BUFFER
            AhbliteMpuTableI2cExt0      = 0x374, // DPORT_AHBLITE_MPU_TABLE_I2C_EXT0
            AhbliteMpuTableUhci0        = 0x378, // DPORT_AHBLITE_MPU_TABLE_UHCI0
            AhbliteMpuTableSlchost      = 0x37C, // DPORT_AHBLITE_MPU_TABLE_SLCHOST
            AhbliteMpuTableRmt          = 0x380, // DPORT_AHBLITE_MPU_TABLE_RMT
            AhbliteMpuTablePcnt         = 0x384, // DPORT_AHBLITE_MPU_TABLE_PCNT
            AhbliteMpuTableSlc          = 0x388, // DPORT_AHBLITE_MPU_TABLE_SLC
            AhbliteMpuTableLedc         = 0x38C, // DPORT_AHBLITE_MPU_TABLE_LEDC
            AhbliteMpuTableEfuse        = 0x390, // DPORT_AHBLITE_MPU_TABLE_EFUSE
            AhbliteMpuTableSpiEncrypt   = 0x394, // DPORT_AHBLITE_MPU_TABLE_SPI_ENCRYPT
            AhbliteMpuTableBb           = 0x398, // DPORT_AHBLITE_MPU_TABLE_BB
            AhbliteMpuTablePwm0         = 0x39C, // DPORT_AHBLITE_MPU_TABLE_PWM0
            AhbliteMpuTableTimergroup   = 0x3A0, // DPORT_AHBLITE_MPU_TABLE_TIMERGROUP
            AhbliteMpuTableTimergroup1  = 0x3A4, // DPORT_AHBLITE_MPU_TABLE_TIMERGROUP1
            AhbliteMpuTableSpi2         = 0x3A8, // DPORT_AHBLITE_MPU_TABLE_SPI2
            AhbliteMpuTableSpi3         = 0x3AC, // DPORT_AHBLITE_MPU_TABLE_SPI3
            AhbliteMpuTableApbControl   = 0x3B0, // DPORT_AHBLITE_MPU_TABLE_APB_CTRL
            AhbliteMpuTableI2cExt1      = 0x3B4, // DPORT_AHBLITE_MPU_TABLE_I2C_EXT1
            AhbliteMpuTableSdioHost     = 0x3B8, // DPORT_AHBLITE_MPU_TABLE_SDIO_HOST
            AhbliteMpuTableEmac         = 0x3BC, // DPORT_AHBLITE_MPU_TABLE_EMAC
            AhbliteMpuTableCan          = 0x3C0, // DPORT_AHBLITE_MPU_TABLE_CAN
            AhbliteMpuTablePwm1         = 0x3C4, // DPORT_AHBLITE_MPU_TABLE_PWM1
            AhbliteMpuTableI2s1         = 0x3C8, // DPORT_AHBLITE_MPU_TABLE_I2S1
            AhbliteMpuTableUart2        = 0x3CC, // DPORT_AHBLITE_MPU_TABLE_UART2
            AhbliteMpuTablePwm2         = 0x3D0, // DPORT_AHBLITE_MPU_TABLE_PWM2
            AhbliteMpuTablePwm3         = 0x3D4, // DPORT_AHBLITE_MPU_TABLE_PWM3
            AhbliteMpuTableRwbt         = 0x3D8, // DPORT_AHBLITE_MPU_TABLE_RWBT
            AhbliteMpuTableBtmac        = 0x3DC, // DPORT_AHBLITE_MPU_TABLE_BTMAC
            AhbliteMpuTableWifimac      = 0x3E0, // DPORT_AHBLITE_MPU_TABLE_WIFIMAC
            AhbliteMpuTablePwr          = 0x3E4, // DPORT_AHBLITE_MPU_TABLE_PWR
            MemAccessDebug0             = 0x3E8, // DPORT_MEM_ACCESS_DBUG0
            MemAccessDebug1             = 0x3EC, // DPORT_MEM_ACCESS_DBUG1
            ProDcacheDebug0             = 0x3F0, // DPORT_PRO_DCACHE_DBUG0
            ProDcacheDebug1             = 0x3F4, // DPORT_PRO_DCACHE_DBUG1
            ProDcacheDebug2             = 0x3F8, // DPORT_PRO_DCACHE_DBUG2
            ProDcacheDebug3             = 0x3FC, // DPORT_PRO_DCACHE_DBUG3
            ProDcacheDebug4             = 0x400, // DPORT_PRO_DCACHE_DBUG4
            ProDcacheDebug5             = 0x404, // DPORT_PRO_DCACHE_DBUG5
            ProDcacheDebug6             = 0x408, // DPORT_PRO_DCACHE_DBUG6
            ProDcacheDebug7             = 0x40C, // DPORT_PRO_DCACHE_DBUG7
            ProDcacheDebug8             = 0x410, // DPORT_PRO_DCACHE_DBUG8
            ProDcacheDebug9             = 0x414, // DPORT_PRO_DCACHE_DBUG9
            AppDcacheDebug0             = 0x418, // DPORT_APP_DCACHE_DBUG0
            AppDcacheDebug1             = 0x41C, // DPORT_APP_DCACHE_DBUG1
            AppDcacheDebug2             = 0x420, // DPORT_APP_DCACHE_DBUG2
            AppDcacheDebug3             = 0x424, // DPORT_APP_DCACHE_DBUG3
            AppDcacheDebug4             = 0x428, // DPORT_APP_DCACHE_DBUG4
            AppDcacheDebug5             = 0x42C, // DPORT_APP_DCACHE_DBUG5
            AppDcacheDebug6             = 0x430, // DPORT_APP_DCACHE_DBUG6
            AppDcacheDebug7             = 0x434, // DPORT_APP_DCACHE_DBUG7
            AppDcacheDebug8             = 0x438, // DPORT_APP_DCACHE_DBUG8
            AppDcacheDebug9             = 0x43C, // DPORT_APP_DCACHE_DBUG9
            ProCpuRecordControl         = 0x440, // DPORT_PRO_CPU_RECORD_CTRL
            ProCpuRecordStatus          = 0x444, // DPORT_PRO_CPU_RECORD_STATUS
            ProCpuRecordPid             = 0x448, // DPORT_PRO_CPU_RECORD_PID
            ProCpuRecordPdebuginst      = 0x44C, // DPORT_PRO_CPU_RECORD_PDEBUGINST
            ProCpuRecordPdebugstatus    = 0x450, // DPORT_PRO_CPU_RECORD_PDEBUGSTATUS
            ProCpuRecordPdebugdata      = 0x454, // DPORT_PRO_CPU_RECORD_PDEBUGDATA
            ProCpuRecordPdebugpc        = 0x458, // DPORT_PRO_CPU_RECORD_PDEBUGPC
            ProCpuRecordPdebugls0stat   = 0x45C, // DPORT_PRO_CPU_RECORD_PDEBUGLS0STAT
            ProCpuRecordPdebugls0addr   = 0x460, // DPORT_PRO_CPU_RECORD_PDEBUGLS0ADDR
            ProCpuRecordPdebugls0data   = 0x464, // DPORT_PRO_CPU_RECORD_PDEBUGLS0DATA
            AppCpuRecordControl         = 0x468, // DPORT_APP_CPU_RECORD_CTRL
            AppCpuRecordStatus          = 0x46C, // DPORT_APP_CPU_RECORD_STATUS
            AppCpuRecordPid             = 0x470, // DPORT_APP_CPU_RECORD_PID
            AppCpuRecordPdebuginst      = 0x474, // DPORT_APP_CPU_RECORD_PDEBUGINST
            AppCpuRecordPdebugstatus    = 0x478, // DPORT_APP_CPU_RECORD_PDEBUGSTATUS
            AppCpuRecordPdebugdata      = 0x47C, // DPORT_APP_CPU_RECORD_PDEBUGDATA
            AppCpuRecordPdebugpc        = 0x480, // DPORT_APP_CPU_RECORD_PDEBUGPC
            AppCpuRecordPdebugls0stat   = 0x484, // DPORT_APP_CPU_RECORD_PDEBUGLS0STAT
            AppCpuRecordPdebugls0addr   = 0x488, // DPORT_APP_CPU_RECORD_PDEBUGLS0ADDR
            AppCpuRecordPdebugls0data   = 0x48C, // DPORT_APP_CPU_RECORD_PDEBUGLS0DATA
            RsaPdControl                = 0x490, // DPORT_RSA_PD_CTRL
            RomMpuTable0                = 0x494, // DPORT_ROM_MPU_TABLE0
            RomMpuTable1                = 0x498, // DPORT_ROM_MPU_TABLE1
            RomMpuTable2                = 0x49C, // DPORT_ROM_MPU_TABLE2
            RomMpuTable3                = 0x4A0, // DPORT_ROM_MPU_TABLE3
            ShromMpuTable0              = 0x4A4, // DPORT_SHROM_MPU_TABLE0
            ShromMpuTable1              = 0x4A8, // DPORT_SHROM_MPU_TABLE1
            ShromMpuTable2              = 0x4AC, // DPORT_SHROM_MPU_TABLE2
            ShromMpuTable3              = 0x4B0, // DPORT_SHROM_MPU_TABLE3
            ShromMpuTable4              = 0x4B4, // DPORT_SHROM_MPU_TABLE4
            ShromMpuTable5              = 0x4B8, // DPORT_SHROM_MPU_TABLE5
            ShromMpuTable6              = 0x4BC, // DPORT_SHROM_MPU_TABLE6
            ShromMpuTable7              = 0x4C0, // DPORT_SHROM_MPU_TABLE7
            ShromMpuTable8              = 0x4C4, // DPORT_SHROM_MPU_TABLE8
            ShromMpuTable9              = 0x4C8, // DPORT_SHROM_MPU_TABLE9
            ShromMpuTable10             = 0x4CC, // DPORT_SHROM_MPU_TABLE10
            ShromMpuTable11             = 0x4D0, // DPORT_SHROM_MPU_TABLE11
            ShromMpuTable12             = 0x4D4, // DPORT_SHROM_MPU_TABLE12
            ShromMpuTable13             = 0x4D8, // DPORT_SHROM_MPU_TABLE13
            ShromMpuTable14             = 0x4DC, // DPORT_SHROM_MPU_TABLE14
            ShromMpuTable15             = 0x4E0, // DPORT_SHROM_MPU_TABLE15
            ShromMpuTable16             = 0x4E4, // DPORT_SHROM_MPU_TABLE16
            ShromMpuTable17             = 0x4E8, // DPORT_SHROM_MPU_TABLE17
            ShromMpuTable18             = 0x4EC, // DPORT_SHROM_MPU_TABLE18
            ShromMpuTable19             = 0x4F0, // DPORT_SHROM_MPU_TABLE19
            ShromMpuTable20             = 0x4F4, // DPORT_SHROM_MPU_TABLE20
            ShromMpuTable21             = 0x4F8, // DPORT_SHROM_MPU_TABLE21
            ShromMpuTable22             = 0x4FC, // DPORT_SHROM_MPU_TABLE22
            ShromMpuTable23             = 0x500, // DPORT_SHROM_MPU_TABLE23
            ImmuTable0                  = 0x504, // DPORT_IMMU_TABLE0
            ImmuTable1                  = 0x508, // DPORT_IMMU_TABLE1
            ImmuTable2                  = 0x50C, // DPORT_IMMU_TABLE2
            ImmuTable3                  = 0x510, // DPORT_IMMU_TABLE3
            ImmuTable4                  = 0x514, // DPORT_IMMU_TABLE4
            ImmuTable5                  = 0x518, // DPORT_IMMU_TABLE5
            ImmuTable6                  = 0x51C, // DPORT_IMMU_TABLE6
            ImmuTable7                  = 0x520, // DPORT_IMMU_TABLE7
            ImmuTable8                  = 0x524, // DPORT_IMMU_TABLE8
            ImmuTable9                  = 0x528, // DPORT_IMMU_TABLE9
            ImmuTable10                 = 0x52C, // DPORT_IMMU_TABLE10
            ImmuTable11                 = 0x530, // DPORT_IMMU_TABLE11
            ImmuTable12                 = 0x534, // DPORT_IMMU_TABLE12
            ImmuTable13                 = 0x538, // DPORT_IMMU_TABLE13
            ImmuTable14                 = 0x53C, // DPORT_IMMU_TABLE14
            ImmuTable15                 = 0x540, // DPORT_IMMU_TABLE15
            DmmuTable0                  = 0x544, // DPORT_DMMU_TABLE0
            DmmuTable1                  = 0x548, // DPORT_DMMU_TABLE1
            DmmuTable2                  = 0x54C, // DPORT_DMMU_TABLE2
            DmmuTable3                  = 0x550, // DPORT_DMMU_TABLE3
            DmmuTable4                  = 0x554, // DPORT_DMMU_TABLE4
            DmmuTable5                  = 0x558, // DPORT_DMMU_TABLE5
            DmmuTable6                  = 0x55C, // DPORT_DMMU_TABLE6
            DmmuTable7                  = 0x560, // DPORT_DMMU_TABLE7
            DmmuTable8                  = 0x564, // DPORT_DMMU_TABLE8
            DmmuTable9                  = 0x568, // DPORT_DMMU_TABLE9
            DmmuTable10                 = 0x56C, // DPORT_DMMU_TABLE10
            DmmuTable11                 = 0x570, // DPORT_DMMU_TABLE11
            DmmuTable12                 = 0x574, // DPORT_DMMU_TABLE12
            DmmuTable13                 = 0x578, // DPORT_DMMU_TABLE13
            DmmuTable14                 = 0x57C, // DPORT_DMMU_TABLE14
            DmmuTable15                 = 0x580, // DPORT_DMMU_TABLE15
            ProIntrusionControl         = 0x584, // DPORT_PRO_INTRUSION_CTRL
            ProIntrusionStatus          = 0x588, // DPORT_PRO_INTRUSION_STATUS
            AppIntrusionControl         = 0x58C, // DPORT_APP_INTRUSION_CTRL
            AppIntrusionStatus          = 0x590, // DPORT_APP_INTRUSION_STATUS
            FrontEndMemPd               = 0x594, // DPORT_FRONT_END_MEM_PD
            MmuIaInterruptEnable        = 0x598, // DPORT_MMU_IA_INT_EN
            MpuIaInterruptEnable        = 0x59C, // DPORT_MPU_IA_INT_EN
            CacheIaInterruptEnable      = 0x5A0, // DPORT_CACHE_IA_INT_EN
            SecureBootControl           = 0x5A4, // DPORT_SECURE_BOOT_CTRL
            SpiDmaChanSel               = 0x5A8, // DPORT_SPI_DMA_CHAN_SEL
            ProVecbaseControl           = 0x5AC, // DPORT_PRO_VECBASE_CTRL
            ProVecbaseSet               = 0x5B0, // DPORT_PRO_VECBASE_SET
            AppVecbaseControl           = 0x5B4, // DPORT_APP_VECBASE_CTRL
            AppVecbaseSet               = 0x5B8, // DPORT_APP_VECBASE_SET
            Date                        = 0xFFC, // DPORT_DATE
        }
    }
}
