//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 SYSTIMER.
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/systimer_reg.h
//   ESP-IDF v5.3.1 components/hal/esp32c6/include/hal/systimer_ll.h
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/soc_caps.h
//   ESP32-C6 TRM, chapter "System Timer (SYSTIMER)"
//
// - 2 counters of 52 bits (UNIT0/1) at 16 MHz (40 MHz XTAL / 2.5, SOC_SYSTIMER_FIXED_DIVIDER),
//   computed from the Renode virtual time;
// - 3 alarms (TARGET0..2), one-shot or periodic, each on UNIT0 or UNIT1;
// - level interrupts (SOC_SYSTIMER_INT_LEVEL): IRQ output n = INT_RAW[n] & INT_ENA[n];
// - an alarm already in the past when loaded fires at once (SOC_SYSTIMER_ALARM_MISS_COMPENSATE).
//
using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Timers
{
    public class ESP32C6_SysTimer : BasicDoubleWordPeripheral, IKnownSize, INumberedGPIOOutput
    {
        public ESP32C6_SysTimer(IMachine machine, long frequency = 16000000) : base(machine)
        {
            this.frequency = frequency;
            var irqs = new Dictionary<int, IGPIO>();
            for(var i = 0; i < AlarmCount; i++)
            {
                irqs[i] = new GPIO();
                var id = i;
                alarmTimers[i] = new LimitTimer(machine.ClockSource, (ulong)frequency, this, $"target{i}", limit: 1, direction: Direction.Ascending,
                    enabled: false, workMode: WorkMode.OneShot, eventEnabled: true, autoUpdate: true);
                alarmTimers[i].LimitReached += () => OnAlarm(id);
            }
            Connections = irqs;
            DefineRegisters();
            Reset();
        }

        public override void Reset()
        {
            base.Reset();
            for(var i = 0; i < CounterCount; i++)
            {
                // On reset the counter restarts from 0 now (not from the start of the simulation)
                counterBase[i] = 0;
                counterBaseTime[i] = Machine == null ? 0 : NowTicks();
                snapshot[i] = 0;
            }
            foreach(var t in alarmTimers)
            {
                t.Reset();
            }
            Array.Clear(intRaw, 0, intRaw.Length);
            UpdateInterrupts();
        }

        /// <summary>Internal state of an alarm (timer enabled, mode, limit, value).</summary>
        public string AlarmState(int alarm)
        {
            var t = alarmTimers[alarm];
            return $"enabled={t.Enabled} mode={t.Mode} limit={t.Limit} value={t.Value} raw={intRaw[alarm]}";
        }

        public ulong GetCounter(int unit)
        {
            if(!counterEnabled[unit].Value)
            {
                return counterBase[unit];
            }
            return (counterBase[unit] + (NowTicks() - counterBaseTime[unit])) & CounterMask;
        }

        public long Size => 0x100;

        public IReadOnlyDictionary<int, IGPIO> Connections { get; }

        private ulong NowTicks()
        {
            var t = Machine.LocalTimeSource.ElapsedVirtualTime;
            return (ulong)(t.TotalSeconds * frequency);
        }

        private ulong GetCounterRaw(int unit)
        {
            return counterEnabled[unit].Value
                ? (counterBase[unit] + (NowTicks() - counterBaseTime[unit])) & CounterMask
                : counterBase[unit];
        }

        private void DefineRegisters()
        {
            // CONF 0x00: bits 30/29 = TIMER_UNIT0/1_WORK_EN, bits 24/23/22 = TARGET0/1/2_WORK_EN,
            // other bits (CPU stall, ETM, CLK_EN) stored without effect.
            Registers.Conf.Define(this, 0x46000000)
                .WithValueField(0, 22, name: "misc_low")
                .WithFlag(22, out targetEnabled[2], name: "TARGET2_WORK_EN", changeCallback: (_, __) => UpdateAlarm(2))
                .WithFlag(23, out targetEnabled[1], name: "TARGET1_WORK_EN", changeCallback: (_, __) => UpdateAlarm(1))
                .WithFlag(24, out targetEnabled[0], name: "TARGET0_WORK_EN", changeCallback: (_, __) => UpdateAlarm(0))
                .WithValueField(25, 4, name: "stall_and_misc")
                .WithFlag(29, out counterEnabled[1], name: "TIMER_UNIT1_WORK_EN", changeCallback: (old, _) => OnCounterEnable(1, old))
                .WithFlag(30, out counterEnabled[0], name: "TIMER_UNIT0_WORK_EN", changeCallback: (old, _) => OnCounterEnable(0, old))
                .WithFlag(31, name: "CLK_EN");

            for(var u = 0; u < CounterCount; u++)
            {
                var unit = u;
                // UNITn_OP 0x04/0x08: UPDATE (bit 30, W) takes a snapshot, VALUE_VALID (bit 29, R) always set
                ((Registers)((long)Registers.Unit0Op + 4 * unit)).Define(this)
                    .WithReservedBits(0, 29)
                    .WithFlag(29, FieldMode.Read, valueProviderCallback: _ => true, name: "VALUE_VALID")
                    .WithFlag(30, FieldMode.Write, writeCallback: (_, v) => { if(v) snapshot[unit] = GetCounterRaw(unit); }, name: "UPDATE")
                    .WithReservedBits(31, 1);
                // UNITn_LOAD_HI/LO 0x0C/0x10, 0x14/0x18
                ((Registers)((long)Registers.Unit0LoadHi + 8 * unit)).Define(this)
                    .WithValueField(0, 20, out loadHi[unit], name: "LOAD_HI")
                    .WithReservedBits(20, 12);
                ((Registers)((long)Registers.Unit0LoadLo + 8 * unit)).Define(this)
                    .WithValueField(0, 32, out loadLo[unit], name: "LOAD_LO");
                // UNITn_VALUE_HI/LO 0x40/0x44, 0x48/0x4C: snapshot value
                ((Registers)((long)Registers.Unit0ValueHi + 8 * unit)).Define(this)
                    .WithValueField(0, 20, FieldMode.Read, valueProviderCallback: _ => (snapshot[unit] >> 32) & 0xFFFFF, name: "VALUE_HI")
                    .WithReservedBits(20, 12);
                ((Registers)((long)Registers.Unit0ValueLo + 8 * unit)).Define(this)
                    .WithValueField(0, 32, FieldMode.Read, valueProviderCallback: _ => snapshot[unit] & 0xFFFFFFFF, name: "VALUE_LO");
                // UNITn_LOAD 0x5C/0x60: applies LOAD_HI/LO to the counter
                ((Registers)((long)Registers.Unit0Load + 4 * unit)).Define(this)
                    .WithFlag(0, FieldMode.Write, writeCallback: (_, v) => { if(v) ApplyLoad(unit); }, name: "LOAD")
                    .WithReservedBits(1, 31);
            }

            for(var a = 0; a < AlarmCount; a++)
            {
                var alarm = a;
                // TARGETn_HI/LO 0x1C/0x20, 0x24/0x28, 0x2C/0x30
                ((Registers)((long)Registers.Target0Hi + 8 * alarm)).Define(this)
                    .WithValueField(0, 20, out targetHi[alarm], name: "TARGET_HI")
                    .WithReservedBits(20, 12);
                ((Registers)((long)Registers.Target0Lo + 8 * alarm)).Define(this)
                    .WithValueField(0, 32, out targetLo[alarm], name: "TARGET_LO");
                // TARGETn_CONF 0x34/0x38/0x3C: PERIOD (25:0), PERIOD_MODE (30), TIMER_UNIT_SEL (31)
                ((Registers)((long)Registers.Target0Conf + 4 * alarm)).Define(this)
                    .WithValueField(0, 26, out period[alarm], name: "PERIOD")
                    .WithReservedBits(26, 4)
                    .WithFlag(30, out periodMode[alarm], name: "PERIOD_MODE")
                    .WithFlag(31, out unitSel[alarm], name: "TIMER_UNIT_SEL");
                // COMPn_LOAD 0x50/0x54/0x58: commits the target / period
                ((Registers)((long)Registers.Comp0Load + 4 * alarm)).Define(this)
                    .WithFlag(0, FieldMode.Write, writeCallback: (_, v) => { if(v) UpdateAlarm(alarm); }, name: "COMP_LOAD")
                    .WithReservedBits(1, 31);
                // REAL_TARGETn_LO/HI 0x74..: effective target (read only)
                ((Registers)((long)Registers.RealTarget0Lo + 8 * alarm)).Define(this)
                    .WithValueField(0, 32, FieldMode.Read, valueProviderCallback: _ => TargetOf(alarm) & 0xFFFFFFFF, name: "REAL_TARGET_LO");
                ((Registers)((long)Registers.RealTarget0Hi + 8 * alarm)).Define(this)
                    .WithValueField(0, 20, FieldMode.Read, valueProviderCallback: _ => (TargetOf(alarm) >> 32) & 0xFFFFF, name: "REAL_TARGET_HI")
                    .WithReservedBits(20, 12);
            }

            // INT_ENA 0x64, INT_RAW 0x68, INT_CLR 0x6C, INT_ST 0x70 (bits 0..2 = TARGET0..2)
            Registers.IntEna.Define(this)
                .WithFlags(0, AlarmCount, out intEna, name: "TARGET_INT_ENA", changeCallback: (_, __, ___) => UpdateInterrupts())
                .WithReservedBits(AlarmCount, 32 - AlarmCount);
            Registers.IntRaw.Define(this)
                .WithFlags(0, AlarmCount, valueProviderCallback: (i, _) => intRaw[i],
                    writeCallback: (i, _, v) => { if(v) { intRaw[i] = true; UpdateInterrupts(); } }, name: "TARGET_INT_RAW")
                .WithReservedBits(AlarmCount, 32 - AlarmCount);
            Registers.IntClr.Define(this)
                .WithFlags(0, AlarmCount, FieldMode.Write, writeCallback: (i, _, v) => { if(v) { intRaw[i] = false; UpdateInterrupts(); } }, name: "TARGET_INT_CLR")
                .WithReservedBits(AlarmCount, 32 - AlarmCount);
            Registers.IntSt.Define(this)
                .WithFlags(0, AlarmCount, FieldMode.Read, valueProviderCallback: (i, _) => intRaw[i] && intEna[i].Value, name: "TARGET_INT_ST")
                .WithReservedBits(AlarmCount, 32 - AlarmCount);

            // DATE 0xFC: version value (assumed)
            Registers.Date.Define(this, 0x2201073)
                .WithValueField(0, 32, name: "DATE");
        }

        private void OnCounterEnable(int unit, bool wasEnabled)
        {
            // The current value is frozen / resumed when this changes
            var value = wasEnabled ? (counterBase[unit] + (NowTicks() - counterBaseTime[unit])) & CounterMask : counterBase[unit];
            counterBase[unit] = value;
            counterBaseTime[unit] = NowTicks();
            for(var a = 0; a < AlarmCount; a++)
            {
                UpdateAlarm(a);
            }
        }

        private void ApplyLoad(int unit)
        {
            counterBase[unit] = ((loadHi[unit].Value << 32) | loadLo[unit].Value) & CounterMask;
            counterBaseTime[unit] = NowTicks();
            for(var a = 0; a < AlarmCount; a++)
            {
                UpdateAlarm(a);
            }
        }

        private ulong TargetOf(int alarm)
        {
            return ((targetHi[alarm].Value << 32) | targetLo[alarm].Value) & CounterMask;
        }

        private void UpdateAlarm(int alarm)
        {
            var timer = alarmTimers[alarm];
            timer.Enabled = false;
            var unit = unitSel[alarm].Value ? 1 : 0;
            if(!targetEnabled[alarm].Value || !counterEnabled[unit].Value)
            {
                return;
            }
            if(periodMode[alarm].Value)
            {
                if(period[alarm].Value == 0)
                {
                    return;
                }
                timer.Mode = WorkMode.Periodic;
                timer.Limit = period[alarm].Value;
            }
            else
            {
                var now = GetCounterRaw(unit);
                var target = TargetOf(alarm);
                if(target <= now)
                {
                    // SOC_SYSTIMER_ALARM_MISS_COMPENSATE: fires at once
                    OnAlarm(alarm);
                    return;
                }
                timer.Mode = WorkMode.OneShot;
                timer.Limit = target - now;
            }
            timer.Value = 0;
            timer.Enabled = true;
        }

        private void OnAlarm(int alarm)
        {
            intRaw[alarm] = true;
            UpdateInterrupts();
        }

        private void UpdateInterrupts()
        {
            for(var i = 0; i < AlarmCount; i++)
            {
                var level = intRaw[i] && intEna != null && intEna[i].Value;
                Connections[i].Set(level);
            }
        }

        private IFlagRegisterField[] intEna;

        private readonly long frequency;

        private readonly LimitTimer[] alarmTimers = new LimitTimer[AlarmCount];

        private readonly ulong[] counterBase = new ulong[CounterCount];

        private readonly ulong[] counterBaseTime = new ulong[CounterCount];

        private readonly ulong[] snapshot = new ulong[CounterCount];

        private readonly bool[] intRaw = new bool[AlarmCount];

        private readonly IFlagRegisterField[] counterEnabled = new IFlagRegisterField[CounterCount];

        private readonly IFlagRegisterField[] targetEnabled = new IFlagRegisterField[AlarmCount];

        private readonly IValueRegisterField[] loadHi = new IValueRegisterField[CounterCount];

        private readonly IValueRegisterField[] loadLo = new IValueRegisterField[CounterCount];

        private readonly IValueRegisterField[] targetHi = new IValueRegisterField[AlarmCount];

        private readonly IValueRegisterField[] targetLo = new IValueRegisterField[AlarmCount];

        private readonly IValueRegisterField[] period = new IValueRegisterField[AlarmCount];

        private readonly IFlagRegisterField[] periodMode = new IFlagRegisterField[AlarmCount];

        private readonly IFlagRegisterField[] unitSel = new IFlagRegisterField[AlarmCount];

        private const int CounterCount = 2;

        private const int AlarmCount = 3;

        private const ulong CounterMask = (1UL << 52) - 1;

        private enum Registers : long
        {
            Conf = 0x00,
            Unit0Op = 0x04,
            Unit1Op = 0x08,
            Unit0LoadHi = 0x0C,
            Unit0LoadLo = 0x10,
            Target0Hi = 0x1C,
            Target0Lo = 0x20,
            Target0Conf = 0x34,
            Unit0ValueHi = 0x40,
            Unit0ValueLo = 0x44,
            Comp0Load = 0x50,
            Unit0Load = 0x5C,
            IntEna = 0x64,
            IntRaw = 0x68,
            IntClr = 0x6C,
            IntSt = 0x70,
            RealTarget0Lo = 0x74,
            RealTarget0Hi = 0x78,
            Date = 0xFC,
        }
    }
}
