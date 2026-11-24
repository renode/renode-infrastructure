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
        }

        public uint MemoryReadDoubleWord(uint bar, long offset)
        {
            if(bar >= baseAddressRegisters.Length || baseAddressRegisters[bar] == null)
            {
                this.Log(LogLevel.Warning, "Trying to read from unimplemented BAR {0}, offset 0x{1:X}.", bar, offset);
                return 0;
            }
            if(baseAddressRegisters[bar].RequestedSize < offset)
            {
                this.Log(LogLevel.Error, "Trying to read outside the limits of BAR {0}, offset 0x{1:X}. The BAR requested 0x{2:X} bytes. This may indicate a problem in PCIe routing.", bar, offset, baseAddressRegisters[bar].RequestedSize);
                return 0;
            }
            return ReadDoubleWordFromBar(bar, offset);
        }

        public void MemoryWriteDoubleWord(uint bar, long offset, uint value)
        {
            if(bar >= baseAddressRegisters.Length || baseAddressRegisters[bar] == null)
            {
                this.Log(LogLevel.Warning, "Trying to write to unimplemented BAR {0}, offset 0x{1:X}, value 0x{2:X}.", bar, offset, value);
                return;
            }
            if(baseAddressRegisters[bar].RequestedSize < offset)
            {
                this.Log(LogLevel.Error, "Trying to write outside the limits of BAR {0}, offset 0x{1:X}, value 0x{2:X}. The BAR requested 0x{3:X} bytes. This may indicate a problem in PCIe routing.", bar, offset, value, baseAddressRegisters[bar].RequestedSize);
                return;
            }
            WriteDoubleWordToBar(bar, offset, value);
        }

        public PCIeCapability GetPCIeCapability(int nth = 0)
        {
            return capabilities.Values.OfType<PCIeCapability>().Skip(nth).First();
        }

        public virtual string OffsetToString(long offset) => configurationMapper.ToString(offset) ?? "<undefined>";

        public ushort DeviceId { get; set; }

        public ushort VendorId { get; set; }

        public byte RevisionId { get; set; }

        public PCIBaseClass BaseClassCode { get; set; }

        public PCISubClass SubClassCode { get; set; }

        public uint ProgrammingInterface { get; set; }

        public ushort SubsystemId { get; set; }

        public ushort SubsystemVendorId { get; set; }

        public HeaderType HeaderType { get; }

        public const byte PCIeCapabilitiesOffset = 0x70;

        protected PCIeBasePeripheral(HeaderType headerType)
        {
            if(!IsHeaderAcceptable(headerType))
            {
                throw new ConstructionException($"Currently only devices of type {HeaderType.Bridge} or {HeaderType.Endpoint} are supported.");
            }
            configurationMapper = new RegisterMapper(typeof(RegistersCommon));
            configurationMapper.RegisterEnumMapping(typeof(PCIeCapability.PCIeCapabilityRegisters), PCIeCapabilitiesOffset);
            if(headerType == HeaderType.Bridge)
            {
                configurationMapper.RegisterEnumMapping(typeof(RegistersBridge));
            }
            else if(headerType == HeaderType.Endpoint)
            {
                configurationMapper.RegisterEnumMapping(typeof(RegistersEndpoint));
            }
            this.HeaderType = headerType;
            this.baseAddressRegisters = new BaseAddressRegister[headerType.MaxNumberOfBARs()];
            var registerMap = new Dictionary<long, DoubleWordRegister>
            {
                {(long)RegistersCommon.DeviceAndVendorId, new DoubleWordRegister(this)
                    .WithValueField(0, 16, FieldMode.Read, valueProviderCallback: _ => VendorId)
                    .WithValueField(16, 16, FieldMode.Read, valueProviderCallback: _ => DeviceId)
                },
                {(long)RegistersCommon.StatusAndConfiguration, new DoubleWordRegister(this) //unsupported fields do not have to be implemented. Maybe we should move it to inheriting classes?
                    //First 16 bits: command register. RW. Writing 0 to these fields should effectively disable all accesses but the configuration accesses
                    .WithTaggedFlag("I/O Space", 0)
                    .WithTaggedFlag("Memory Space", 1)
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
                    .WithTaggedFlag("66 MHz Capabale", 21)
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
                    .WithEnumField(16, 8, FieldMode.Read, valueProviderCallback: (HeaderType _) => headerType)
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

            if(headerType == HeaderType.Bridge)
            {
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
            AddCapability(PCIeCapabilitiesOffset, new PCIeCapability(this));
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
            if(i >= HeaderType.MaxNumberOfBARs())
            {
                throw new ConstructionException($"Cannot add Base address register {i} as it exceeds the maximum amount of these registers for this type of peripheral.");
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
            if(i >= HeaderType.MaxNumberOfBARs())
            {
                throw new ConstructionException($"Cannot add Base address register {i} as it exceeds the maximum amount of these registers for this type of peripheral.");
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

        private bool IsHeaderAcceptable(HeaderType header)
        {
            var headerWithoutMultiFunctionFlag = header & ~HeaderType.MultiFunctionDevice;
            //we do not check "HasFlag, because a) Endpoint == 0, b) they are mutually exclusive
            return headerWithoutMultiFunctionFlag == HeaderType.Bridge || headerWithoutMultiFunctionFlag == HeaderType.Endpoint;
        }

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
            SecondaryStatus = 0x1C,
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