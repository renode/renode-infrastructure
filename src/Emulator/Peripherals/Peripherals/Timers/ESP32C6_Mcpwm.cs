//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 motor control PWM (MCPWM0): 3 timers, 3 operators with 2 comparators and 2 generators each.
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/mcpwm_reg.h, mcpwm_struct.h
//     TIMERn_CFG0 0x04 + 0x10n (prescale 7:0, period 23:8), TIMERn_CFG1 (start 2:0, mode 4:3), TIMERn_STATUS
//     0x10 + 0x10n (value 15:0, direction 16), OPERATOR_TIMERSEL 0x38, operator n at 0x3C + 0x38n: GEN_TSTMP_A
//     +0x04, GEN_TSTMP_B +0x08, GEN_A +0x14, GEN_B +0x18 (actions on UTEZ, UTEP, UTEA, UTEB, UT0, UT1, then DTEZ..DT1,
//     2 bits each: 0 none, 1 low, 2 high, 3 toggle), INT_ENA/RAW/ST/CLR 0x110..0x11C (timer stop 0..2, TEZ 3..5,
//     TEP 6..8, compare A 15..17, compare B 18..20), VERSION 0x12C
//   ESP-IDF v5.3.1 components/hal/esp32c6/include/hal/mcpwm_ll.h: group clock = PCR_PWM_CLK_CONF (0x600960A0,
//     DIV_NUM 19:12, CLKM_SEL 21:20: 1 PLL_F160M, 2 XTAL); peak = period + 1 (up / down), 2 * period (up-down)
//
// The outputs are computed, not sampled: Frequency(timer) and, for each generator, the level sequence over one
// period from the timer, compare and action settings (PulseWidth in microseconds, Duty in percent). The pins are
// not driven. Compare values and actions apply at once (shadow registers not modeled). While a timer runs, its
// TEZ / TEP interrupts and the compare interrupts of its operators are raised once per period when enabled.
// Dead time, carrier, fault handling, sync and capture are stored only. IRQ source 61.
//
using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Timers
{
    public class ESP32C6_Mcpwm : IDoubleWordPeripheral, IKnownSize
    {
        public ESP32C6_Mcpwm(IMachine machine, ulong pcrPwmClkConfAddress = 0x600960A0)
        {
            this.machine = machine;
            this.pcrPwmClkConfAddress = pcrPwmClkConfAddress;
            Reset();
        }

        /// <summary>PWM frequency of a timer in Hz, 0 when stopped.</summary>
        public double Frequency(int timer)
        {
            var ticks = PeriodTicks(timer);
            return Running(timer) && ticks > 0 ? TimerClockHz(timer) / ticks : 0;
        }

        /// <summary>High time per period of generator (0 = A, 1 = B) of an operator, in microseconds.</summary>
        public double PulseWidth(int op, int generator)
        {
            var timer = OperatorTimer(op);
            var hz = TimerClockHz(timer);
            return hz > 0 ? HighTicks(op, generator) * 1e6 / hz : 0;
        }

        /// <summary>Duty cycle of a generator in percent.</summary>
        public double Duty(int op, int generator)
        {
            var ticks = PeriodTicks(OperatorTimer(op));
            return ticks > 0 ? 100.0 * HighTicks(op, generator) / ticks : 0;
        }

        public uint ReadDoubleWord(long offset)
        {
            if(offset >= TimerBase && offset < TimerBase + 0x10 * Timers)
            {
                var t = (int)(offset - TimerBase) / 0x10;
                if((offset - TimerBase) % 0x10 == 0xC)
                {
                    return TimerValue(t);
                }
            }
            switch(offset)
            {
            case IntRaw: return intRaw;
            case IntSt: return intRaw & intEna;
            case IntEna: return intEna;
            case Version: return 0x2107230;
            default: return registers.TryGetValue(offset, out var v) ? v : 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            switch(offset)
            {
            case IntEna:
                intEna = value;
                break;
            case IntClr:
                intRaw &= ~value;
                break;
            case IntRaw:
            case IntSt:
                return;
            default:
                registers[offset] = value;
                if(offset >= TimerBase && offset < TimerBase + 0x10 * Timers && (offset - TimerBase) % 0x10 == 4)
                {
                    StartStop((int)(offset - TimerBase) / 0x10);
                }
                break;
            }
            for(var t = 0; t < Timers; t++)
            {
                Schedule(t);
            }
            UpdateInterrupt();
        }

        public void Reset()
        {
            registers.Clear();
            intRaw = intEna = 0;
            for(var t = 0; t < Timers; t++)
            {
                running[t] = false;
                generation[t]++;
            }
            UpdateInterrupt();
        }

        public long Size => 0x1000;

        public GPIO IRQ { get; } = new GPIO();

        private uint Get(long offset) => registers.TryGetValue(offset, out var v) ? v : 0;

        private uint Cfg0(int t) => Get(TimerBase + 0x10 * t);

        private uint Mode(int t) => (Get(TimerBase + 0x10 * t + 4) >> 3) & 3;

        private uint Peak(int t) => (Cfg0(t) >> 8) & 0xFFFF;

        private bool Running(int t) => running[t] && Mode(t) != 0;

        private int OperatorTimer(int op) => (int)((Get(OperatorTimerSel) >> (2 * op)) & 3) % Timers;

        private uint Compare(int op, int comparator) => Get(OperatorBase + OperatorStride * op + 4 + 4 * comparator) & 0xFFFF;

        private uint Actions(int op, int generator) => Get(OperatorBase + OperatorStride * op + 0x14 + 4 * generator);

        private double TimerClockHz(int t)
        {
            var pcr = machine.GetSystemBus(this).ReadDoubleWord(pcrPwmClkConfAddress);
            var source = ((pcr >> 20) & 3) == 2 ? 40e6 : 160e6;
            var groupDiv = ((pcr >> 12) & 0xFF) + 1;
            var timerDiv = (Cfg0(t) & 0xFF) + 1;
            return source / groupDiv / timerDiv;
        }

        private uint PeriodTicks(int t)
        {
            var peak = Peak(t);
            return Mode(t) == 3 ? 2 * peak : peak + 1;
        }

        // Counter value from the virtual time since the start
        private uint TimerValue(int t)
        {
            var ticks = PeriodTicks(t);
            if(!Running(t) || ticks == 0)
            {
                return Mode(t) == 2 ? Peak(t) : 0;
            }
            var elapsed = (machine.LocalTimeSource.ElapsedVirtualTime - started[t]).TotalSeconds * TimerClockHz(t);
            var phase = (uint)((ulong)elapsed % ticks);
            switch(Mode(t))
            {
            case 2: return Peak(t) - phase;
            case 3: return phase <= Peak(t) ? phase : (2 * Peak(t) - phase) | (1u << 16);
            default: return phase;
            }
        }

        private void StartStop(int t)
        {
            var start = Get(TimerBase + 0x10 * t + 4) & 7;
            var wasRunning = running[t];
            running[t] = start >= 2;
            stopAfterPeriod[t] = start >= 3;
            if(running[t] && !wasRunning)
            {
                started[t] = machine.LocalTimeSource.ElapsedVirtualTime;
            }
            this.Log(LogLevel.Debug, "timer {0}: {1}, {2:F1} Hz", t, running[t] ? "running" : "stopped", Frequency(t));
        }

        // One period of the timer: (tick, event action shift in GEN_x), in counting order
        private List<Tuple<uint, int>> Events(int op)
        {
            var t = OperatorTimer(op);
            var peak = Peak(t);
            var a = Compare(op, 0);
            var b = Compare(op, 1);
            var events = new List<Tuple<uint, int>>();
            switch(Mode(t))
            {
            case 2:     // down: peak .. 0
                events.Add(Tuple.Create(0u, DtepShift));
                if(a <= peak) events.Add(Tuple.Create(peak - a, DteaShift));
                if(b <= peak) events.Add(Tuple.Create(peak - b, DtebShift));
                events.Add(Tuple.Create(peak, DtezShift));
                break;
            case 3:     // up-down: 0 .. peak .. 0
                events.Add(Tuple.Create(0u, UtezShift));
                if(a <= peak) events.Add(Tuple.Create(a, UteaShift));
                if(b <= peak) events.Add(Tuple.Create(b, UtebShift));
                events.Add(Tuple.Create(peak, DtepShift));
                if(a <= peak) events.Add(Tuple.Create(2 * peak - a, DteaShift));
                if(b <= peak) events.Add(Tuple.Create(2 * peak - b, DtebShift));
                break;
            default:    // up: 0 .. peak
                events.Add(Tuple.Create(0u, UtezShift));
                if(a <= peak) events.Add(Tuple.Create(a, UteaShift));
                if(b <= peak) events.Add(Tuple.Create(b, UtebShift));
                events.Add(Tuple.Create(peak, UtepShift));
                break;
            }
            events.Sort((x, y) => x.Item1.CompareTo(y.Item1));
            return events;
        }

        // High ticks in one period, after a first period to settle the level kept from the previous period
        private double HighTicks(int op, int generator)
        {
            var t = OperatorTimer(op);
            var ticks = PeriodTicks(t);
            if(ticks == 0 || Mode(t) == 0)
            {
                return 0;
            }
            var actions = Actions(op, generator);
            var events = Events(op);
            var level = false;
            double high = 0;
            for(var pass = 0; pass < 2; pass++)
            {
                for(var i = 0; i < events.Count; i++)
                {
                    switch((actions >> events[i].Item2) & 3)
                    {
                    case 1: level = false; break;
                    case 2: level = true; break;
                    case 3: level = !level; break;
                    }
                    var end = i + 1 < events.Count ? events[i + 1].Item1 : ticks;
                    if(pass == 1 && level)
                    {
                        high += end - events[i].Item1;
                    }
                }
            }
            return high;
        }

        // Periodic interrupts only while one of them is enabled for a running timer
        private void Schedule(int t)
        {
            var mask = PeriodInterruptMask(t);
            if(scheduled[t] || !Running(t) || (intEna & mask) == 0 || PeriodTicks(t) == 0)
            {
                return;
            }
            scheduled[t] = true;
            var gen = generation[t];
            machine.ScheduleAction(TimeInterval.FromSeconds(PeriodTicks(t) / TimerClockHz(t)), _ =>
            {
                scheduled[t] = false;
                if(gen != generation[t] || !Running(t))
                {
                    Schedule(t);
                    return;
                }
                intRaw |= mask;
                if(stopAfterPeriod[t])
                {
                    running[t] = false;
                    intRaw |= 1u << t;
                }
                UpdateInterrupt();
                Schedule(t);
            });
        }

        private uint PeriodInterruptMask(int t)
        {
            var mask = (1u << (3 + t)) | (1u << (6 + t));
            for(var op = 0; op < Operators; op++)
            {
                if(OperatorTimer(op) == t)
                {
                    mask |= (1u << (15 + op)) | (1u << (18 + op));
                }
            }
            return mask;
        }

        private void UpdateInterrupt()
        {
            IRQ.Set((intRaw & intEna) != 0);
        }

        private uint intRaw, intEna;

        private readonly IMachine machine;

        private readonly ulong pcrPwmClkConfAddress;

        private readonly Dictionary<long, uint> registers = new Dictionary<long, uint>();

        private readonly bool[] running = new bool[Timers];

        private readonly bool[] stopAfterPeriod = new bool[Timers];

        private readonly bool[] scheduled = new bool[Timers];

        private readonly int[] generation = new int[Timers];

        private readonly TimeInterval[] started = new TimeInterval[Timers];

        private const int Timers = 3, Operators = 3;

        private const long TimerBase = 0x04, OperatorTimerSel = 0x38, OperatorBase = 0x3C, OperatorStride = 0x38,
            IntEna = 0x110, IntRaw = 0x114, IntSt = 0x118, IntClr = 0x11C, Version = 0x12C;

        private const int UtezShift = 0, UtepShift = 2, UteaShift = 4, UtebShift = 6, DtezShift = 12, DtepShift = 14,
            DteaShift = 16, DtebShift = 18;
    }
}
