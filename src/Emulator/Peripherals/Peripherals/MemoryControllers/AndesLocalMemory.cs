//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Memory;
using Antmicro.Renode.Utilities;

#nullable enable

namespace Antmicro.Renode.Peripherals.MemoryControllers;

public class AndesLocalMemory : IPeripheral, IHasBusController
{
    public AndesLocalMemory(IMachine machine, BaseRiscV cpu, MappedMemory? instructionMemory = null, MappedMemory? dataMemory = null,
        ulong instructionAddress = 0, ulong dataAddress = 0x200000,
        MappedMemory? systemMemory = null, bool eccEnabled = false, ulong systemAddress = 0)
    {
        if(cpu.AndesExtension == null)
        {
            throw new ConstructionException("Andes local memory requires a CPU with the Andes extension.");
        }

        if(instructionMemory == null && dataMemory == null)
        {
            throw new ConstructionException("At least one local memory must be provided.");
        }

        var instructionConfiguration = GetConfiguration(instructionMemory, instructionAddress, eccEnabled);
        var dataConfiguration = GetConfiguration(dataMemory, dataAddress, eccEnabled);
        if(instructionMemory != null && dataMemory != null
            && new Range(instructionAddress, (ulong)instructionMemory.Size).Intersects(new Range(dataAddress, (ulong)dataMemory.Size)))
        {
            throw new ConstructionException("Instruction and data local memory ranges must not overlap.");
        }

        if(systemMemory != null && instructionMemory != null)
        {
            ValidateSystemMemoryRange(systemMemory, systemAddress, instructionAddress, instructionMemory.Size);
        }
        if(systemMemory != null && dataMemory != null)
        {
            ValidateSystemMemoryRange(systemMemory, systemAddress, dataAddress, dataMemory.Size);
        }

        this.Machine = machine;
        this.cpu = cpu;
        this.instructionMemory = instructionMemory;
        this.dataMemory = dataMemory;
        this.instructionAddress = instructionAddress;
        this.dataAddress = dataAddress;
        this.systemMemory = systemMemory;
        this.systemAddress = systemAddress;

        // Memories registration has to be deferred until this peripheral gets registered to lookup bus controller.
        void registerMemories(IMachine _, PeripheralsChangedEventArgs changedEventArgs)
        {
            if(changedEventArgs.Peripheral != this || changedEventArgs is not PeripheralsAddedEventArgs addedEventArgs)
            {
                return;
            }
            machine.PeripheralsChanged -= registerMemories;

            // Register twice to keep the storage alive when the last address mapping is removed.
            if(instructionMemory != null)
            {
                BusController.Register((IPeripheral)instructionMemory, NullRegistrationPoint.Instance);
            }
            if(dataMemory != null)
            {
                BusController.Register((IPeripheral)dataMemory, NullRegistrationPoint.Instance);
            }
            if(systemMemory != null)
            {
                BusController.Register((IPeripheral)systemMemory, NullRegistrationPoint.Instance);
            }
        }
        machine.PeripheralsChanged += registerMemories;

        if(instructionMemory != null)
        {
            instructionControl = DefineControl(instructionMemory, instructionAddress, eccEnabled, out instructionEnabled);
            cpu.RegisterCSR(0x7c0, instructionControl.Read, value => instructionControl.Write(0, value), "milmb");
        }
        if(dataMemory != null)
        {
            dataControl = DefineControl(dataMemory, dataAddress, eccEnabled, out dataEnabled);
            cpu.RegisterCSR(0x7c1, dataControl.Read, value => dataControl.Write(0, value), "mdlmb");
        }
        cpu.AndesExtension.InstructionMemoryConfiguration = instructionConfiguration;
        cpu.AndesExtension.DataMemoryConfiguration = dataConfiguration;
    }

    public void Reset()
    {
        instructionControl?.Reset();
        dataControl?.Reset();
        if(instructionMemory != null)
        {
            UpdateMapping(instructionAddress, instructionMemory, InstructionMemoryEnabled);
        }
        if(dataMemory != null)
        {
            UpdateMapping(dataAddress, dataMemory, DataMemoryEnabled);
        }
    }

    public bool InstructionMemoryEnabled => instructionEnabled?.Value ?? false;

    public bool DataMemoryEnabled => dataEnabled?.Value ?? false;

    public IBusController BusController => Machine.GetSystemBus(this);

    public IMachine Machine { get; }

    private static ulong GetConfiguration(MappedMemory? memory, ulong address, bool eccEnabled)
    {
        if(memory == null)
        {
            return 0UL;
        }

        var size = (ulong)memory.Size;
        if(size < 1024 || size > 16 * 1024 * 1024 || (size & (size - 1)) != 0 || address % size != 0)
        {
            throw new ConstructionException("Local memory must be a power of two between 1 KiB and 16 MiB, aligned to its size.");
        }

        // One base register, size encoded as log2(bytes) - 9, and optional ECC.
        return (1UL << 12) | ((ulong)(BitHelper.GetMostSignificantSetBitIndex(size) - 9) << 15)
            | (eccEnabled ? 2UL << 21 : 0);
    }

    private static void ValidateSystemMemoryRange(MappedMemory memory, ulong baseAddress, ulong address, long size)
    {
        if(address < baseAddress || (ulong)size > (ulong)memory.Size || address - baseAddress > (ulong)(memory.Size - size))
        {
            throw new ConstructionException("System memory must cover both local memory ranges.");
        }

        if(size % memory.SegmentSize != 0 || (address - baseAddress) % (ulong)memory.SegmentSize != 0)
        {
            throw new ConstructionException("System memory segments must align with the local-memory windows. Use a smaller segmentSize.");
        }
    }

    private QuadWordRegister DefineControl(MappedMemory memory, ulong address, bool eccEnabled, out IFlagRegisterField enabled)
    {
        return new QuadWordRegister(this, address | 1UL | (eccEnabled ? 6UL : 0))
            .WithFlag(0, out enabled, changeCallback: (_, value) => UpdateMapping(address, memory, value), name: "EN")
            .WithValueField(1, 2, name: "ECCEN")
            .WithTaggedFlag("RWECC", 3)
            .WithReservedBits(4, 6)
            // AE350 uses fixed local-memory base addresses.
            .WithValueField(10, 54, FieldMode.Read, name: "BPA");
    }

    private void UpdateMapping(ulong address, MappedMemory localMemory, bool enabled)
    {
        var desiredMemory = enabled ? localMemory : systemMemory;
        var size = (ulong)localMemory.Size;
        var current = BusController.WhatIsAt(address);
        if(current != null && ((current.Peripheral != localMemory && current.Peripheral != systemMemory)
            || current.RegistrationPoint.Range != new Range(address, size)
            || current.RegistrationPoint.Offset != (current.Peripheral == localMemory ? 0 : address - systemAddress)))
        {
            throw new RecoverableException("Local-memory mappings must match the exact window, backing memory and offset.");
        }

        if(current?.Peripheral == desiredMemory)
        {
            return;
        }

        using(Machine.ObtainPausedState(true))
        {
            if(current != null)
            {
                // Bus needs to be casted here because of ambiguity in `IRegisterablePeripheral<...>.Unregister` methods.
                ((IRegisterablePeripheral<IBusPeripheral, BusRangeRegistration>)BusController).Unregister(current.Peripheral);
            }
            if(desiredMemory != null)
            {
                BusController.Register(desiredMemory, new BusRangeRegistration(address, size, enabled ? 0 : address - systemAddress));
            }
            // The same guest address can now contain different instructions. Request a return
            // from the current block before discarding translations when called from a CSR.
            cpu.RequestTranslationCacheClearing();
        }
    }

    private readonly BaseRiscV cpu;
    private readonly MappedMemory? instructionMemory;
    private readonly MappedMemory? dataMemory;
    private readonly MappedMemory? systemMemory;
    private readonly ulong instructionAddress;
    private readonly ulong dataAddress;
    private readonly ulong systemAddress;
    private readonly QuadWordRegister? instructionControl;
    private readonly QuadWordRegister? dataControl;
    private readonly IFlagRegisterField? instructionEnabled;
    private readonly IFlagRegisterField? dataEnabled;
}
