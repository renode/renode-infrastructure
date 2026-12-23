//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 interrupt matrix (INTMTX): routes 77 peripheral sources to the 32 lines of the HP core.
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/interrupt_matrix_reg.h
//     INTMTX_CORE0_<source>_INTR_MAP_REG = base + 4 * source (bits 4:0: CPU line),
//     INT_STATUS_REG_0..2 = 0x134..0x13C, CLOCK_GATE = 0x140, DATE = 0x7FC
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/interrupts.h (ETS_MAX_INTR_SOURCE = 77)
//   ESP32-C6 TRM, chapter "Interrupt Matrix (INTMTX)"
//
// GPIO inputs 0..76: level of each source (e.g. SYSTIMER TARGET0 = 57, UART0 = 43, FROM_CPU0 = 22).
// GPIO outputs 0..31: level of each CPU line = OR of the sources mapped to it, wired to PLIC_MX.
// ESP-IDF does not use line 0: a source mapped to 0 is not routed.
//
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.IRQControllers
{
    public class ESP32C6_IntMatrix : BasicDoubleWordPeripheral, IKnownSize, IGPIOReceiver, INumberedGPIOOutput
    {
        public ESP32C6_IntMatrix(IMachine machine) : base(machine)
        {
            var lines = new Dictionary<int, IGPIO>();
            for(var i = 0; i < CpuLines; i++)
            {
                lines[i] = new GPIO();
            }
            Connections = lines;
            DefineRegisters();
            Reset();
        }

        public override void Reset()
        {
            base.Reset();
            for(var i = 0; i < SourceCount; i++)
            {
                sourceLevel[i] = false;
            }
            Update();
        }

        public void OnGPIO(int number, bool value)
        {
            if(number < 0 || number >= SourceCount)
            {
                return;
            }
            sourceLevel[number] = value;
            Update();
        }

        public long Size => 0x800;

        public IReadOnlyDictionary<int, IGPIO> Connections { get; }

        private static Registers Register(long offset) => (Registers)offset;

        private void DefineRegisters()
        {
            for(var s = 0; s < SourceCount; s++)
            {
                var source = s;
                // INTMTX_CORE0_*_INTR_MAP_REG: bits 4:0 = CPU line
                Register(4 * source).Define(this)
                    .WithValueField(0, 5, out map[source], name: "MAP", changeCallback: (_, __) => Update())
                    .WithReservedBits(5, 27);
            }
            // INT_STATUS_REG_0..2: raw level of sources 0..76
            for(var r = 0; r < 3; r++)
            {
                var reg = r;
                Register(0x134 + 4 * reg).Define(this)
                    .WithValueField(0, 32, FieldMode.Read, name: "INT_STATUS", valueProviderCallback: _ =>
                    {
                        ulong v = 0;
                        for(var b = 0; b < 32; b++)
                        {
                            var s = reg * 32 + b;
                            if(s < SourceCount && sourceLevel[s])
                            {
                                v |= 1UL << b;
                            }
                        }
                        return v;
                    });
            }
            Register(0x140).Define(this, 1).WithFlag(0, name: "CLK_EN").WithReservedBits(1, 31);
            Register(0x7FC).Define(this, 0x2203092).WithValueField(0, 28, name: "DATE").WithReservedBits(28, 4);
        }

        private void Update()
        {
            var level = new bool[CpuLines];
            for(var s = 0; s < SourceCount; s++)
            {
                if(!sourceLevel[s] || map[s] == null)
                {
                    continue;
                }
                var line = (int)map[s].Value;
                if(line != 0)
                {
                    level[line] = true;
                }
            }
            for(var l = 0; l < CpuLines; l++)
            {
                Connections[l].Set(level[l]);
            }
        }

        private readonly bool[] sourceLevel = new bool[SourceCount];

        private readonly IValueRegisterField[] map = new IValueRegisterField[SourceCount];

        private const int SourceCount = 77; // ETS_MAX_INTR_SOURCE

        private const int CpuLines = 32;

        private enum Registers : long
        {
            Map0 = 0x0,
        }
    }
}
