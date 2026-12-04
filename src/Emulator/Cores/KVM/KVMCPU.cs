//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

using Antmicro.Migrant;
using Antmicro.Migrant.Hooks;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;
using Antmicro.Renode.Utilities.Binding;

using ELFSharp.ELF;

using Range = Antmicro.Renode.Core.Range;

namespace Antmicro.Renode.Peripherals.CPU
{
    [SupportedRID("linux")]
    public abstract class KVMCPU : BaseCPU, IGPIOReceiver, ICPUWithRegisters, IControllableCPU, ICPUWithMappedMemory, ICPUWithMMU, ICpuSupportingGdb, ICPUSupportingLLVMDisas
    {
        public KVMCPU(string cpuType, IMachine machine, Endianess endianess, CpuBitness cpuBitness, uint cpuId = 0)
            : base(cpuId, cpuType, machine, endianess, cpuBitness)
        {
            currentMappings = new List<SegmentMappingWithSlotNumber>();
            hooks = new HookDescriptor(this);
            InitBinding();
            Init();
            LLVMDisasContainer = new LLVMDisas(this);
            machine.PeripheralsChanged += OnMachinePeripheralsChanged;
        }

        public virtual void OnGPIO(int number, bool value)
        {
            if(number < 0 || number > MaxRedirectionTableEntries)
            {
                throw new ArgumentOutOfRangeException(string.Format("IOAPIC has {0} interrupts, but {1} was triggered", MaxRedirectionTableEntries, number));
            }
            KvmSetIrq(value ? 1 : 0, number);
        }

        public void MapMemory(IMappedSegment segment)
        {
            if(!(segment.MappedAccess == MappedAccess.All || segment.MappedAccess == MappedAccess.KeepPrevious))
            {
                throw new RecoverableException($"Read-only and write-only mapping is not implemented for {nameof(KVMCPU)}");
            }

            if(segment.StartingOffset > bitness.GetMaxAddress() || segment.StartingOffset + (segment.Size - 1) > bitness.GetMaxAddress())
            {
                throw new RecoverableException($"Could not map memory segment: {segment.GetRange()} is not within addressable memory space");
            }

            using(machine?.ObtainPausedState(true))
            {
                var slotNumber = numberOfSegmentSlots++;
                var mapping = new SegmentMappingWithSlotNumber(segment, slotNumber);
                var range = segment.GetRange();
                mapping.Segment.Touch();
                currentMappings.Add(mapping);
                mappedMemory.Add(range);
                KvmMapRange(slotNumber, segment.StartingOffset, segment.Size, (ulong)mapping.Segment.Pointer);
                this.NoisyLog("Registered memory at {0}", range);
            }
        }

        public void SetMappedMemoryEnabled(Range range, bool enabled)
        {
            throw new RecoverableException("SetMappedMemoryEnabled is not implemented");
        }

        public void UnmapMemory(Range range)
        {
            using(machine?.ObtainPausedState(true))
            {
                if(!mappedMemory.ContainsWholeRange(range))
                {
                    throw new ConstructionException(
                        $"Memory range {range} requested to unmap doesn't fit into mapped memory range"
                    );
                }

                // In KVM, only whole segments may be unmapped. Check if range contains some segment, but only partially
                if(currentMappings.Any(x => range.Contains(x.Segment.StartingOffset) && !range.Contains(x.Segment.GetRange())))
                {
                    throw new ConstructionException(
                        "Only whole segments may be unmapped"
                    );
                }

                var mappingsToRemove = currentMappings.Where(x => range.Contains(x.Segment.GetRange())).ToList();
                mappingsToRemove.ForEach(x => KvmUnmapRange(x.SlotNumber));

                currentMappings.RemoveAll(x => range.Contains(x.Segment.GetRange()));

                mappedMemory.Remove(range);
            }
        }

        public ulong TranslateAddress(ulong logicalAddress, MpuAccess accessType)
        {
            if(TryTranslateAddress(logicalAddress, accessType, out var physicalAddress))
            {
                return physicalAddress;
            }
            else
            {
                throw new RecoverableException($"Failed to translate address: 0x{logicalAddress:X}");
            }
        }

        public bool TryTranslateAddress(ulong logicalAddress, MpuAccess accessType, out ulong physicalAddress)
        {
            physicalAddress = KvmTranslateGuestVirtualAddress(logicalAddress);
            return physicalAddress != ulong.MaxValue;
        }

        public void AddHookAtInterruptBegin(Action<ulong> hook)
        {
            throw new RecoverableException("AddHookAtInterruptBegin is not implemented");
        }

        public void AddHookAtInterruptEnd(Action<ulong> hook)
        {
            throw new RecoverableException("AddHookAtInterruptEnd is not implemented");
        }

        public void AddHookAtWfiStateChange(Action<bool> hook)
        {
            throw new RecoverableException("AddHookAtWfiStateChange is not implemented");
        }

        public void AddHook(ulong addr, CpuAddressHook hook) => hooks.AddHook(addr, hook);

        public void RemoveHook(ulong addr, CpuAddressHook hook) => hooks.RemoveHook(addr, hook);

        public void RemoveHooksAt(ulong addr) => hooks.RemoveHooksAt(addr);

        public void RemoveHooks(CpuAddressHook hook) => hooks.RemoveHooks(hook);

        public void RemoveAllHooks() => hooks.RemoveAllHooks();

        public void RegisterAccessFlags(ulong startAddress, ulong size, bool isIoMemory = false)
        {
            if(isIoMemory)
            {
                // all ArrayMemory is set as executable by default
                throw new ConstructionException($"Use of ArrayMemory with {nameof(KVMCPU)} core is not supported: Execution via IO accesses is not implemented");
            }
        }

        public void SetPageAccessViaIo(ulong address)
        {
            throw new RecoverableException("SetPageAccessViaIo is not implemented");
        }

        public void ClearPageAccessViaIo(ulong address)
        {
            throw new RecoverableException("ClearPageAccessViaIo is not implemented");
        }

        public void SetBroadcastDirty(bool enable)
        {
            throw new RecoverableException("SetBroadcastDirty is not implemented");
        }

        public override ExecutionResult ExecuteInstructions(ulong numberOfInstructionsToExecute, out ulong numberOfExecutedInstructions)
        {
            hooks.ActivateNewHooks();

            if(ExecutionMode == ExecutionMode.SingleStep || singleStepAfterHook)
            {
                ExecutionResult result;
                lock(executionLock)
                {
                    result = (ExecutionResult)KvmExecuteSingleStep();
                }

                // Hooks are disabled after being hit. They can be reactivated after executing covered instruction.
                if(singleStepAfterHook)
                {
                    hooks.Reactivate();
                    singleStepAfterHook = false;
                }

                var shouldContinue = ExecutionMode == ExecutionMode.Continuous && result == ExecutionResult.Ok;
                if(!shouldContinue)
                {
                    numberOfExecutedInstructions = 1;
                    return result;
                }
            }

            // Current implementation doesn't allow to running exact number of instructions, we just allow it to run for some time
            // that is proportional to expected instructions count.
            // Due to intricacies of modern CPUs this will also be non-deterministic between runs.
            var time = TimeInterval.FromCPUCycles(numberOfInstructionsToExecute, PerformanceInMips, out var cyclesResiduum).TotalMicroseconds;

            numberOfExecutedInstructions = numberOfInstructionsToExecute;

            lock(executionLock)
            {
                return (ExecutionResult)KvmExecute((ulong)time);
            }
        }

        public void EnterSingleStepModeSafely(HaltArguments args)
        {
            // this method should only be called from CPU thread,
            // but we should check it anyway
            CheckCpuThreadId();

            ExecutionMode = ExecutionMode.SingleStep;

            UpdateHaltedState();
            InvokeHalted(args);
        }

        public void RequestReturn()
        {
            if(this.IsStarted)
            {
                KvmInterruptExecution();
            }
        }

        public string GetCurrentLLVMTriple(out ulong pc)
        {
            if(Monitor.TryEnter(executionLock))
            {
                try
                {
                    pc = PC;
                    return GetLLVMTriple(DisassemblyFlags);
                }
                finally
                {
                    Monitor.Exit(executionLock);
                }
            }
            else
            {
                throw new RecoverableException("Unable to determine current LLVM triple while the KVMCPU is running. Please pause the CPU and try again.");
            }
        }

        public override string ToString()
        {
            return $"[CPU: {this.GetCPUThreadName(machine)}]";
        }

        public virtual IEnumerable<CPURegister> GetAllRegisters()
        {
            return GetRegisters();
        }

        public abstract void SetRegister(int register, RegisterValue value);

        public abstract RegisterValue GetRegister(int register);

        public abstract IEnumerable<CPURegister> GetRegisters();

        public abstract string GetLLVMTriple(uint flags);

        public uint DisassemblyFlags => KvmGetDisasFlags();

        public LLVMDisas LLVMDisasContainer { get; init; }

        public override ulong ExecutedInstructions => throw new RecoverableException("ExecutedInstructions property is not implemented");

        public virtual uint PageSize => 4096;

        public abstract string GDBArchitecture { get; }

        public abstract string[] AllLLVMTriples { get; }

        public abstract string LLVMModel { get; }

        public abstract Endianess DisassemblyHexFormatting { get; }

        public abstract List<GDBFeatureDescriptor> GDBFeatures { get; }

        protected virtual void InitializeRegisters()
        {
        }

        protected override void DisposeInner(bool silent = false)
        {
            base.DisposeInner(silent);
            RemoveAllHooks();
            KvmDispose();
            TimeHandle.Dispose();
            binder.Dispose();
            File.Delete(libraryFile);
        }

        protected override void RequestPause()
        {
            base.RequestPause();
            if(this.IsStarted)
            {
                KvmInterruptExecution();
            }
        }

        protected override bool ExecutionFinished(ExecutionResult result)
        {
            if(result == ExecutionResult.StoppedAtBreakpoint)
            {
                this.Trace();
                hooks.Execute(PC);
                // Disable hooks so they will not be hit again on re-entering the CPU.
                singleStepAfterHook = true;
                hooks.DeactivateHooks(PC);
                return true;
            }
            return false;
        }

        protected virtual void Init()
        {
            KvmInit();
        }

        protected virtual void OnMachinePeripheralsChanged(IMachine machine, PeripheralsChangedEventArgs args)
        {
            // We have another CPU in platform, currently we don't support it in KVM based emulation.
            if(args.Peripheral is ICPU && args.Peripheral != this)
            {
                throw new RegistrationException($"{this.GetType()} cpu doesn't support multicore setups");
            }
        }

        [PreSerialization]
        protected virtual void BeforeSerialization()
        {
            throw new NonSerializableTypeException($"Serialization of {this.GetType()} is not implemented");
        }

        [Export]
        protected void LogAsCpu(int level, string s)
        {
            this.Log((LogLevel)level, s);
        }

        [Export]
        protected void ReportAbort(string message)
        {
            this.Log(LogLevel.Error, message);
            throw new CpuAbortException(message);
        }

        [Export]
        protected void ReportRuntimeAbort(string message, ulong pc)
        {
            this.Log(LogLevel.Error, "CPU abort [PC=0x{0:X}]: {1}", pc, message);
            throw new CpuAbortException(message);
        }

        [Export]
        protected ulong ReadByteFromBus(ulong offset)
        {
            return (ulong)machine.GetSystemBus(this).ReadByte(offset, this);
        }

        [Export]
        protected ulong ReadWordFromBus(ulong offset)
        {
            return (ulong)machine.GetSystemBus(this).ReadWord(offset, this);
        }

        [Export]
        protected ulong ReadDoubleWordFromBus(ulong offset)
        {
            return (ulong)machine.GetSystemBus(this).ReadDoubleWord(offset, this);
        }

        [Export]
        protected ulong ReadQuadWordFromBus(ulong offset)
        {
            return machine.GetSystemBus(this).ReadQuadWord(offset, this);
        }

        [Export]
        protected void WriteByteToBus(ulong offset, ulong value)
        {
            machine.GetSystemBus(this).WriteByte(offset, unchecked((byte)value), this);
        }

        [Export]
        protected void WriteWordToBus(ulong offset, ulong value)
        {
            machine.GetSystemBus(this).WriteWord(offset, unchecked((ushort)value), this);
        }

        [Export]
        protected void WriteDoubleWordToBus(ulong offset, ulong value)
        {
            machine.GetSystemBus(this).WriteDoubleWord(offset, unchecked((uint)value), this);
        }

        [Export]
        protected void WriteQuadWordToBus(ulong offset, ulong value)
        {
            machine.GetSystemBus(this).WriteQuadWord(offset, value, this);
        }

        [Export]
        protected uint ReadByteFromPort(ushort address)
        {
            return (uint)ReadByteFromBus(IoPortBaseAddress + address);
        }

        [Export]
        protected uint ReadWordFromPort(ushort address)
        {
            return (uint)ReadWordFromBus(IoPortBaseAddress + address);
        }

        [Export]
        protected uint ReadDoubleWordFromPort(ushort address)
        {
            return (uint)ReadDoubleWordFromBus(IoPortBaseAddress + address);
        }

        [Export]
        protected void WriteByteToPort(ushort address, uint value)
        {
            WriteByteToBus(IoPortBaseAddress + address, (byte)value);
        }

        [Export]
        protected void WriteWordToPort(ushort address, uint value)
        {
            WriteWordToBus(IoPortBaseAddress + address, (ushort)value);
        }

        [Export]
        protected void WriteDoubleWordToPort(ushort address, uint value)
        {
            WriteDoubleWordToBus(IoPortBaseAddress + address, (uint)value);
        }

        // 649:  Field '...' is never assigned to, and will always have its default value null
#pragma warning disable 649

        [Import]
        protected Action KvmInit;

        [Import]
        protected Func<ulong, ulong> KvmExecute;

        [Import]
        protected Func<ulong> KvmExecuteSingleStep;

        [Import]
        protected Action KvmInterruptExecution;

        [Import]
        protected Action KvmDispose;

        [Import]
        protected Action<int, ulong, ulong, ulong> KvmMapRange;

        [Import]
        protected Action<int> KvmUnmapRange;

        [Import]
        protected Action<int, int> KvmSetIrq;

        [Import]
        protected Func<uint> KvmGetDisasFlags;

#pragma warning restore 649

        protected string libraryFile;

        protected NativeBinder binder;

        protected int numberOfSegmentSlots;

        protected readonly List<SegmentMappingWithSlotNumber> currentMappings;

        protected readonly MinimalRangesCollection mappedMemory = new MinimalRangesCollection();

        protected const ulong IoPortBaseAddress = 0xE0000000;

        protected const int MaxRedirectionTableEntries = 24;

        private void InitBinding()
        {
            libraryFile = PlatformFileLoader.CopyPlatformFile($"kvm-{Architecture}.so");

            binder = new NativeBinder(this, libraryFile);
        }

        private bool singleStepAfterHook;

#pragma warning disable 649

        [Import]
        private readonly Func<ulong, ulong> KvmTranslateGuestVirtualAddress;

        [Import]
        private readonly Action<ulong> KvmAddBreakpoint;

        [Import]
        private readonly Action<ulong>  KvmRemoveBreakpoint;

#pragma warning restore 649

        private readonly HookDescriptor hooks;

        private readonly object executionLock = new object();

        protected class SegmentMappingWithSlotNumber : SegmentMapping
        {
            public SegmentMappingWithSlotNumber(IMappedSegment segment, int slotNumber) : base(segment)
            {
                SlotNumber = slotNumber;
            }

            public int SlotNumber { get; set; }
        }

        private class HookDescriptor : HookDescriptorBase
        {
            public HookDescriptor(ICpuSupportingGdb cpu) : base(cpu)
            {
            }

            protected override void AddBreakpoint(ulong address) => (cpu as KVMCPU).KvmAddBreakpoint(address);

            protected override void RemoveBreakpoint(ulong address) => (cpu as KVMCPU).KvmRemoveBreakpoint(address);
        }
    }
}
