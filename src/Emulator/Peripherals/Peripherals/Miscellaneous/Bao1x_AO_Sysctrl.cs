//
// Copyright (c) 2026 Friedt Professional Engineering Services, Inc.
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Timers;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // The system controller of the always-on domain of the bao1x, as far as the timers of
    // that domain need it: the divider that makes the clock of the RTC from the 32 kHz
    // clock, and the register that lets the interrupts of the domain through to the CPU.
    // Inputs 0 to 5 of the peripheral are those interrupts: the reset of the watchdog, the
    // RTC, the timer unit, the watchdog, the keypad and the wake-up. The power management
    // registers, from 0x10 on, are not modelled.
    public class Bao1x_AO_Sysctrl : BasicDoubleWordPeripheral, IKnownSize, IGPIOReceiver
    {
        public Bao1x_AO_Sysctrl(IMachine machine, Bao1x_RTC rtc = null) : base(machine)
        {
            this.rtc = rtc;
            IRQ = new GPIO();

            Registers.Control.Define(this, 0x6)
                .WithFlag(0, name: "clk32ksel")
                .WithFlag(1, name: "pdisoen")
                .WithFlag(2, name: "pclkicg")
                .WithReservedBits(3, 29);

            // The clock of the RTC changes level every CLK1HZFD + 1 cycles of the 32 kHz clock
            Registers.Clk1HzDivider.Define(this, 0x3FFF)
                .WithValueField(0, 14, out clk1HzDivider, name: "clk1hzfd")
                .WithReservedBits(14, 18)
                .WithWriteCallback((_, __) => UpdateRtc());

            Registers.WakeupMask.Define(this)
                .WithValueField(0, 8, out interruptEnable, name: "inten")
                .WithValueField(8, 10, name: "wkupmask")
                .WithReservedBits(18, 14)
                .WithWriteCallback((_, __) => Update());

            Registers.ResetMask.Define(this, 0x1F)
                .WithValueField(0, 5, name: "rstcrmask")
                .WithReservedBits(5, 27);
        }

        public void OnGPIO(int number, bool value)
        {
            if(number < 0 || number >= InputCount)
            {
                this.Log(LogLevel.Warning, "The always-on domain has no interrupt {0}", number);
                return;
            }
            var bit = 1u << number;
            inputs = value ? inputs | bit : inputs & ~bit;
            Update();
        }

        public override void Reset()
        {
            base.Reset();
            inputs = 0;
            Update();
            UpdateRtc();
        }

        public GPIO IRQ { get; }

        public long Size => 0x1000;

        private void Update()
        {
            IRQ.Set((inputs & (uint)interruptEnable.Value) != 0);
        }

        private void UpdateRtc()
        {
            if(rtc != null)
            {
                rtc.Divider = 2 * (clk1HzDivider.Value + 1);
            }
        }

        private uint inputs;

        private readonly IValueRegisterField clk1HzDivider;
        private readonly IValueRegisterField interruptEnable;

        private readonly Bao1x_RTC rtc;

        private const int InputCount = 6;

        private enum Registers
        {
            Control = 0x00,
            Clk1HzDivider = 0x04,
            WakeupMask = 0x08,
            ResetMask = 0x0C,
        }
    }
}
