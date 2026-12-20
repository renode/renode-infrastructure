//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 LP_TIMER: 48-bit RTC counter on the slow clock (RC_SLOW, 136 kHz).
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/lp_timer_reg.h
//     TAR0/TAR1 0x00..0x0C (alarm targets), UPDATE 0x10 (MAIN_TIMER_UPDATE 28), MAIN_BUF0 0x14/0x18,
//     MAIN_BUF1 0x1C/0x20, MAIN_OVERFLOW 0x24, INT_* 0x28..0x34, LP_INT_* 0x38..0x44, DATE 0x3FC
//   ESP-IDF v5.3.1 components/hal/esp32c6/include/hal/lp_timer_ll.h, esp_hw_support/port/esp32c6/rtc_time.c
//     (rtc_time_get: write UPDATE, then read BUF0)
//
// The counter runs from the start of the emulation on the virtual time and is not cleared by a reset of the HP
// system, as on the chip. Writing UPDATE copies it into MAIN_BUF0 and MAIN_BUF1.
// Alarm 0 (TAR0_LOW 0x00, TAR0_HIGH 0x04: target 15:0, enable 31): when the counter reaches the target,
// INT_RAW.SOC_WAKEUP (31) and LP_INT_RAW (31) are set and AlarmFired is raised (PMU sleep wake-up source).
// Alarm 1 (LP core) is stored only.
//
using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Timers
{
    public class ESP32C6_LpTimer : IDoubleWordPeripheral, IKnownSize
    {
        public ESP32C6_LpTimer(IMachine machine, ulong slowClockHz = 136000)
        {
            this.machine = machine;
            this.slowClockHz = slowClockHz;
            Reset();
        }

        public uint ReadDoubleWord(long offset)
        {
            switch(offset)
            {
            case Buf0Low:
            case Buf1Low:
                return (uint)snapshot;
            case Buf0High:
            case Buf1High:
                return (uint)(snapshot >> 32) & 0xFFFF;
            case Update:
                return 0;
            case Tar0Low:
                return (uint)alarmTarget;
            case Tar0High:
                return (uint)(alarmTarget >> 32) & 0xFFFF | (alarmEnabled ? TargetEnable : 0);
            case IntRaw:
                return intRaw;
            case IntSt:
                return intRaw & intEna;
            case IntEna:
                return intEna;
            case LpIntRaw:
                return lpIntRaw;
            case Date:
                return 0x2201050;
            default:
                return registers.TryGetValue(offset, out var v) ? v : 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset == Update)
            {
                if((value & MainTimerUpdate) != 0)
                {
                    snapshot = Counter;
                }
                return;
            }
            switch(offset)
            {
            case Tar0Low:
                alarmTarget = (alarmTarget & ~0xFFFFFFFFUL) | value;
                ArmAlarm();
                return;
            case Tar0High:
                alarmTarget = (alarmTarget & 0xFFFFFFFFUL) | ((ulong)(value & 0xFFFF) << 32);
                alarmEnabled = (value & TargetEnable) != 0;
                ArmAlarm();
                return;
            case IntEna:
                intEna = value;
                break;
            case IntClr:
                intRaw &= ~value;
                break;
            case LpIntClr:
                lpIntRaw &= ~value;
                break;
            default:
                registers[offset] = value;
                return;
            }
            IRQ.Set((intRaw & intEna) != 0);
        }

        // The LP domain is not reset with the HP system: only the configuration registers are cleared
        public void Reset()
        {
            registers.Clear();
            alarmEnabled = false;
            alarmGeneration++;
            intRaw = intEna = lpIntRaw = 0;
            IRQ.Unset();
        }

        public long Size => 0x400;

        public GPIO IRQ { get; } = new GPIO();

        /// <summary>Alarm 0 target in slow clock ticks, 0 when disabled.</summary>
        public ulong AlarmTarget => alarmEnabled ? alarmTarget : 0;

        /// <summary>Current counter value (slow clock ticks).</summary>
        public ulong Counter
        {
            get
            {
                var us = machine.LocalTimeSource.ElapsedVirtualTime.TotalMicroseconds;
                return (ulong)(us * slowClockHz / 1000000.0) & CounterMask;
            }
        }

        /// <summary>Alarm 0 reached its target (used by the PMU as the timer wake-up source).</summary>
        public event Action AlarmFired;

        private void ArmAlarm()
        {
            var generation = ++alarmGeneration;
            if(!alarmEnabled)
            {
                return;
            }
            var now = Counter;
            var ticks = alarmTarget > now ? alarmTarget - now : 0;
            machine.ScheduleAction(TimeInterval.FromSeconds((double)ticks / slowClockHz), _ =>
            {
                if(generation != alarmGeneration || !alarmEnabled)
                {
                    return;
                }
                if(Counter < alarmTarget)
                {
                    ArmAlarm();         // rounding: not there yet
                    return;
                }
                intRaw |= SocWakeup;
                lpIntRaw |= SocWakeup;
                IRQ.Set((intRaw & intEna) != 0);
                this.Log(LogLevel.Debug, "alarm at tick {0}", alarmTarget);
                AlarmFired?.Invoke();
            });
        }

        private ulong snapshot;

        private ulong alarmTarget;

        private bool alarmEnabled;

        private int alarmGeneration;

        private uint intRaw, intEna, lpIntRaw;

        private readonly IMachine machine;

        private readonly ulong slowClockHz;

        private readonly Dictionary<long, uint> registers = new Dictionary<long, uint>();

        private const long Tar0Low = 0x00, Tar0High = 0x04, Update = 0x10, Buf0Low = 0x14, Buf0High = 0x18, Buf1Low = 0x1C,
            Buf1High = 0x20, IntRaw = 0x28, IntSt = 0x2C, IntEna = 0x30, IntClr = 0x34, LpIntRaw = 0x38, LpIntClr = 0x44,
            Date = 0x3FC;

        private const uint TargetEnable = 1u << 31, SocWakeup = 1u << 31;

        private const uint MainTimerUpdate = 1u << 28;

        private const ulong CounterMask = (1UL << 48) - 1;
    }
}
