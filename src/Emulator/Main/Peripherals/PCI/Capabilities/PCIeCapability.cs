//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Diagnostics;

using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.PCI.Capabilities
{
    // Note: implementors of this class shall permit 16 bit access in addition to 32 bit access
    public class PCIeCapability : Capability
    {
        public PCIeCapability(PCIeBasePeripheral parent) : base(parent, PCIeCapabilityId, PCIeCapabilitySize)
        {
            Registers.Add((long)PCIeCapabilityRegisters.PCIExpressCapabilitiesRegister, new DoubleWordRegister(parent)
                .WithValueField(0, 8, FieldMode.Read, valueProviderCallback: _ => Id, name: "PCI Express Cap ID")
                .WithValueField(8, 8, FieldMode.Read, valueProviderCallback: _ => NextCapability, name: "Next Cap Pointer")
                .WithValueField(16, 4, FieldMode.Read, valueProviderCallback: _ => 0x2 /* current specification */, name: "Capability Version")
                .WithEnumField(20, 4, FieldMode.Read, valueProviderCallback: (DeviceType _) => parent.HeaderType.HasFlag(HeaderType.Bridge) ? DeviceType.RootPortOfPCIExpressRootComplex : DeviceType.PCIExpressEndpoint, name: "Device/Port Type") // this is a guess and an approximation to the two types of devices we have
                .WithFlag(24, FieldMode.Read, valueProviderCallback: _ => false, name: "Slot Implemented")
                .WithTag("Interrupt Message Number", 25, 5)
                .WithReservedBits(30, 1)
                .WithFlag(31, FieldMode.Read, valueProviderCallback: _ => false, name: "Flit Mode Supported ")
            );

            Registers.Add((long)PCIeCapabilityRegisters.LinkStatusAndControl, new DoubleWordRegister(parent)
                .WithTag("Active State Power Management Control", 0, 2)
                .WithTaggedFlag("PTM Propagation Delay Adaptation Interpretation B", 2)
                .WithTaggedFlag("Read Completion Boundary", 3)
                .WithFlag(4, out linkDisabled, name: "Link Disable")
                .WithTaggedFlag("Retrain Link", 5)
                .WithTaggedFlag("Common Clock Configuration", 6)
                .WithTaggedFlag("Extended Synch", 7)
                .WithTaggedFlag("Enable Clock Power Management", 8)
                .WithTaggedFlag("Hardware Autonomous Width Disable", 9)
                .WithTaggedFlag("Link Bandwidth Management Interrupt Enable", 10)
                .WithTaggedFlag("Link Autonomous Bandwidth Interrupt Enable", 11)
                .WithTaggedFlag("SRIS Clocking", 12)
                .WithTaggedFlag("Flit Mode Disable", 13)
                .WithTag("DRS Signaling Control", 14, 2)
                .WithValueField(16, 4, FieldMode.Read, valueProviderCallback: _ => currentLinkSpeed, name: "Current Link Speed")
                .WithValueField(20, 6, FieldMode.Read, valueProviderCallback: _ => negotiatedLinkWidth, name: "Negotiated Link Width")
                // Undefined value, any write is enabled
                .WithIgnoredBits(26, 1)
                .WithTaggedFlag("Link Training", 27)
                .WithTaggedFlag("Slot Clock Configuration", 28)
                .WithTaggedFlag("Data Link Layer Link Active", 29)
                .WithTaggedFlag("Link Bandwidth Management Status", 30)
                .WithTaggedFlag("Link Autonomous Bandwidth Status", 31)
            );

            Registers.Add((long)PCIeCapabilityRegisters.LinkCapabilities2, new DoubleWordRegister(parent)
                .WithReservedBits(0, 1)
                .WithValueField(1, 7, FieldMode.Read, valueProviderCallback: _ => supportedLinkSpeeds, name: "Supported Link Speeds")
                .WithTaggedFlag("Crosslink Supported", 8)
                .WithTag("Lower SKP OS Generation Supported Speeds Vector", 9, 7)
                .WithTag("Lower SKP OS Reception Supported Speeds Vector", 16, 7)
                .WithTaggedFlag("Retimer Presence Detect Supported", 23)
                .WithTaggedFlag("Two Retimers Presence Detect Supported", 24)
                .WithReservedBits(25, 6)
                .WithTaggedFlag("DRS Supported", 31)
            );

            Registers.Add((long)PCIeCapabilityRegisters.LinkCapabilities, new DoubleWordRegister(parent)
                .WithValueField(0, 4, FieldMode.Read, valueProviderCallback: _ => maxLinkSpeed, name: "Max Link Speed")
                .WithValueField(4, 6, FieldMode.Read, valueProviderCallback: _ => maxLinkWidth, name: "Max Link Width")
                // No support for Power State management in Renode
                .WithValueField(10, 2, FieldMode.Read, valueProviderCallback: _ => 0x0, name: "Active State Power Management Support ")
                .WithTag("L0s Exit Latency", 12, 3)
                .WithTag("L1 Exit Latency", 15, 3)
                .WithTaggedFlag("Clock Power Management", 18)
                .WithTaggedFlag("Surprise Down Error Reporting Capable", 19)
                .WithTaggedFlag("Data Link Layer Link Active Reporting Capable", 20)
                .WithTaggedFlag("Link Bandwidth Notification Capability", 21)
                .WithTaggedFlag("ASPM Optionality Compliance", 22)
                .WithReservedBits(23, 1)
                .WithTag("Port Number", 24, 8)
            );
        }

        public void SetSupportedLinkSpeeds(PCIeLinkSpeeds speeds)
        {
            supportedLinkSpeeds = (ulong)speeds;
        }

        public void SetCurrentLinkSpeed(PCIeLinkSpeeds speeds)
        {
            if(!EnsureSpeedIsValid(speeds, out var currentSpeed))
            {
                return;
            }
            if(SpeedToCurrentSpeed((PCIeLinkSpeeds)currentSpeed) > maxLinkSpeed)
            {
                parent.ErrorLog("Speed: {0} is greater than the maximum: {1} supported in this device", currentSpeed, maxLinkSpeed);
                return;
            }
            currentLinkSpeed = SpeedToCurrentSpeed((PCIeLinkSpeeds)currentSpeed);
        }

        public void SetMaximumLinkSpeed(PCIeLinkSpeeds speeds)
        {
            if(!EnsureSpeedIsValid(speeds, out var currentSpeed))
            {
                return;
            }
            maxLinkSpeed = SpeedToCurrentSpeed((PCIeLinkSpeeds)currentSpeed);
        }

        public void SetMaximumLinkWidth(uint width)
        {
            if(!EnsureWidthIsValid(width))
            {
                return;
            }
            maxLinkWidth = (ulong)width;
        }

        public void SetNegotiatedLinkWidth(uint width)
        {
            if(!EnsureWidthIsValid(width))
            {
                return;
            }
            if((ulong)width > maxLinkWidth)
            {
                parent.ErrorLog("Width: {0} is greater than the maximum: {1} supported in this device", width, maxLinkWidth);
                return;
            }
            negotiatedLinkWidth = (ulong)width;
        }

        public bool IsLinkDisabled => linkDisabled.Value;

        private bool EnsureSpeedIsValid(PCIeLinkSpeeds speed, out ulong currentSpeed)
        {
            currentSpeed = 0;
            if(!BitHelper.IsOneHot((ulong)speed))
            {
                parent.ErrorLog("Speed {0} is not one-hot encoded", speed);
                return false;
            }
            currentSpeed = supportedLinkSpeeds & (ulong)speed;
            if(currentSpeed == 0)
            {
                parent.ErrorLog("Speed {0} is not supported in this device", speed);
                return false;
            }
            return true;
        }

        private bool EnsureWidthIsValid(uint width)
        {
            if(!BitHelper.IsOneHot(width))
            {
                parent.ErrorLog("Width {0} is not one-hot encoded", width);
                return false;
            }
            if(width > 16)
            {
                parent.ErrorLog("Link width of {0} is not supported in this device", width);
                return false;
            }
            return true;
        }

        private ulong SpeedToCurrentSpeed(PCIeLinkSpeeds speed) => speed switch
        {
            PCIeLinkSpeeds.GTs_2_5 => 1,
            PCIeLinkSpeeds.GTs_5_0 => 2,
            PCIeLinkSpeeds.GTs_8_0 => 3,
            PCIeLinkSpeeds.GTs_16_0 => 4,
            PCIeLinkSpeeds.GTs_32_0 => 5,
            PCIeLinkSpeeds.GTs_64_0 => 6,
            _ => throw new UnreachableException(),
        };

        private ulong maxLinkWidth;
        private ulong currentLinkSpeed;
        private ulong maxLinkSpeed;
        private ulong negotiatedLinkWidth;
        private ulong supportedLinkSpeeds;

        private readonly IFlagRegisterField linkDisabled;

        private const uint PCIeCapabilitySize = 0x3C;
        private const byte PCIeCapabilityId = 0x10;

        public enum PCIeCapabilityRegisters
        {
            PCIExpressCapabilitiesRegister = 0x0,
            DeviceCapabilities = 0x4,
            DeviceStatusAndControl = 0x8,
            LinkCapabilities = 0xC,
            LinkStatusAndControl = 0x10,
            SlotCapabilities = 0x14,
            SlotStatusAndControl = 0x18,
            RootCapabilitiesAndControl = 0x1C,
            RootStatus = 0x20,
            DeviceCapabilities2 = 0x24,
            DeviceStatusAndControl2 = 0x28,
            LinkCapabilities2 = 0x2C,
            LinkStatusAndControl2 = 0x30,
            SlotCapabilities2 = 0x34,
            SlotStatusAndControl2 = 0x38,
        }

        [Flags]
        public enum PCIeLinkSpeeds
        {
            GTs_2_5 = (1 << 0),
            GTs_5_0 = (1 << 1),
            GTs_8_0 = (1 << 2),
            GTs_16_0 = (1 << 3),
            GTs_32_0 = (1 << 4),
            GTs_64_0 = (1 << 5),
        }

        private enum DeviceType
        {
            PCIExpressEndpoint = 0x0,
            LegacyPCIExpressEndpoint = 0x1,
            RootPortOfPCIExpressRootComplex = 0x4,
            UpstreamPortOfPCIExpressSwitch = 0x5,
            DownstreamPortOfPCIExpressSwitch = 0x6,
            PCIExpressToPCIBridge = 0x7,
            PCIToPCIExpressBridge = 0x8,
            RootComplexIntegratedEndpoint = 0x9,
            RootComplexEventCollector = 0xA,
        }
    }
}
