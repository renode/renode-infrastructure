//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 LP_CLKRST block: LP clock and reset control, and the reset cause of the HP core.
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/lp_clkrst_reg.h
//     RESET_CAUSE 0x10: RESET_CAUSE 4:0 (read by the ROM rtc_get_reset_reason, 0x40019680)
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/reset_reasons.h (codes)
//   ESP-IDF v5.3.1 components/esp_system/port/soc/esp32c6/reset_reason.c (code -> esp_reset_reason_t)
//
// A block that resets the machine (LP_AON software reset, MWDT, RTC WDT) calls RequestReset(cause): the cause
// is latched and shows up in RESET_CAUSE after the reset. A reset without a declared cause (EN pin,
// "machine Reset" in the monitor) and the first boot report CHIP_POWER_ON (0x01).
// Other registers are stored without effect.
//
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public class ESP32C6_LpClkRst : IDoubleWordPeripheral, IKnownSize
    {
        public ESP32C6_LpClkRst(IMachine machine)
        {
            this.machine = machine;
            Reset();
        }

        /// <summary>Latches the cause, then resets the machine.</summary>
        public void RequestReset(uint cause)
        {
            pendingCause = cause;
            this.Log(LogLevel.Info, "reset requested, cause 0x{0:X2}", cause);
            machine.RequestReset();
        }

        public uint ReadDoubleWord(long offset)
        {
            if(offset == ResetCauseRegister)
            {
                return ResetCause & 0x1F;
            }
            return registers.TryGetValue(offset, out var v) ? v : 0;
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset != ResetCauseRegister)
            {
                registers[offset] = value;
            }
        }

        public void Reset()
        {
            registers.Clear();
            ResetCause = pendingCause ?? ChipPowerOn;
            pendingCause = null;
        }

        public long Size => 0x400;

        /// <summary>Reset cause of the last reset (soc/reset_reasons.h code).</summary>
        public uint ResetCause { get; private set; }

        private uint? pendingCause;

        private readonly IMachine machine;

        private readonly Dictionary<long, uint> registers = new Dictionary<long, uint>();

        private const long ResetCauseRegister = 0x10;

        private const uint ChipPowerOn = 0x01;
    }
}
