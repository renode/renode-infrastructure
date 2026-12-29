//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 LP_AON (always-on low-power registers).
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/lp_aon_reg.h
//     STORE0..9      0x00..0x24  retention registers, kept across software and watchdog resets
//     SYS_CFG        0x34        bit 31 HPSYS_SW_RESET: whole HP system reset
//     CPUCORE0_CFG   0x38        bit 28 CPUCORE0_SW_RESET: CPU reset
//   ROM software_reset (0x4001973C) and software_reset_cpu (0x4001974C) only set those bits.
//
// Both reset bits request a machine reset; the cause (CORE_SW 0x03 / CPU0_SW 0x0C) goes to LP_CLKRST.
// The boot state is then applied again by ESP32C6_BootLoader (the bootloader is not emulated).
// STORE4 (RTC_XTAL_FREQ_REG) holds the crystal frequency written by the bootloader: 40 MHz.
// Other registers keep the last written value.
//
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public class ESP32C6_LpAon : IDoubleWordPeripheral, IKnownSize
    {
        public ESP32C6_LpAon(IMachine machine, ESP32C6_LpClkRst clkrst = null)
        {
            this.machine = machine;
            this.clkrst = clkrst;
            store[4] = XtalFreq40MHz;
            Reset();
        }

        public uint ReadDoubleWord(long offset)
        {
            if(offset < StoreCount * 4)
            {
                return store[offset / 4];
            }
            return registers.TryGetValue(offset, out var v) ? v : 0;
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset < StoreCount * 4)
            {
                store[offset / 4] = value;
                return;
            }
            if((offset == SysCfg && (value & HpSysSwReset) != 0) || (offset == CpuCore0Cfg && (value & CpuCore0SwReset) != 0))
            {
                value &= ~(offset == SysCfg ? HpSysSwReset : CpuCore0SwReset);
                SoftwareResets++;
                this.Log(LogLevel.Info, "software {0} reset", offset == SysCfg ? "system" : "CPU");
                var cause = offset == SysCfg ? CoreSwResetCause : Cpu0SwResetCause;
                if(clkrst != null)
                {
                    clkrst.RequestReset(cause);
                }
                else
                {
                    machine.RequestReset();
                }
            }
            registers[offset] = value;
        }

        // Retention registers survive the reset: only a power-on clears them.
        public void Reset()
        {
            registers.Clear();
        }

        public long Size => 0x400;

        /// <summary>Number of software resets requested by the firmware since the emulation started.</summary>
        public int SoftwareResets { get; private set; }

        private readonly IMachine machine;

        private readonly ESP32C6_LpClkRst clkrst;

        private readonly uint[] store = new uint[StoreCount];

        private readonly Dictionary<long, uint> registers = new Dictionary<long, uint>();

        private const int StoreCount = 10;

        private const long SysCfg = 0x34;

        private const long CpuCore0Cfg = 0x38;

        private const uint HpSysSwReset = 1u << 31;

        private const uint CpuCore0SwReset = 1u << 28;

        private const uint XtalFreq40MHz = 0x00280028;   // MHz | MHz << 16 (clk_ll_xtal_load_freq_mhz)

        private const uint CoreSwResetCause = 0x03;     // RESET_REASON_CORE_SW

        private const uint Cpu0SwResetCause = 0x0C;     // RESET_REASON_CPU0_SW
    }
}
