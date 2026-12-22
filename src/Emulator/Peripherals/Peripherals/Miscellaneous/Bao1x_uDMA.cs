//
// Copyright (c) 2026 Friedt Professional Engineering Services, Inc.
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // The control registers of the uDMA of the bao1x: a clock gate and a reset for each of
    // its twenty peripherals, and the four events that it forwards to them. Output n is
    // high while peripheral n is in reset. The gates are only held: the model of a
    // peripheral works whether its clock is gated or not. The events are only held too.
    public class Bao1x_uDMA : BasicDoubleWordPeripheral, IKnownSize, INumberedGPIOOutput
    {
        public Bao1x_uDMA(IMachine machine) : base(machine)
        {
            var resets = new Dictionary<int, IGPIO>();
            for(var i = 0; i < PeripheralCount; i++)
            {
                resets[i] = new GPIO();
            }
            Connections = resets;

            Registers.ClockGate.Define(this)
                .WithValueField(0, PeripheralCount, name: "CG")
                .WithReservedBits(PeripheralCount, 32 - PeripheralCount);
            Registers.Event.Define(this)
                .WithValueField(0, 8, name: "CMP_EVT0")
                .WithValueField(8, 8, name: "CMP_EVT1")
                .WithValueField(16, 8, name: "CMP_EVT2")
                .WithValueField(24, 8, name: "CMP_EVT3");
            Registers.Reset.Define(this)
                .WithValueField(0, PeripheralCount, name: "RST", writeCallback: (_, value) =>
                {
                    for(var i = 0; i < PeripheralCount; i++)
                    {
                        Connections[i].Set((value & (1ul << i)) != 0);
                    }
                })
                .WithReservedBits(PeripheralCount, 32 - PeripheralCount);
        }

        public override void Reset()
        {
            base.Reset();
            foreach(var reset in Connections.Values)
            {
                reset.Unset();
            }
        }

        public IReadOnlyDictionary<int, IGPIO> Connections { get; }

        public long Size => 0x1000;

        private const int PeripheralCount = 20;

        private enum Registers
        {
            ClockGate = 0x00,
            Event = 0x04,
            Reset = 0x08,
        }
    }
}
