//
// Copyright (c) 2026 Friedt Professional Engineering Services, Inc.
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;

namespace Antmicro.Renode.Peripherals.IRQControllers
{
    // A bank of sixteen interrupts of the Baochip bao1x. Each input sets its pending bit while it is
    // high or, if the bank looks at its edges, at the edge of the chosen polarity. A pending
    // bit stays until a write of one clears it. The enabled pending bits make the interrupt
    // of the bank.
    public class Bao1x_IRQArray : BasicDoubleWordPeripheral, IKnownSize, IGPIOReceiver
    {
        public Bao1x_IRQArray(IMachine machine) : base(machine)
        {
            IRQ = new GPIO();

            Registers.Soft.Define(this)
                .WithValueField(0, 16, out soft, name: "TRIGGER")
                .WithReservedBits(16, 16)
                .WithWriteCallback((_, value) =>
                {
                    pending |= (uint)value & Mask;
                    Update();
                });

            Registers.EdgeTriggered.Define(this)
                .WithValueField(0, 16, out edgeTriggered, name: "USE_EDGE")
                .WithReservedBits(16, 16);

            Registers.Polarity.Define(this)
                .WithValueField(0, 16, out polarity, name: "RISING")
                .WithReservedBits(16, 16);

            Registers.Status.Define(this)
                .WithValueField(0, 16, FieldMode.Read, valueProviderCallback: _ => inputs | (uint)soft.Value,
                    name: "STATUS")
                .WithReservedBits(16, 16);

            Registers.Pending.Define(this)
                .WithValueField(0, 16, valueProviderCallback: _ => pending, writeCallback: (_, value) =>
                {
                    // An input that is high, and that is not looked at for its edges,
                    // sets its bit again at once
                    pending &= ~(uint)value;
                    pending |= inputs & ~(uint)edgeTriggered.Value;
                    Update();
                }, name: "PENDING")
                .WithReservedBits(16, 16);

            Registers.Enable.Define(this)
                .WithValueField(0, 16, out enable, name: "ENABLE")
                .WithReservedBits(16, 16)
                .WithWriteCallback((_, __) => Update());
        }

        public void OnGPIO(int number, bool value)
        {
            if(number < 0 || number >= InputCount)
            {
                return;
            }

            var bit = 1u << number;
            var was = (inputs & bit) != 0;
            inputs = value ? inputs | bit : inputs & ~bit;

            if((edgeTriggered.Value & bit) == 0)
            {
                if(value)
                {
                    pending |= bit;
                }
            }
            else if(was != value && value == ((polarity.Value & bit) != 0))
            {
                pending |= bit;
            }
            Update();
        }

        public override void Reset()
        {
            base.Reset();
            inputs = 0;
            pending = 0;
            Update();
        }

        public GPIO IRQ { get; }

        public long Size => 0x18;

        private void Update()
        {
            IRQ.Set((pending & (uint)enable.Value) != 0);
        }

        private uint inputs;
        private uint pending;

        private readonly IValueRegisterField soft;
        private readonly IValueRegisterField edgeTriggered;
        private readonly IValueRegisterField polarity;
        private readonly IValueRegisterField enable;

        private const int InputCount = 16;
        private const uint Mask = 0xffff;

        private enum Registers
        {
            Soft = 0x00,
            EdgeTriggered = 0x04,
            Polarity = 0x08,
            Status = 0x0c,
            Pending = 0x10,
            Enable = 0x14,
        }
    }
}
