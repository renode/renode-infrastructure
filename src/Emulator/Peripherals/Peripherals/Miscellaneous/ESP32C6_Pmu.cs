//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 PMU (power management unit): light sleep and deep sleep of the HP system, timer wake-up.
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/pmu_reg.h
//     SLP_WAKEUP_CNTL0 0x120 (SLEEP_REQ 31), CNTL1 0x124 (reject enables), CNTL2 0x128 (wake-up enables),
//     SLP_WAKEUP_STATUS0 0x140 (wake-up cause), STATUS1 0x144 (reject cause),
//     HP_INT_RAW 0x15C, HP_INT_ST 0x160, HP_INT_ENA 0x164, HP_INT_CLR 0x168 (SOC_WAKEUP 31, SOC_SLEEP_REJECT 30)
//   ESP-IDF v5.3.1 components/esp_hw_support/port/esp32c6/pmu_sleep.c (pmu_sleep_start: SLEEP_REQ, then wait for
//     HP_INT_RAW wake-up or reject), private_include/pmu_bit_defs.h (GPIO 2, LP_TIMER 4, ...),
//     components/esp_rom/include/esp32c6/rom/rtc.h: RTC_SLEEP_MODE_REG = LP_AON_STORE9, bit 0 set for deep sleep
//
// SLEEP_REQ halts the CPU. When LP_TIMER alarm 0 fires and the timer wake-up (bit 4) is enabled:
//   light sleep: STATUS0 = cause, HP_INT_RAW.SOC_WAKEUP is set and the CPU runs again, after pmu_sleep_start's loop;
//   deep sleep: STATUS0 = cause and the system resets with cause CORE_DEEP_SLEEP (0x05). STATUS0 survives.
// No enabled wake-up source: the CPU stays halted. Other wake-up sources (GPIO, UART, radio) are not modeled.
// While asleep the CPU is halted and the TIMG watchdogs are suspended. Power domains, clocks and regulators are
// stored without effect.
//
using System.Collections.Generic;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Timers;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public class ESP32C6_Pmu : IDoubleWordPeripheral, IKnownSize
    {
        public ESP32C6_Pmu(IMachine machine, ESP32C6_LpTimer lpTimer = null, ESP32C6_LpClkRst clkrst = null,
            ulong sleepModeRegister = 0x600B1024)
        {
            this.machine = machine;
            this.clkrst = clkrst;
            this.sleepModeRegister = sleepModeRegister;
            if(lpTimer != null)
            {
                lpTimer.AlarmFired += OnTimerAlarm;
            }
            Reset();
        }

        public uint ReadDoubleWord(long offset)
        {
            switch(offset)
            {
            case Cntl0: return Get(Cntl0) & ~SleepReq;
            case Status0: return wakeupCause;
            case Status1: return 0;
            case HpIntRaw: return hpIntRaw;
            case HpIntSt: return hpIntRaw & Get(HpIntEna);
            default: return Get(offset);
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            switch(offset)
            {
            case HpIntClr:
                hpIntRaw &= ~value;
                break;
            case Status0:
            case Status1:
            case HpIntRaw:
            case HpIntSt:
                break;
            default:
                registers[offset] = value;
                if(offset == Cntl0 && (value & SleepReq) != 0)
                {
                    EnterSleep();
                }
                break;
            }
            UpdateInterrupt();
        }

        // The PMU is in the LP domain: the wake-up cause stays readable after the deep sleep reset
        public void Reset()
        {
            registers.Clear();
            hpIntRaw = 0;
            if(sleeping)
            {
                SetHpPower(true);
            }
            sleeping = false;
            UpdateInterrupt();
        }

        public long Size => 0x400;

        public GPIO IRQ { get; } = new GPIO();

        /// <summary>"awake", "light sleep" or "deep sleep".</summary>
        public string State => !sleeping ? "awake" : deepSleep ? "deep sleep" : "light sleep";

        /// <summary>Number of times the HP system went to sleep.</summary>
        public int Sleeps { get; private set; }

        private void EnterSleep()
        {
            deepSleep = (machine.GetSystemBus(this).ReadDoubleWord(sleepModeRegister) & 1) != 0;
            sleeping = true;
            Sleeps++;
            this.Log(LogLevel.Info, "{0}, wake-up sources 0x{1:X}", State, Get(Cntl2));
            SetHpPower(false);
        }

        // The HP CPU stops and the HP clocks are gated (light sleep) or off (deep sleep): the MWDT watchdogs stop
        // counting. SYSTIMER keeps the virtual time: ESP-IDF sets esp_timer from the RTC time after light sleep.
        private void SetHpPower(bool on)
        {
            foreach(var cpu in machine.GetPeripheralsOfType<ICPU>())
            {
                cpu.IsHalted = !on;
            }
            foreach(var timerGroup in machine.GetPeripheralsOfType<ESP32C6_TimerGroup>())
            {
                timerGroup.Suspend(!on);
            }
        }

        private void OnTimerAlarm()
        {
            if(!sleeping || (Get(Cntl2) & LpTimerWakeup) == 0)
            {
                return;
            }
            wakeupCause = LpTimerWakeup;
            sleeping = false;
            this.Log(LogLevel.Info, "wake-up by the LP timer from {0}", deepSleep ? "deep sleep" : "light sleep");
            SetHpPower(true);
            if(deepSleep)
            {
                if(clkrst != null)
                {
                    clkrst.RequestReset(CoreDeepSleepCause);
                }
                else
                {
                    machine.RequestReset();
                }
                return;
            }
            hpIntRaw |= SocWakeup;
            UpdateInterrupt();
        }

        private uint Get(long offset) => registers.TryGetValue(offset, out var v) ? v : 0;

        private void UpdateInterrupt()
        {
            IRQ.Set((hpIntRaw & Get(HpIntEna)) != 0);
        }

        private uint hpIntRaw;

        private uint wakeupCause;

        private bool sleeping;

        private bool deepSleep;

        private readonly IMachine machine;

        private readonly ESP32C6_LpClkRst clkrst;

        private readonly ulong sleepModeRegister;

        private readonly Dictionary<long, uint> registers = new Dictionary<long, uint>();

        private const long Cntl0 = 0x120, Cntl2 = 0x128, Status0 = 0x140, Status1 = 0x144, HpIntRaw = 0x15C,
            HpIntSt = 0x160, HpIntEna = 0x164, HpIntClr = 0x168;

        private const uint SleepReq = 1u << 31, SocWakeup = 1u << 31;

        private const uint LpTimerWakeup = 1u << 4;

        private const uint CoreDeepSleepCause = 0x05;
    }
}
