//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Timers
{
    public sealed class RTS5817_Watchdog : BasicDoubleWordPeripheral, IKnownSize
    {
        public RTS5817_Watchdog(IMachine machine) : base(machine)
        {
            timer = new LimitTimer(machine.ClockSource, CounterFrequency, this, "rts5817-watchdog",
                limit: TicksForTimeout(MaxTimeout), direction: Direction.Ascending,
                workMode: WorkMode.OneShot, enabled: false, eventEnabled: true);
            timer.LimitReached += OnCounterReachedLimit;
            DefineRegisters();
            Reset();
        }

        public override void Reset()
        {
            base.Reset();
            RestartCounter();
        }

        public long Size => 0x4;

        private void DefineRegisters()
        {
            Registers.Control.Define(this, ResetValue)
                .WithFlag(0, out watchdogEnabled, name: "wdog_en",
                    writeCallback: (oldValue, value) =>
                    {
                        if(oldValue == value)
                        {
                            return;
                        }

                        if(value)
                        {
                            RestartCounter();
                        }
                        else
                        {
                            timer.Enabled = false;
                        }
                    })
                .WithFlag(1, FieldMode.Read | FieldMode.Write, name: "wdog_clr",
                    valueProviderCallback: _ => false,
                    writeCallback: (_, value) =>
                    {
                        if(value)
                        {
                            RestartCounter();
                        }
                    })
                .WithValueField(2, 2, out timeout, name: "wdog_time",
                    writeCallback: (oldValue, value) =>
                    {
                        if(oldValue != value)
                        {
                            RestartCounter();
                        }
                    })
                .WithFlag(4, out registerResetEnabled, name: "wdog_reg_rst_en")
                .WithFlag(5, out busResetEnabled, name: "wdog_bus_rst_en")
                .WithFlag(6, name: "wdog_int_en")
                .WithFlag(7, FieldMode.Read, name: "wdog_int_clr",
                    valueProviderCallback: _ => false)
                .WithFlag(8, FieldMode.Read, name: "wdog_int",
                    valueProviderCallback: _ => false)
                .WithFlag(9, name: "wdog_int_sel")
                .WithReservedBits(10, 6)
                .WithValueField(16, 16, FieldMode.Read, name: "wdog_cnt",
                    valueProviderCallback: _ => CounterValue)
            ;
        }

        private void RestartCounter()
        {
            timer.Limit = TicksForTimeout(timeout.Value);
            timer.Value = 0;
            timer.Enabled = watchdogEnabled.Value;
        }

        private void OnCounterReachedLimit()
        {
            if(registerResetEnabled.Value || busResetEnabled.Value)
            {
                this.Log(LogLevel.Warning, "Watchdog timeout - resetting the machine");
                machine.RequestReset();
                return;
            }

            this.Log(LogLevel.Warning, "Watchdog expired with neither wdog_reg_rst_en nor wdog_bus_rst_en set - nothing happens");
        }

        private static ulong TicksForTimeout(ulong timeoutIndex)
        {
            return CounterFrequency << (int)timeoutIndex;
        }

        private uint CounterValue
        {
            get
            {
                var value = timer.Value;
                return value > MaxCounterValue ? (uint)MaxCounterValue : (uint)value;
            }
        }

        private IFlagRegisterField watchdogEnabled;
        private IFlagRegisterField registerResetEnabled;
        private IFlagRegisterField busResetEnabled;
        private IValueRegisterField timeout;

        private readonly LimitTimer timer;

        // wdog_en, wdog_time = 8 s, wdog_reg_rst_en and wdog_bus_rst_en.
        private const uint ResetValue = 0x3D;
        private const ulong MaxTimeout = 3;
        private const ulong MaxCounterValue = 0xFFFF;
        private const ulong CounterFrequency = 8192;

        private enum Registers : long
        {
            Control = 0x0,
        }
    }
}
