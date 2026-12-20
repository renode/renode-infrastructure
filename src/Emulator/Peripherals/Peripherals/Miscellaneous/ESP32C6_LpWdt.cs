//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 LP_WDT: RTC watchdog (RWDT). The super watchdog (SWD) registers are stored only.
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/lp_wdt_reg.h
//     CONFIG0 0x00 (WDT_EN 31, STG0 30:28, STG1 27:25, STG2 24:22, STG3 21:19), CONFIG1..4 0x04..0x10 (stage holds),
//     FEED 0x14 (RTC_WDT_FEED 31), WPROTECT 0x18 (key 0x50D83AA1), SWD_CONFIG 0x1C, SWD_WPROTECT 0x20,
//     INT_RAW 0x24, INT_ST 0x28, INT_ENA 0x2C, INT_CLR 0x30 (LP_WDT 31, SUPER_WDT 30), DATE 0x3FC
//   ESP-IDF v5.3.1 components/hal/esp32c6/include/hal/lpwdt_ll.h: the stage 0 hold is implicitly multiplied by
//     2^(1 + eFuse WDT_DELAY_SEL); WDT_DELAY_SEL = 0 on blank eFuses, so x2
//   ESP-IDF v5.3.1 components/hal/include/hal/wdt_types.h: stage action 0 off, 1 interrupt, 2 CPU reset,
//     3 system reset, 4 system + RTC reset
//
// When WDT_EN = 1 the current stage expires after its hold in RC_SLOW ticks (136 kHz); its action runs and the
// next stage starts (stage 3 wraps to 0). FEED returns to stage 0. Writes are ignored while the block is locked.
// Reset causes reported to LP_CLKRST: CPU0_RTC_WDT 0x0D, CORE_RTC_WDT 0x09, SYS_RTC_WDT 0x10.
// The second-stage bootloader arms this watchdog (CONFIG_BOOTLOADER_WDT_ENABLE): the application script does the
// same through ESP32C6_BootLoader, and ESP-IDF disables it during startup. IRQ source 18 (ETS_LP_WDT_INTR_SOURCE).
//
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public class ESP32C6_LpWdt : IDoubleWordPeripheral, IKnownSize
    {
        public ESP32C6_LpWdt(IMachine machine, ESP32C6_LpClkRst clkrst = null, ulong slowClockHz = 136000)
        {
            this.machine = machine;
            this.clkrst = clkrst;
            IRQ = new GPIO();
            timer = new LimitTimer(machine.ClockSource, slowClockHz, this, "rwdt", limit: 1, direction: Direction.Ascending,
                enabled: false, eventEnabled: true, autoUpdate: false, workMode: WorkMode.OneShot);
            timer.LimitReached += OnStageExpired;
            Reset();
        }

        public uint ReadDoubleWord(long offset)
        {
            switch(offset)
            {
            case Config0:
                return config0;
            case Config1:
            case Config2:
            case Config3:
            case Config4:
                return hold[(offset - Config1) / 4];
            case WProtect:
                return Locked ? 0 : WriteKey;
            case IntRaw:
                return intRaw;
            case IntSt:
                return intRaw & intEna;
            case IntEna:
                return intEna;
            case Date:
                return 0x2210250;
            default:
                return registers.TryGetValue(offset, out var v) ? v : 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset == WProtect)
            {
                wprotect = value;
                return;
            }
            if(Locked && offset >= Config0 && offset <= Feed)
            {
                this.Log(LogLevel.Debug, "write ignored (locked) 0x{0:X2} <- 0x{1:X8}", offset, value);
                return;
            }
            switch(offset)
            {
            case Config0:
                var wasEnabled = Enabled;
                config0 = value;
                if(Enabled && !wasEnabled)
                {
                    stage = 0;
                    Arm();
                }
                else if(!Enabled)
                {
                    timer.Enabled = false;
                }
                break;
            case Config1:
            case Config2:
            case Config3:
            case Config4:
                hold[(offset - Config1) / 4] = value;
                break;
            case Feed:
                if((value & FeedBit) != 0 && Enabled)
                {
                    stage = 0;
                    Arm();
                }
                break;
            case IntEna:
                intEna = value;
                UpdateInterrupt();
                break;
            case IntClr:
                intRaw &= ~value;
                UpdateInterrupt();
                break;
            default:
                registers[offset] = value;
                break;
            }
        }

        public void Reset()
        {
            timer.Enabled = false;
            registers.Clear();
            config0 = 0;
            for(var i = 0; i < 4; i++)
            {
                hold[i] = 0;
            }
            wprotect = 0;
            intRaw = 0;
            intEna = 0;
            stage = 0;
            UpdateInterrupt();
        }

        public long Size => 0x400;

        public GPIO IRQ { get; }

        /// <summary>Number of resets requested by this watchdog since the start.</summary>
        public int WatchdogResets { get; private set; }

        public string WatchdogState => $"EN={Enabled} stage={stage} actions=[{Action(0)},{Action(1)},{Action(2)},{Action(3)}] " +
            $"holds=[{hold[0]},{hold[1]},{hold[2]},{hold[3]}] locked={Locked}";

        private uint Action(int s) => (config0 >> (28 - 3 * s)) & 0x7;

        private void Arm()
        {
            var ticks = (ulong)hold[stage] * (stage == 0 ? Stage0Multiplier : 1);
            timer.Enabled = false;
            timer.Value = 0;
            timer.Limit = ticks == 0 ? 1 : ticks;
            timer.Enabled = true;
            this.Log(LogLevel.Debug, "stage {0} armed, {1} ticks", stage, ticks);
        }

        private void OnStageExpired()
        {
            var action = Action(stage);
            this.Log(LogLevel.Info, "stage {0} expired, action {1}", stage, action);
            switch(action)
            {
            case 1:
                intRaw |= WdtInt;
                UpdateInterrupt();
                break;
            case 2:
            case 3:
            case 4:
                WatchdogResets++;
                timer.Enabled = false;
                var cause = action == 2 ? Cpu0RtcWdtCause : action == 3 ? CoreRtcWdtCause : SysRtcWdtCause;
                this.Log(LogLevel.Warning, "RTC watchdog reset, cause 0x{0:X2}", cause);
                if(clkrst != null)
                {
                    clkrst.RequestReset(cause);
                }
                else
                {
                    machine.RequestReset();
                }
                return;
            }
            stage = (stage + 1) % 4;
            Arm();
        }

        private void UpdateInterrupt()
        {
            IRQ.Set((intRaw & intEna) != 0);
        }

        private bool Enabled => (config0 & (1u << 31)) != 0;

        private bool Locked => wprotect != WriteKey;

        private uint config0;

        private uint wprotect;

        private uint intRaw;

        private uint intEna;

        private int stage;

        private readonly IMachine machine;

        private readonly ESP32C6_LpClkRst clkrst;

        private readonly LimitTimer timer;

        private readonly uint[] hold = new uint[4];

        private readonly Dictionary<long, uint> registers = new Dictionary<long, uint>();

        private const long Config0 = 0x00, Config1 = 0x04, Config2 = 0x08, Config3 = 0x0C, Config4 = 0x10, Feed = 0x14,
            WProtect = 0x18, IntRaw = 0x24, IntSt = 0x28, IntEna = 0x2C, IntClr = 0x30, Date = 0x3FC;

        private const uint WriteKey = 0x50D83AA1;

        private const uint FeedBit = 1u << 31;

        private const uint WdtInt = 1u << 31;

        private const ulong Stage0Multiplier = 2;      // 2^(1 + eFuse WDT_DELAY_SEL), WDT_DELAY_SEL = 0

        private const uint Cpu0RtcWdtCause = 0x0D, CoreRtcWdtCause = 0x09, SysRtcWdtCause = 0x10;
    }
}
