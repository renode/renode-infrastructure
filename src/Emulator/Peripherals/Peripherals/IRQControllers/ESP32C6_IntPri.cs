//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 INTPRI block, reduced to what ESP-IDF uses: the 4 CPU software interrupts CPU_INTR_FROM_CPU_0..3.
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/intpri_reg.h
//     CPU_INTR_FROM_CPU_0..3_REG = 0x90..0x9C (bit 0), DATE = 0xA0
//   ESP-IDF v5.3.1 components/hal/esp32c6/include/hal/crosscore_int_ll.h
//     (FreeRTOS yields by writing 1 to CPU_INTR_FROM_CPU_0)
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/interrupts.h:
//     ETS_FROM_CPU_INTR0..3_SOURCE = interrupt matrix sources 22..25
//
// GPIO outputs 0..3: wired to inputs 22..25 of ESP32C6_IntMatrix.
// The CORE0_CPU_INT_* registers of this block (copies of PLIC_MX) are stored without effect:
// ESP-IDF v5.3.1 uses PLIC_MX (soc/interrupt_reg.h).
//
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.IRQControllers
{
    public class ESP32C6_IntPri : BasicDoubleWordPeripheral, IKnownSize, INumberedGPIOOutput
    {
        public ESP32C6_IntPri(IMachine machine) : base(machine)
        {
            var outputs = new Dictionary<int, IGPIO>();
            for(var i = 0; i < SoftwareInterrupts; i++)
            {
                outputs[i] = new GPIO();
            }
            Connections = outputs;

            // CORE0_CPU_INT_ENABLE 0x00 .. THRESH 0x8C: stored
            for(long offset = 0; offset <= 0x8C; offset += 4)
            {
                ((Registers)offset).Define(this).WithValueField(0, 32, name: $"REG_0x{offset:X2}");
            }
            for(var i = 0; i < SoftwareInterrupts; i++)
            {
                var id = i;
                ((Registers)(0x90 + 4 * id)).Define(this)
                    .WithFlag(0, name: $"CPU_INTR_FROM_CPU_{id}", changeCallback: (_, v) => Connections[id].Set(v))
                    .WithReservedBits(1, 31);
            }
            ((Registers)0xA0).Define(this, 0x2201090).WithValueField(0, 28, name: "DATE").WithReservedBits(28, 4);
            ((Registers)0xA4).Define(this, 1).WithFlag(0, name: "CLK_EN").WithReservedBits(1, 31);
            ((Registers)0xA8).Define(this).WithValueField(0, 32, name: "CORE0_CPU_INT_CLEAR");
            Reset();
        }

        public override void Reset()
        {
            base.Reset();
            foreach(var c in Connections.Values)
            {
                c.Unset();
            }
        }

        public long Size => 0x400;

        public IReadOnlyDictionary<int, IGPIO> Connections { get; }

        private const int SoftwareInterrupts = 4;

        private enum Registers : long
        {
            Enable = 0x0,
        }
    }
}
