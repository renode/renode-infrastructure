//
// Copyright (c) 2026 Friedt Professional Engineering Services, Inc.
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Timers
{
    // The RTC of the bao1x: a 32-bit counter of the periods of a clock that the system
    // controller of the always-on domain divides from the 32 kHz clock, with a match
    // register that raises the interrupt. The frequency is that of the 32 kHz clock.
    // What the RTC does when the match register is set to the count itself is not known,
    // and the model then raises nothing until the count comes round again.
    public class Bao1x_RTC : BasicDoubleWordPeripheral, IKnownSize
    {
        public Bao1x_RTC(IMachine machine, ulong frequency) : base(machine)
        {
            IRQ = new GPIO();
            timer = new ComparingTimer(machine.ClockSource, frequency, this, "rtc", uint.MaxValue,
                Direction.Ascending, false, WorkMode.Periodic, true, 0, DefaultDivider);
            timer.CompareReached += () =>
            {
                rawInterrupt.Value = true;
                Update();
            };
            DefineRegisters();
        }

        public override void Reset()
        {
            base.Reset();
            timer.Reset();
            timer.Divider = DefaultDivider;
            Update();
        }

        public GPIO IRQ { get; }

        public long Size => 0x20;

        public ulong Divider
        {
            get => timer.Divider;
            set => timer.Divider = value;
        }

        private void Update()
        {
            IRQ.Set(rawInterrupt.Value && interruptMask.Value);
        }

        private void DefineRegisters()
        {
            Registers.Data.Define(this)
                .WithValueField(0, 32, FieldMode.Read, name: "RTC_DR", valueProviderCallback: _ =>
                {
                    if(Machine.GetSystemBus(this).TryGetCurrentCPU(out var cpu))
                    {
                        cpu.SyncTime();
                    }
                    return timer.Value;
                });

            Registers.Match.Define(this)
                .WithValueField(0, 32, name: "RTC_MR",
                    valueProviderCallback: _ => timer.Compare,
                    writeCallback: (_, value) => timer.Compare = value);

            Registers.Load.Define(this)
                .WithValueField(0, 32, out load, name: "RTC_LR",
                    writeCallback: (_, value) => timer.Value = value);

            // Starting an RTC that runs clears its count
            Registers.Control.Define(this)
                .WithFlag(0, name: "RTC_CR",
                    valueProviderCallback: _ => timer.Enabled,
                    writeCallback: (_, value) =>
                    {
                        if(value && timer.Enabled)
                        {
                            timer.Value = 0;
                        }
                        timer.Enabled = value;
                    })
                .WithReservedBits(1, 31);

            Registers.InterruptMask.Define(this)
                .WithFlag(0, out interruptMask, name: "RTC_IMSC")
                .WithReservedBits(1, 31)
                .WithWriteCallback((_, __) => Update());

            Registers.RawInterruptStatus.Define(this)
                .WithFlag(0, out rawInterrupt, FieldMode.Read, name: "RTC_RIS")
                .WithReservedBits(1, 31);

            Registers.MaskedInterruptStatus.Define(this)
                .WithFlag(0, FieldMode.Read, name: "RTC_MIS",
                    valueProviderCallback: _ => rawInterrupt.Value && interruptMask.Value)
                .WithReservedBits(1, 31);

            Registers.InterruptClear.Define(this)
                .WithFlag(0, FieldMode.Write, name: "RTC_ICR", writeCallback: (_, value) =>
                {
                    if(value)
                    {
                        rawInterrupt.Value = false;
                        Update();
                    }
                })
                .WithReservedBits(1, 31);
        }

        private IValueRegisterField load;
        private IFlagRegisterField interruptMask;
        private IFlagRegisterField rawInterrupt;

        private readonly ComparingTimer timer;

        // Twice the 0x3FFF + 1 of the divider register after reset
        private const ulong DefaultDivider = 0x8000;

        private enum Registers
        {
            Data = 0x00,
            Match = 0x04,
            Load = 0x08,
            Control = 0x0C,
            InterruptMask = 0x10,
            RawInterruptStatus = 0x14,
            MaskedInterruptStatus = 0x18,
            InterruptClear = 0x1C,
        }
    }
}
