//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 PLIC_MX: CPU-side interrupt controller (machine mode).
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/plic_reg.h
//     ENABLE 0x00, TYPE 0x04 (1 = edge), CLEAR 0x08, EIP_STATUS 0x0C, PRI_n 0x10 + 4n, THRESH 0x90, CLAIM 0x94
//   ESP-IDF v5.3.1 components/riscv/vectors.S: on interrupt entry the threshold is set to PRI[n] + 1
//   ESP32-C6 TRM, chapter "Interrupt Matrix", section "CPU Interrupt"
//
// GPIO inputs 0..31: level of each CPU interrupt line (outputs of ESP32C6_IntMatrix).
// Line n is active when (TYPE[n] ? latched edge : level) && ENABLE[n] && PRI[n] != 0 && PRI[n] >= THRESH.
//
// Delivery to the CPU: the Renode RISC-V core cannot take the Espressif lines 1..31 (lines 0, 4 and 8 are the
// standard user interrupts, other ids are not in mip). All active lines are ORed on IRQ, wired to MEIP (cpu@11).
// VectorTable(address) hooks entry 11 of the vector table: mcause becomes 0x8000_0000 | line and the CPU jumps
// to the vector of that line, as the real core does in vectored mode. Simultaneous lines are served by priority.
// Nesting works as on the chip: ESP-IDF raises THRESH to the line priority + 1 and enables MIE in its handler,
// so only a higher priority line raises MEIP again (tests/45_interrupts.robot).
//
using System.Collections.Generic;

using Antmicro.Migrant.Hooks;
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;

namespace Antmicro.Renode.Peripherals.IRQControllers
{
    public class ESP32C6_PlicMx : BasicDoubleWordPeripheral, IKnownSize, IGPIOReceiver
    {
        public ESP32C6_PlicMx(IMachine machine, BaseRiscV cpu) : base(machine)
        {
            this.cpu = cpu;
            IRQ = new GPIO();
            DefineRegisters();
            Reset();
        }

        /// <summary>Hooks the MEIP entry of the application vector table (mtvec.BASE, vectored mode).</summary>
        public void VectorTable(ulong address)
        {
            vectorTable = address;
            InstallVectorHook();
        }

        public override void Reset()
        {
            base.Reset();
            for(var i = 0; i < Lines; i++)
            {
                level[i] = false;
                edgePending[i] = false;
            }
            Update();
        }

        public void OnGPIO(int number, bool value)
        {
            if(number < 0 || number >= Lines)
            {
                return;
            }
            if(value && !level[number])
            {
                edgePending[number] = true;
            }
            level[number] = value;
            Update();
        }

        public long Size => 0x400;

        /// <summary>At least one active line (wired to the CPU MEIP).</summary>
        public GPIO IRQ { get; }

        /// <summary>Highest priority active line, 0 if none.</summary>
        public int ActiveLine => Best();

        // CPU hooks are not part of a saved state and the bus is not ready while loading one:
        // install them again when the machine starts after the load.
        [PostDeserialization]
        private void ReinstallAfterLoad()
        {
            Machine.StateChanged += OnStateChanged;
        }

        private void OnStateChanged(IMachine m, MachineStateChangedEventArgs args)
        {
            if(args.CurrentState == MachineStateChangedEventArgs.State.Started)
            {
                Machine.StateChanged -= OnStateChanged;
                InstallVectorHook();
            }
        }

        private void DefineRegisters()
        {
            Registers.Enable.Define(this)
                .WithValueField(0, 32, out enable, name: "MXINT_ENABLE", changeCallback: (_, __) => Update());
            Registers.Type.Define(this)
                .WithValueField(0, 32, out type, name: "MXINT_TYPE", changeCallback: (_, __) => Update());
            Registers.Clear.Define(this)
                .WithValueField(0, 32, FieldMode.Write, name: "MXINT_CLEAR", writeCallback: (_, v) =>
                {
                    for(var i = 0; i < Lines; i++)
                    {
                        if((v & (1UL << i)) != 0)
                        {
                            edgePending[i] = false;
                        }
                    }
                    Update();
                });
            Registers.EipStatus.Define(this)
                .WithValueField(0, 32, FieldMode.Read, name: "EIP_STATUS", valueProviderCallback: _ =>
                {
                    ulong v = 0;
                    for(var i = 0; i < Lines; i++)
                    {
                        if(Pending(i))
                        {
                            v |= 1UL << i;
                        }
                    }
                    return v;
                });
            for(var n = 0; n < Lines; n++)
            {
                ((Registers)((long)Registers.Pri0 + 4 * n)).Define(this)
                    .WithValueField(0, 4, out priority[n], name: "MXINT_PRI", changeCallback: (_, __) => Update())
                    .WithReservedBits(4, 28);
            }
            Registers.Thresh.Define(this)
                .WithValueField(0, 8, out threshold, name: "MXINT_THRESH", changeCallback: (_, __) => Update())
                .WithReservedBits(8, 24);
            // CLAIM: highest priority active line (not used by ESP-IDF v5.3.1)
            Registers.Claim.Define(this)
                .WithValueField(0, 6, FieldMode.Read, name: "MXINT_CLAIM", valueProviderCallback: _ => (ulong)Best())
                .WithReservedBits(6, 26);
        }

        private void InstallVectorHook()
        {
            if(vectorTable == null)
            {
                return;
            }
            var address = vectorTable.Value;
            // After a load the managed hook list is restored but not the translator breakpoints: start over
            cpu.RemoveHooksAt(address + 4 * MachineExternalInterrupt);
            cpu.AddHook(address + 4 * MachineExternalInterrupt, (_, __) =>
            {
                var n = Best();
                if(n == 0 || n == MachineExternalInterrupt)
                {
                    return;
                }
                cpu.SetRegister(Mcause, RegisterValue.Create(0x80000000UL | (uint)n, 32));
                cpu.PC = RegisterValue.Create(address + 4 * (ulong)n, 32);
            });
        }

        private bool Pending(int i)
        {
            var isEdge = type != null && (type.Value & (1UL << i)) != 0;
            return isEdge ? edgePending[i] : level[i];
        }

        private bool Active(int i)
        {
            if(enable == null || (enable.Value & (1UL << i)) == 0)
            {
                return false;
            }
            var p = priority[i].Value;
            return Pending(i) && p != 0 && p >= threshold.Value;
        }

        private int Best()
        {
            var best = 0;
            ulong bestPri = 0;
            for(var i = 1; i < Lines; i++)
            {
                if(Active(i) && priority[i].Value > bestPri)
                {
                    best = i;
                    bestPri = priority[i].Value;
                }
            }
            return best;
        }

        private void Update()
        {
            if(threshold == null || priority[Lines - 1] == null)
            {
                return; // registers not defined yet (constructor)
            }
            IRQ.Set(Best() != 0);
        }

        private ulong? vectorTable;

        private IValueRegisterField enable;

        private IValueRegisterField type;

        private IValueRegisterField threshold;

        private readonly BaseRiscV cpu;

        private readonly bool[] level = new bool[Lines];

        private readonly bool[] edgePending = new bool[Lines];

        private readonly IValueRegisterField[] priority = new IValueRegisterField[Lines];

        private const int Lines = 32;

        private const int MachineExternalInterrupt = 11;

        private const int Mcause = 0x342 + 65;     // Renode register index of a CSR = CSR number + 65

        private enum Registers : long
        {
            Enable = 0x00,
            Type = 0x04,
            Clear = 0x08,
            EipStatus = 0x0C,
            Pri0 = 0x10,
            Thresh = 0x90,
            Claim = 0x94,
        }
    }
}
