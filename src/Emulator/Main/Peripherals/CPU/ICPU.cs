//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2011-2015 Realtime Embedded
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.CPU
{
    public interface ICPU : IPeripheral, IHasOwnLife, IHaltable, IIdentifiable, IHasBusController
    {
        string Architecture { get; }

        uint MultiprocessingId { get; }

        string Model { get; }

        ulong ElapsedCycles { get; }

        RegisterValue PC { get; set; }

        bool Clocked { get; set; }

        bool HasAnyHaltingCondition { get; }

        IBusController Bus { get; }
        /// <summary>
        /// Returns true if the thread calling this property is possesed
        /// by the object.
        /// </summary>
        bool OnPossessedThread { get; }

        ulong ExecutedInstructions { get; }

        void SyncTime();

        event Action<HaltArguments> Halted;

        TimeHandle TimeHandle { get; }

        ulong Step(int count = 1);

        ExecutionMode ExecutionMode { get; set; }

        ELFSharp.ELF.Endianess Endianness { get; }

        EmulationCPUState EmulationState { get; }

        event Action<ICPU, EmulationCPUState, EmulationCPUState> StateChanged;
    }

    public static class ICPUExtensions
    {
        public static string GetCPUThreadName(this ICPU cpu, IMachine machine)
        {
            if(EmulationManager.Instance.CurrentEmulation.TryGetMachineName(machine, out var machineName))
            {
                machineName += ".";
            }
            return $"{machineName ?? string.Empty}{machine.GetLocalName(cpu)}[{cpu.Bus.GetCPUSlot(cpu)}]";
        }
    }
}
