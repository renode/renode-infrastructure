//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System.Collections.Generic;
using System.Linq;

using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus.Wrappers;
using Antmicro.Renode.Peripherals.PCI.BAR;
using Antmicro.Renode.Peripherals.PCI.Capabilities;

using Range = Antmicro.Renode.Core.Range;

namespace Antmicro.Renode.Peripherals.PCI
{
    public abstract class PCIeBasePeripheral : IPCIePeripheral, IHasMappedRegisters
    {
        public virtual uint ConfigurationReadDoubleWord(long offset)
        {
            var value = registers.Read(offset);
            this.Log(LogLevel.Noisy, "Accessing Configuration space, reading from {0} (0x{1:X}), read 0x{2:X}.", (RegistersCommon)offset, offset, value);
            return value;
        }

        public virtual void ConfigurationWriteDoubleWord(long offset, uint value)
        {
            this.Log(LogLevel.Noisy, "Accessing Configuration space, writing to {0} (0x{1:X}), value {2:X}.", (RegistersCommon)offset, offset, value);
            registers.Write(offset, value);
        }

        public virtual void Reset()
        {
            registers.Reset();
            foreach(var bar in baseAddressRegisters)
            {
                bar?.Reset();
            }
        }

        public uint MemoryReadDoubleWord(uint bar, long offset)
        {
            if(!memorySpaceEnabled.Value)
            {
                this.Log(LogLevel.Warning, $"Trying to read from BAR {bar}, offset 0x{offset:X}, but Memory Space Enable bit is not set, returning 0");
                return 0;
            }
            if(bar >= baseAddressRegisters.Length || baseAddressRegisters[bar] == null)
            {
                this.Log(LogLevel.Warning, "Trying to read from unimplemented BAR {0}, offset 0x{1:X}.", bar, offset);
                return 0;
            }
            if(baseAddressRegisters[bar].RequestedSize <= offset)
            {
                this.Log(LogLevel.Error, $"Trying to read outside the limits of BAR {bar}, (size: 0x{baseAddressRegisters[bar].RequestedSize:X}), offset: 0x{offset:X}, returning 0. " +
                                         $"This may indicate a problem in PCIe routing.");
                return 0;
            }
            return ReadDoubleWordFromBar(bar, offset);
        }

        public void MemoryWriteDoubleWord(uint bar, long offset, uint value)
        {
            if(!memorySpaceEnabled.Value)
            {
                this.Log(LogLevel.Warning, $"Trying to write to BAR {bar}, offset 0x{offset:X}, value 0x{value:X}, but Memory Space Enable bit is not set.");
                return;
            }
            if(bar >= baseAddressRegisters.Length || baseAddressRegisters[bar] == null)
            {
                this.Log(LogLevel.Warning, "Trying to write to unimplemented BAR {0}, offset 0x{1:X}, value 0x{2:X}.", bar, offset, value);
                return;
            }
            if(baseAddressRegisters[bar].RequestedSize <= offset)
            {
                this.Log(LogLevel.Error, $"Trying to write outside the limits of BAR {bar}, (size: 0x{baseAddressRegisters[bar].RequestedSize:X}), offset: 0x{offset:X}. " +
                                         $"This may indicate a problem in PCIe routing.");
                return;
            }
            WriteDoubleWordToBar(bar, offset, value);
        }

        public virtual string OffsetToString(long offset) => configurationMapper.ToString(offset) ?? "<undefined>";

        public PCIeCapability PCIeCapabilityStructure { get; private set; }

        public ushort DeviceId { get; set; }

        public ushort VendorId { get; set; } = RenodeDeviceVendorId;

        public byte RevisionId { get; set; }

        public PCIBaseClass BaseClassCode { get; set; }

        public PCISubClass SubClassCode { get; set; }

        public uint ProgrammingInterface { get; set; }

        public ushort SubsystemId { get; set; }

        public ushort SubsystemVendorId { get; set; }

        public HeaderType HeaderType { get; }

        public virtual byte SecondaryBus => GetHeaderSpecificFieldValue(secondaryBus, nameof(SecondaryBus));

        public virtual byte SubordinateBus => GetHeaderSpecificFieldValue(subordinateBus, nameof(SubordinateBus));

        public virtual bool IsLinkDisabled
        {
            get
            {
                if(PCIeCapabilityStructure is null)
                {
                    throw new RecoverableException("No LinkDisable field available for non-PCIe device");
                }
                return PCIeCapabilityStructure.IsLinkDisabled;
            }
        }

        // This value uses currently (12.2026) unclaimed PCIe Vendor ID
        public const ushort RenodeDeviceVendorId = 0x5245;
        public const byte PCIeCapabilitiesOffset = 0x70;

        protected PCIeBasePeripheral(PCIeDeviceType deviceType)
        {
            this.HeaderType = deviceType.HeaderType;
            configurationMapper = new RegisterMapper(typeof(RegistersCommon));
            configurationMapper.RegisterEnumMapping(typeof(PCIeCapability.PCIeCapabilityRegisters), PCIeCapabilitiesOffset);
            if(HeaderType == HeaderType.Bridge)
            {
                configurationMapper.RegisterEnumMapping(typeof(RegistersBridge));
            }
            else if(HeaderType == HeaderType.Endpoint)
            {
                configurationMapper.RegisterEnumMapping(typeof(RegistersEndpoint));
            }
            this.baseAddressRegisters = new BaseAddressRegister[HeaderType.MaxNumberOfBARs];
            var registerMap = new Dictionary<long, DoubleWordRegister>
            {
                {(long)RegistersCommon.DeviceAndVendorId, new DoubleWordRegister(this)
                    .WithValueField(0, 16, FieldMode.Read, valueProviderCallback: _ => VendorId)
                    .WithValueField(16, 16, FieldMode.Read, valueProviderCallback: _ => DeviceId)
                },
                {(long)RegistersCommon.StatusAndConfiguration, new DoubleWordRegister(this) //unsupported fields do not have to be implemented. Maybe we should move it to inheriting classes?
                    // First 16 bits: command register. RW. Writing 0 to these fields should effectively disable all accesses but the configuration accesses
                    // I/O space is not implemented in Renode, so hardwired to 0
                    .WithTaggedFlag("I/O Space", 0)
                    // Normally Memory Space should be set for all bridges upstream to properly propagate packets
                    // Since Renode doesn't model the full TLP routing, it's only required to set it in the target device
                    .WithFlag(1, out memorySpaceEnabled, name: "Memory Space")
                    .WithTaggedFlag("Bus Master", 2)
                    .WithTaggedFlag("Special Cycles", 3)
                    .WithTaggedFlag("Memory Write and Invalidate Enable", 4)
                    .WithTaggedFlag("VGA Palette Snoop", 5)
                    .WithTaggedFlag("Parity Error Response", 6)
                    .WithReservedBits(7, 1)
                    .WithTaggedFlag("SERR# Enable", 8)
                    .WithTaggedFlag("Fast Back-to-Back Enable", 9)
                    .WithTaggedFlag("Interrupt Disable", 10)
                    .WithReservedBits(11, 8)
                    //Second 16 bits: status register. W1C.
                    .WithTaggedFlag("Interrupt Status", 19)
                    .WithFlag(20, FieldMode.Read, valueProviderCallback: _ => capabilities.Any(), name: "Capabilities List")
                    .WithTaggedFlag("66 MHz Capable", 21)
                    .WithReservedBits(22, 1)
                    .WithTaggedFlag("Fast Back-to-Back capable", 23)
                    .WithTaggedFlag("Master Data Parity Error", 24)
                    .WithTag("DEVSEL Timing", 25, 2)
                    .WithTaggedFlag("Signaled Target Abort", 27)
                    .WithTaggedFlag("Received Target Abort", 28)
                    .WithTaggedFlag("Received Master Abort", 29)
                    .WithTaggedFlag("Signaled System Error", 30)
                    .WithTaggedFlag("Detected Parity Error", 31)
                },
                {(long)RegistersCommon.ClassCode, new DoubleWordRegister(this)
                    .WithValueField(0, 8, FieldMode.Read, valueProviderCallback: _ => RevisionId)
                    .WithValueField(8, 8, FieldMode.Read, valueProviderCallback: _ => ProgrammingInterface)
                    .WithEnumField(16, 8, FieldMode.Read, valueProviderCallback: (PCISubClass _) => SubClassCode)
                    .WithEnumField(24, 8, FieldMode.Read, valueProviderCallback: (PCIBaseClass _) => BaseClassCode)
                },
                {(long)RegistersCommon.Header, new DoubleWordRegister(this)
                    .WithTag("Cacheline Size", 0, 8)
                    .WithTag("Latency Timer", 8, 8)
                    .WithEnumField(16, 8, FieldMode.Read, valueProviderCallback: (HeaderType _) => HeaderType)
                    .WithTag("BIST", 24, 8)
                },
                {(long)RegistersCommon.Capabilities, new DoubleWordRegister(this)
                    .WithValueField(0, 8, FieldMode.Read, valueProviderCallback: _ => capabilities.FirstOrDefault().Key)
                    .WithReservedBits(8, 24)
                },
                // This field has the same layout in both modes, but a different offset
                {(HeaderType == HeaderType.Endpoint ? (long)RegistersEndpoint.ExpansionROMBaseAddress : (long)RegistersBridge.ExpansionROMBaseAddress), new DoubleWordRegister(this)
                    // Expansion ROM is not supported
                    .WithTaggedFlag("Expansion ROM Enabled", 0, silent: true)
                    .WithTag("Expansion ROM Validation Status", 1, 3, silent: true)
                    .WithTag("Expansion ROM Validation Details", 4, 4, silent: true)
                    .WithReservedBits(8, 3)
                    .WithTag("Expansion ROM Base Address", 11, 21, silent: true)
                },
            };

            if(HeaderType == HeaderType.Bridge)
            {
                registerMap.Add((long)RegistersBridge.SubordinateSecondaryPrimaryBuses, new DoubleWordRegister(this)
                    // The bus above us, useful in Bus Mastering (EP->RC communication, where EP is an initiator)
                    // Currently it's unused in Renode but Linux needs to write to it to finish the bus enumeration.
                    .WithValueField(0, 8, name: "Primary Bus Number")
                    // Secondary Bus, used to determine the number of the bus downstream in relation to this bridge (immediately behind the bridge)
                    .WithValueField(8, 8, out secondaryBus, name: "Secondary Bus Number")
                    // Subordinate Bus is the highest reachable bus number downstream
                    .WithValueField(16, 8, out subordinateBus, name: "Subordinate Bus Number")
                    // In PCIe, hardwired to zero
                    .WithValueField(24, 8, FieldMode.Read, valueProviderCallback: _ => 0x0, name: "Secondary Latency Timer")
                );

                registerMap.Add((long)RegistersBridge.SecondaryStatusAndIOLimitBase, new DoubleWordRegister(this)
                    // I/O Space is currently unsupported in Renode. Any writes will be discarded
                    .WithTag("I/O Base", 0, 8, silent: true)
                    .WithTag("I/O Limit", 8, 8, silent: true)
                    .WithReservedBits(16, 5)
                    // Some of these flags are meant to be hardwired to 0 in PCIe standard
                    // Others are for errors that Renode doesn't simulate
                    // 66 MHz is hardwired to zero in PCIe
                    .WithFlag(21, FieldMode.Read, valueProviderCallback: _ => false, name: "66 MHz capable")
                    .WithReservedBits(22, 1)
                    // Hardwired to zero in PCIe
                    .WithFlag(23, FieldMode.Read, valueProviderCallback: _ => false, name: "Fast Back-to-Back Transactions Capable")
                    .WithTaggedFlag("Master Data Parity Error", 24)
                    // Hardwired to zero in PCIe
                    .WithValueField(25, 2, FieldMode.Read, valueProviderCallback: _ => 0, name: "DEVSEL Timing")
                    .WithTaggedFlag("Signaled Target Abort", 27)
                    .WithTaggedFlag("Received Target Abort", 28)
                    .WithTaggedFlag("Received Master Abort", 29)
                    .WithTaggedFlag("Received System Error", 30)
                    .WithTaggedFlag("Detected Parity Error", 31)
                );

                // Since Renode does not simulate TLP packets, there is no general concept of routing
                // and these registers are R/W only, with no effect on the packet flow
                // The BARs are instead registered directly into the Host's address space.
                registerMap.Add((long)RegistersBridge.MemoryLimitBase, new DoubleWordRegister(this)
                    .WithValueField(0, 16, name: "Memory Base")
                    .WithValueField(16, 16, name: "Memory Limit")
                );

                registerMap.Add((long)RegistersBridge.PrefetchableMemoryLimitBase, new DoubleWordRegister(this)
                    .WithValueField(0, 16, name: "Prefetchable Memory Base")
                    .WithValueField(16, 16, name: "Prefetchable Memory Limit")
                );

                registerMap.Add((long)RegistersBridge.PrefetchableMemoryBaseUpper, new DoubleWordRegister(this)
                    .WithValueField(0, 32, name: "Prefetchable Memory Base Upper 32 bits")
                );

                registerMap.Add((long)RegistersBridge.PrefetchableMemoryLimitUpper, new DoubleWordRegister(this)
                    .WithValueField(0, 32, name: "Prefetchable Memory Limit Upper 32 bits")
                );

                registerMap.Add((long)RegistersBridge.IOBaseLimitUpper, new DoubleWordRegister(this)
                    // I/O Space is currently unsupported in Renode. Any writes will be discarded
                    .WithTag("I/O Base Upper 16 Bits", 0, 16, silent: true)
                    .WithTag("I/O Base Limit 16 Bits", 16, 16, silent: true)
                );
            }
            else if(HeaderType == HeaderType.Endpoint)
            {
                registerMap.Add((long)RegistersEndpoint.CardbusCISPointer, new DoubleWordRegister(this)
                    // in PCI Express, hardwired to 0
                    .WithValueField(0, 32, FieldMode.Read, valueProviderCallback: _ => 0, name: "Cardbus CIS Pointer")
                );

                registerMap.Add((long)RegistersEndpoint.SubsystemIdAndSubsystemVendorId, new DoubleWordRegister(this)
                    .WithValueField(0, 16, FieldMode.Read, valueProviderCallback: _ => SubsystemVendorId, name: "Subsystem Vendor ID")
                    .WithValueField(16, 16, FieldMode.Read, valueProviderCallback: _ => SubsystemId, name: "Subsystem ID")
                );

                registerMap.Add((long)RegistersEndpoint.ReservedSpace, new DoubleWordRegister(this)
                    // reserved, hardwired to 0
                    .WithReservedBits(0, 32)
                );
            }

            registers = new DoubleWordRegisterCollection(this, registerMap);

            PCIeCapabilityStructure = new PCIeCapability(this, deviceType);
            AddCapability(PCIeCapabilitiesOffset, PCIeCapabilityStructure);
        }

        protected virtual void WriteDoubleWordToBar(uint bar, long offset, uint value)
        {
            this.Log(LogLevel.Warning, "Unhandled write to BAR {0}, offset 0x{1:X}, value 0x{2:X}.", bar, offset, value);
        }

        protected virtual uint ReadDoubleWordFromBar(uint bar, long offset)
        {
            this.Log(LogLevel.Warning, "Unhandled read from BAR {0}, offset 0x{1:X}.", bar, offset);
            return 0;
        }

        protected void AddBaseAddressRegister(IPCIeRouter parent, uint i, BaseAddressRegister register)
        {
            if(i >= HeaderType.MaxNumberOfBARs)
            {
                throw new ConstructionException($"Cannot add Base address register {i} as it exceeds the maximum amount of these registers for this type of peripheral ({HeaderType.MaxNumberOfBARs}).");
            }

            if(baseAddressRegisters[i] != null)
            {
                throw new ConstructionException($"Base address register number at {i} is already registered.");
            }
            baseAddressRegisters[i] = register;
            registers.AddRegister((long)RegistersCommon.BaseAddressRegister0 + 4 * i, new DoubleWordRegister(this)
                    .WithValueField(0, 32, changeCallback: (_, value) => baseAddressRegisters[i].Value = (uint)value,
                        valueProviderCallback: _ => baseAddressRegisters[i].Value, name: $"BAR{i}"))
                    .WithWriteCallback((_, value) => parent.RegisterBar(new Range(baseAddressRegisters[i].BaseAddress, baseAddressRegisters[i].RequestedSize), this, i));
        }

        protected void DisableBaseAddressRegister(uint i)
        {
            if(i >= HeaderType.MaxNumberOfBARs)
            {
                throw new ConstructionException($"Cannot add Base address register {i} as it exceeds the maximum amount of these registers for this type of peripheral ({HeaderType.MaxNumberOfBARs}).");
            }
            if(baseAddressRegisters[i] != null)
            {
                throw new ConstructionException($"Base address register number at {i} is already registered.");
            }
            // A dummy BAR, so it cannot be re-added via `AddBaseAddressRegister` and cause conflicts
            baseAddressRegisters[i] = MemoryBaseAddressRegister.DummyMemoryBAR;
            registers.AddRegister(
                (long)RegistersCommon.BaseAddressRegister0 + 4 * i,
                new DoubleWordRegister(this)
                    // Hardwired to zero, means that BAR is not supported for this peripheral
                    .WithValueField(0, 32, valueProviderCallback: _ => 0x0, name: $"BAR{i}")
            );
        }

        protected void AddCapability(byte initialOffset, Capability capability)
        {
            if(initialOffset < CapabilitiesOffset)
            {
                throw new ConstructionException($"Capability offset (0x{initialOffset:X}) is below the minimal address (0x{CapabilitiesOffset:X})");
            }
            if(capabilities.ContainsKey(initialOffset))
            {
                throw new ConstructionException($"Capability already registered at 0x{initialOffset}");
            }
            if(capabilities.Any())
            {
                var lastCapability = capabilities.Last();
                lastCapability.Value.NextCapability = initialOffset;
            }
            capabilities.Add(initialOffset, capability);
            foreach(var (address, register) in capability.Registers)
            {
                registers.AddRegister(address + initialOffset, register);
            }
        }

        protected readonly DoubleWordRegisterCollection registers;
        protected readonly RegisterMapper configurationMapper;

        private byte GetHeaderSpecificFieldValue(IValueRegisterField field, string name)
        {
            if(field is null)
            {
                throw new RecoverableException($"The property {name} is unsupported for this device type: {HeaderType}");
            }
            return (byte)field.Value;
        }

        private void EnsureHeaderAcceptable(HeaderType header, PCIeDeviceType? deviceType)
        {
            var headerWithoutMultiFunctionFlag = header & ~HeaderType.MultiFunctionDevice;
            //we do not check "HasFlag, because a) Endpoint == 0, b) they are mutually exclusive
            if(!(headerWithoutMultiFunctionFlag == HeaderType.Bridge || headerWithoutMultiFunctionFlag == HeaderType.Endpoint))
            {
                throw new ConstructionException($"Currently only devices of type {HeaderType.Bridge} and {HeaderType.Endpoint} are supported.");
            }

            if(deviceType is null)
            {
                // The device type, if unspecified, is going to be inferred based on the header and then it's always valid.
                return;
            }

            if(header == HeaderType.Bridge && !deviceType.Value.IsValidBridgeType)
            {
                throw new ConstructionException($"{deviceType} is not a valid Bridge Type device.");
            }
            if(header == HeaderType.Endpoint && !deviceType.Value.IsValidEndpointType)
            {
                throw new ConstructionException($"{deviceType} is not a valid Endpoint Type device.");
            }
        }

        private readonly IValueRegisterField secondaryBus;
        private readonly IValueRegisterField subordinateBus;

        private readonly IFlagRegisterField memorySpaceEnabled;

        private readonly BaseAddressRegister[] baseAddressRegisters;
        private readonly SortedDictionary<byte, Capability> capabilities = new ();

        private const byte CapabilitiesOffset = 0x40;

        protected enum RegistersCommon
        {
            DeviceAndVendorId = 0x0,
            StatusAndConfiguration = 0x4,
            ClassCode = 0x8,
            Header = 0xc,
            BaseAddressRegister0 = 0x10,
            BaseAddressRegister1 = 0x14,
            //missing offsets are type-specific
            Capabilities = 0x34,
        }

        // Common registers, not defined in the specialized enums
        // might be defined in RegistersCommon
        protected enum RegistersBridge
        {
            SubordinateSecondaryPrimaryBuses = 0x18,
            SecondaryStatusAndIOLimitBase = 0x1C,
            MemoryLimitBase = 0x20,
            PrefetchableMemoryLimitBase = 0x24,
            PrefetchableMemoryBaseUpper = 0x28,
            PrefetchableMemoryLimitUpper = 0x2C,
            IOBaseLimitUpper = 0x30,
            // Capabilities = 0x34 (common for both EP and Bridge)
            ExpansionROMBaseAddress = 0x38,
        }

        protected enum RegistersEndpoint
        {
            // BARs above the second one are relevant in some EPs only
            BaseAddressRegister2 = 0x18,
            BaseAddressRegister3 = 0x1C,
            BaseAddressRegister4 = 0x20,
            BaseAddressRegister5 = 0x24,
            CardbusCISPointer = 0x28,
            SubsystemIdAndSubsystemVendorId = 0x2C,
            ExpansionROMBaseAddress = 0x30,
            // Capabilities = 0x34 (common for both EP and Bridge)
            ReservedSpace = 0x38,
        }
    }
}
