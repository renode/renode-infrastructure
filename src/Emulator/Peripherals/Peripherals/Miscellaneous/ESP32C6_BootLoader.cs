//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// Stands in for the ROM startup and the ESP-IDF second-stage bootloader, which are not emulated.
//
// What they would leave behind is recorded as steps:
//   LoadApplication(flash image, offset): application segments in RAM, MMU entries, RTC watchdog, PC/SP
//     (esptool "firmware image format": 8 + 16 byte header, then load address, length and data of each segment)
//   ApplyFirmwareHooks(elf):    addresses of the application used by the other models (vector table, panic store,
//                               radio stubs, BLE controller)
//   LoadRomData(rom elf):       initial content of the ROM .data sections
//   LoadSegment(file, address), Write(address, value), Start(entry, stack): the same steps one by one
// References: ESP-IDF v5.3.1 components/bootloader_support/src/bootloader_utility.c (MMU entries),
//   bootloader_init.c / bootloader_config_wdt (RTC watchdog), soc/esp32c6/include/soc/soc.h (ROM stack, DRAM range),
//   soc/Kconfig (MMU page size from the flash size)
// Everything is applied at once and again after every machine reset (EN pin, software reset, watchdog, deep sleep
// wake-up), including after a saved state was loaded. Memory that the firmware expects to survive a reset
// (flash, no-init RAM) is not touched. As the real bootloader does (esp_image_format.c should_load), segments in
// the RTC memory (LP SRAM, RTC_DATA_ATTR) are not loaded again after a deep sleep reset (LP_CLKRST cause 0x05).
//
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Antmicro.Migrant.Hooks;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Wireless;
using Antmicro.Renode.Utilities;

using ELFSharp.ELF;
using ELFSharp.ELF.Sections;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public class ESP32C6_BootLoader : IDoubleWordPeripheral, IKnownSize
    {
        public ESP32C6_BootLoader(IMachine machine, BaseRiscV cpu, ESP32C6_LpClkRst clkrst = null,
            ESP32C6_PlicMx plicMx = null, ESP32C6_CpuExtensions cpuExtensions = null, ESP32C6_BleController ble = null)
        {
            this.machine = machine;
            this.cpu = cpu;
            this.clkrst = clkrst;
            this.plicMx = plicMx;
            this.cpuExtensions = cpuExtensions;
            this.ble = ble;
            machine.MachineReset += OnMachineReset;
        }

        /// <summary>
        /// Does what the second-stage bootloader leaves behind for the application at appOffset of a flash image
        /// (esptool "firmware image format"): RAM segments loaded, flash segments mapped by the MMU, entry 255 on
        /// the start of the partition, PC/SP set, and the RTC watchdog armed for watchdogMs (0: not armed).
        /// Load the same image into the flash first (sysbus.spi1 LoadImage). Replaces the recorded steps.
        /// </summary>
        public void LoadApplication(ReadFilePath flashImage, ulong appOffset = 0x10000, uint watchdogMs = 9000)
        {
            var flash = File.ReadAllBytes(flashImage);
            if(appOffset + HeaderLength > (ulong)flash.Length || flash[appOffset] != ImageMagic)
            {
                throw new RecoverableException($"no ESP application image at 0x{appOffset:X} of {flashImage}");
            }
            var offset = (int)appOffset;
            var segments = flash[offset + 1];
            // Header byte 3, high nibble = flash size; the MMU page follows it (soc/Kconfig MMU_PAGE_SIZE)
            var flashSize = flash[offset + 3] >> 4;
            var page = flashSize == 0 ? 0x4000u : flashSize == 1 ? 0x8000u : 0x10000u;
            var pageCode = page == 0x10000 ? 0u : page == 0x8000 ? 1u : 2u;
            var entryPoint = BitConverter.ToUInt32(flash, offset + 4);
            Write(MmuPowerCtrl, pageCode << 3);
            var position = offset + HeaderLength;
            ulong? firstFlashSegment = null;
            for(var i = 0; i < segments; i++)
            {
                var address = BitConverter.ToUInt32(flash, position);
                var length = BitConverter.ToInt32(flash, position + 4);
                position += 8;
                if(address >= FlashWindowLow && address < FlashWindowHigh)
                {
                    var flashAddress = (uint)position;
                    if(address % page != flashAddress % page)
                    {
                        throw new RecoverableException($"segment {i}: 0x{address:X8} and flash 0x{flashAddress:X} not page aligned");
                    }
                    firstFlashSegment = firstFlashSegment ?? flashAddress;
                    var virtualPage = address & ~(page - 1);
                    var flashPage = flashAddress & ~(page - 1);
                    var pages = (address - virtualPage + (uint)length + page - 1) / page;
                    for(var k = 0u; k < pages; k++)
                    {
                        Write(MmuItemIndex, (virtualPage - FlashWindowLow) / page + k);
                        Write(MmuItemContent, (flashPage / page + k) | MmuValid);
                    }
                }
                else
                {
                    var data = new byte[length];
                    Array.Copy(flash, position, data, 0, length);
                    AddSegment(address, data);
                }
                position += length;
            }
            if(firstFlashSegment.HasValue)
            {
                // Entry 255: start of the application partition (MMU_LL_END_DROM_ENTRY_ID)
                Write(MmuItemIndex, 255);
                Write(MmuItemContent, ((uint)firstFlashSegment.Value & ~(page - 1)) / page | MmuValid);
            }
            if(watchdogMs != 0)
            {
                // bootloader_config_wdt: stage 0 = system + RTC reset; the stage 0 hold is implicitly x2 (lpwdt_ll.h)
                Write(LpWdtWriteProtect, LpWdtUnlockKey);
                Write(LpWdtConfig1, (uint)((ulong)watchdogMs * RcSlowHz / 1000 >> 1));
                Write(LpWdtConfig0, (1u << 31) | (4u << 28));
                Write(LpWdtWriteProtect, 0);
            }
            Start(entryPoint, RomStackTop);
            this.Log(LogLevel.Info, "application at 0x{0:X}: {1} segments, entry 0x{2:X8}, {3} KB MMU pages",
                appOffset, segments, entryPoint, page / 1024);
        }

        /// <summary>
        /// Hooks the models on addresses of the application ELF: interrupt vector table (plic_mx), the store that
        /// ends panic_abort (cpu_ext), radio init functions returning ESP_ERR_NOT_SUPPORTED (cpu_ext), and the
        /// virtual BLE controller if the firmware has the NimBLE host and controller.
        /// </summary>
        public void ApplyFirmwareHooks(ReadFilePath applicationElf)
        {
            var elf = ELFReader.Load<uint>(applicationElf);
            try
            {
                var symbols = new Dictionary<string, SymbolEntry<uint>>();
                if(elf.TryGetSection(".symtab", out var symtab))
                {
                    foreach(var symbol in ((SymbolTable<uint>)symtab).Entries)
                    {
                        symbols[symbol.Name] = symbol;
                    }
                }
                if(plicMx != null && symbols.TryGetValue("_vector_table", out var vectors))
                {
                    plicMx.VectorTable(vectors.Value);
                }
                if(cpuExtensions != null && symbols.TryGetValue("panic_abort", out var panic))
                {
                    var code = ReadElf(elf, panic.Value, panic.Size);
                    for(var i = 0; code != null && i + 4 <= code.Length; i += 2)
                    {
                        if(BitConverter.ToUInt32(code, i) == SwZeroZero)
                        {
                            cpuExtensions.PanicStore(panic.Value + (ulong)i);
                            break;
                        }
                    }
                }
                foreach(var name in RadioStubs)
                {
                    if(cpuExtensions != null && symbols.TryGetValue(name, out var stub))
                    {
                        cpuExtensions.ReturnFrom(stub.Value, EspErrNotSupported);
                    }
                }
                if(ble != null && symbols.ContainsKey("esp_bt_controller_init") && symbols.ContainsKey("ble_transport_to_ll_cmd_impl"))
                {
                    foreach(var name in ESP32C6_BleController.SymbolNames)
                    {
                        if(symbols.TryGetValue(name, out var s))
                        {
                            ble.SetSymbol(name, s.Value);
                        }
                    }
                    ble.Attach();
                }
            }
            finally
            {
                elf.Dispose();
            }
        }

        /// <summary>
        /// Records the initial content of the ROM .data sections (in HP SRAM), that the ROM startup would copy:
        /// they have content in the ROM ELF but no loadable segment.
        /// </summary>
        public void LoadRomData(ReadFilePath romElf)
        {
            var elf = ELFReader.Load<uint>(romElf);
            try
            {
                foreach(var section in elf.Sections.OfType<ProgBitsSection<uint>>())
                {
                    if((section.Flags & SectionFlags.Writable) == 0 || section.Size == 0
                        || section.LoadAddress < DramLow || section.LoadAddress >= DramHigh)
                    {
                        continue;
                    }
                    AddSegment(section.LoadAddress, section.GetContents());
                }
            }
            finally
            {
                elf.Dispose();
            }
        }

        public void LoadSegment(ReadFilePath file, ulong address)
        {
            AddSegment(address, File.ReadAllBytes(file));
        }

        public void Write(ulong address, uint value)
        {
            var step = new Step { Address = address, Value = value };
            steps.Add(step);
            Apply(step);
        }

        public void Start(ulong entry, ulong stack)
        {
            this.entry = entry;
            this.stack = stack;
            started = true;
            SetCpuState();
        }

        /// <summary>Forgets every recorded step (used before loading another application).</summary>
        public void Clear()
        {
            steps.Clear();
            started = false;
        }

        public uint ReadDoubleWord(long offset)
        {
            return 0;
        }

        public void WriteDoubleWord(long offset, uint value)
        {
        }

        public void Reset()
        {
        }

        public long Size => 0x4;

        private static byte[] ReadElf(IELF elf, ulong address, ulong length)
        {
            foreach(var section in elf.Sections.OfType<ProgBitsSection<uint>>())
            {
                if(section.LoadAddress <= address && address + length <= section.LoadAddress + section.Size)
                {
                    var data = new byte[length];
                    Array.Copy(section.GetContents(), (long)(address - section.LoadAddress), data, 0, (long)length);
                    return data;
                }
            }
            return null;
        }

        // Event handlers on the machine are not part of a saved state
        [PostDeserialization]
        private void AfterLoad()
        {
            machine.MachineReset -= OnMachineReset;
            machine.MachineReset += OnMachineReset;
        }

        private void OnMachineReset(IMachine m)
        {
            var deepSleepWakeup = clkrst != null && clkrst.ResetCause == CoreDeepSleepCause;
            foreach(var step in steps)
            {
                if(deepSleepWakeup && step.Data != null && step.Address >= RtcMemoryLow && step.Address < RtcMemoryHigh)
                {
                    continue;       // RTC memory keeps its content in deep sleep
                }
                Apply(step);
            }
            if(started)
            {
                SetCpuState();
            }
            this.Log(LogLevel.Debug, "boot state applied ({0} steps)", steps.Count);
        }

        private void AddSegment(ulong address, byte[] data)
        {
            var step = new Step { Address = address, Data = data };
            steps.Add(step);
            Apply(step);
        }

        private void Apply(Step step)
        {
            if(step.Data != null)
            {
                machine.GetSystemBus(this).WriteBytes(step.Data, step.Address);
            }
            else
            {
                machine.GetSystemBus(this).WriteDoubleWord(step.Address, step.Value);
            }
        }

        private void SetCpuState()
        {
            cpu.PC = RegisterValue.Create(entry, 32);
            cpu.SetRegister(Sp, RegisterValue.Create(stack, 32));
            // ESP-IDF does not write mie on the C6: the bootloader leaves CPU lines 1..31 enabled
            cpu.SetRegister(Mie, RegisterValue.Create(0xFFFFFFFE, 32));
        }

        private ulong entry;

        private ulong stack;

        private bool started;

        private readonly List<Step> steps = new List<Step>();

        private readonly IMachine machine;

        private readonly BaseRiscV cpu;

        private readonly ESP32C6_LpClkRst clkrst;

        private readonly ESP32C6_PlicMx plicMx;

        private readonly ESP32C6_CpuExtensions cpuExtensions;

        private readonly ESP32C6_BleController ble;

        private const int HeaderLength = 8 + 16;

        private const byte ImageMagic = 0xE9;

        private const uint RomStackTop = 0x4087E610;                              // soc.h SOC_ROM_STACK_START

        private const uint FlashWindowLow = 0x42000000, FlashWindowHigh = 0x43000000; // soc.h SOC_IROM_LOW, 16 MB

        private const ulong DramLow = 0x40800000, DramHigh = 0x40880000;          // soc.h SOC_DRAM_LOW/HIGH

        private const ulong MmuItemContent = 0x6000237C, MmuItemIndex = 0x60002380, MmuPowerCtrl = 0x60002384;

        private const uint MmuValid = 1u << 9;                                    // ext_mem_defs.h SOC_MMU_VALID

        private const ulong LpWdtConfig0 = 0x600B1C00, LpWdtConfig1 = 0x600B1C04, LpWdtWriteProtect = 0x600B1C18;

        private const uint LpWdtUnlockKey = 0x50D83AA1;

        private const ulong RcSlowHz = 136000;                                    // SOC_CLK_RC_SLOW_FREQ_APPROX

        private const uint SwZeroZero = 0x00002023;                               // sw zero,0(zero)

        private const uint EspErrNotSupported = 0x106;

        private static readonly string[] RadioStubs = { "esp_wifi_init", "esp_ieee802154_enable" };

        private const uint CoreDeepSleepCause = 0x05;

        private const ulong RtcMemoryLow = 0x50000000, RtcMemoryHigh = 0x50004000;   // soc.h SOC_RTC_IRAM/DRAM

        private const int Sp = 2;

        private const int Mie = 0x304 + 65;     // Renode register index of a CSR = CSR number + 65

        private class Step
        {
            public ulong Address;
            public uint Value;
            public byte[] Data;
        }
    }
}
