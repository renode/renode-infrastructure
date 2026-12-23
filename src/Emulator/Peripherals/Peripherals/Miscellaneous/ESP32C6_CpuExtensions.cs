//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 core features that the Renode RISC-V core does not provide.
//
// Performance counter CSRs (ESP-IDF riscv/rv_utils.h, TRM "Performance Counter"):
//   0x7E0 PCER, 0x7E1 PCMR: read 0, writes ignored.
//   0x7E2 PCCR: cycle count since the last reset, 1 instruction = 1 cycle at 160 MHz.
//   0x800..0x802: user mode copies. The ROM ets_delay_us polls 0x802.
//
// Hooks on firmware addresses (set by the application script, tools/esp_app2resc.py):
//   PanicStore(address): ESP-IDF panic_abort() ends with "sw zero,0(zero)" so that the store access fault
//     enters the panic handler. Renode does not fault on that store, so the hook takes the trap itself:
//     mepc = pc, mcause = 7 (store access fault), mtval = 0, MPIE = MIE, MIE = 0, MPP = M, pc = mtvec.BASE.
//   ReturnFrom(address, value): the function at address returns value at once, without running.
//     Used for closed radio libraries that need the RF hardware (Wi-Fi, 802.15.4).
//
// The block has no bus registers: it is attached to sysbus only to be reachable from the monitor.
//
using System.Collections.Generic;

using Antmicro.Migrant.Hooks;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public class ESP32C6_CpuExtensions : IDoubleWordPeripheral, IKnownSize
    {
        public ESP32C6_CpuExtensions(IMachine machine, BaseRiscV cpu)
        {
            this.machine = machine;
            this.cpu = cpu;
            foreach(var csr in new ushort[] { Pcer, Pcmr, Upcer, Upcmr })
            {
                cpu.RegisterCSR(csr, () => 0, _ => { });
            }
            cpu.RegisterCSR(Pccr, () => Cycles, _ => { });
            cpu.RegisterCSR(Upccr, () => Cycles, _ => { });
        }

        public void PanicStore(ulong address)
        {
            panicStores.Add(address);
            AddPanicHook(address);
        }

        public void ReturnFrom(ulong address, uint value)
        {
            stubs[address] = value;
            AddReturnHook(address, value);
        }

        public uint ReadDoubleWord(long offset)
        {
            return 0;
        }

        public void WriteDoubleWord(long offset, uint value)
        {
        }

        public void Reset()
        {
            cyclesAtReset = cpu.ExecutedInstructions;
        }

        public long Size => 0x4;

        // CPU hooks are not part of a saved state and the bus is not ready while loading one:
        // install them again when the machine starts after the load.
        [PostDeserialization]
        private void ReinstallAfterLoad()
        {
            machine.StateChanged += OnStateChanged;
        }

        private void OnStateChanged(IMachine m, MachineStateChangedEventArgs args)
        {
            if(args.CurrentState == MachineStateChangedEventArgs.State.Started)
            {
                machine.StateChanged -= OnStateChanged;
                InstallHooks();
            }
        }

        private void InstallHooks()
        {
            foreach(var address in panicStores)
            {
                AddPanicHook(address);
            }
            foreach(var stub in stubs)
            {
                AddReturnHook(stub.Key, stub.Value);
            }
        }

        // After a load the managed hook list is restored but not the translator breakpoints: start over
        private void AddPanicHook(ulong address)
        {
            cpu.RemoveHooksAt(address);
            cpu.AddHook(address, (_, pc) => TakeStoreAccessFault(pc));
        }

        private void AddReturnHook(ulong address, uint value)
        {
            cpu.RemoveHooksAt(address);
            cpu.AddHook(address, (_, __) =>
            {
                cpu.SetRegister(A0, RegisterValue.Create(value, 32));
                cpu.PC = RegisterValue.Create(cpu.GetRegister(Ra).RawValue, 32);
            });
            this.Log(LogLevel.Debug, "function at 0x{0:X8} returns 0x{1:X}", address, value);
        }

        private void TakeStoreAccessFault(ulong pc)
        {
            var mstatus = cpu.GetRegister(Mstatus).RawValue;
            var mie = (mstatus >> 3) & 1;
            mstatus = (mstatus & ~((1UL << 3) | (1UL << 7) | (3UL << 11))) | (mie << 7) | (3UL << 11);
            cpu.SetRegister(Mepc, RegisterValue.Create(pc, 32));
            cpu.SetRegister(Mcause, RegisterValue.Create(StoreAccessFault, 32));
            cpu.SetRegister(Mtval, RegisterValue.Create(0, 32));
            cpu.SetRegister(Mstatus, RegisterValue.Create(mstatus, 32));
            cpu.PC = RegisterValue.Create(cpu.GetRegister(Mtvec).RawValue & ~3UL, 32);
        }

        private ulong Cycles
        {
            get
            {
                var now = cpu.ExecutedInstructions;
                return (now >= cyclesAtReset ? now - cyclesAtReset : now) & 0xFFFFFFFF;
            }
        }

        private ulong cyclesAtReset;

        private readonly List<ulong> panicStores = new List<ulong>();

        private readonly Dictionary<ulong, uint> stubs = new Dictionary<ulong, uint>();

        private readonly IMachine machine;

        private readonly BaseRiscV cpu;

        private const ushort Pcer = 0x7E0;

        private const ushort Pcmr = 0x7E1;

        private const ushort Pccr = 0x7E2;

        private const ushort Upcer = 0x800;

        private const ushort Upcmr = 0x801;

        private const ushort Upccr = 0x802;

        // Renode register index of a CSR = CSR number + 65
        private const int A0 = 10;

        private const int Ra = 1;

        private const int Mstatus = 0x300 + 65;

        private const int Mtvec = 0x305 + 65;

        private const int Mepc = 0x341 + 65;

        private const int Mcause = 0x342 + 65;

        private const int Mtval = 0x343 + 65;

        private const uint StoreAccessFault = 7;
    }
}
