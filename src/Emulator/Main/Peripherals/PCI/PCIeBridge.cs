//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Collections.Generic;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Exceptions;

namespace Antmicro.Renode.Peripherals.PCI;

public class PCIeBridge : PCIeBasePeripheral, IPCIeBridge, IPeripheralContainer<IPCIePeripheral, PCIAddress>
{
    public PCIeBridge(IMachine machine, BridgeType type, ushort vendorId = RenodeDeviceVendorId, ushort deviceId = 0xBBBB)
        : base(ToDeviceType(type))
    {
        this.machine = machine;
        this.bridgeType = type;

        BaseClassCode = PCIBaseClass.Bridge;
        SubClassCode = PCISubClass.BridgePCI;

        // No MMIO registers to configure for this bridge type
        DisableBaseAddressRegister(0);
        DisableBaseAddressRegister(1);

        VendorId = vendorId;
        DeviceId = deviceId;
    }

    public virtual void Register(IPCIePeripheral peripheral, PCIAddress registrationPoint)
    {
        if(bridgeType != BridgeType.Ingress && registrationPoint.Device != 0)
        {
            // Only allow registering multiple bridges if this bridge is not an Ingress port of a Switch
            // This simulates existence of a virtual PCIe link inside a Switch
            // otherwise, PCIe links need to be point to point
            throw new RegistrationException($"PCIe Bridges are point-to-point. Cannot register a Device: {registrationPoint.Device}, because this bridge is of {nameof(BridgeType.Ingress)} type");
        }
        if(!registeredPCIePeripherals.TryAdd(registrationPoint, peripheral))
        {
            throw new RegistrationException($"The specified registration point: {registrationPoint} is already in use.");
        }
        machine.RegisterAsAChildOf(this, peripheral, registrationPoint);
    }

    public virtual IEnumerable<PCIAddress> GetRegistrationPoints(IPCIePeripheral peripheral)
    {
        return registeredPCIePeripherals.Keys;
    }

    public virtual void Unregister(IPCIePeripheral peripheral)
    {
        var toRemove = registeredPCIePeripherals.Where(x => x.Value.Equals(peripheral)).Select(x => x.Key).ToList();
        if(toRemove.Count == 0)
        {
            throw new RegistrationException($"The specified peripheral: {peripheral} was never registered.");
        }
        foreach(var key in toRemove)
        {
            registeredPCIePeripherals.Remove(key);
        }
        machine.UnregisterAsAChildOf(this, peripheral);
    }

    public virtual IEnumerable<IRegistered<IPCIePeripheral, PCIAddress>> Children => registeredPCIePeripherals.Select(x => Registered.Create(x.Value, x.Key));

    Dictionary<PCIAddress, IPCIePeripheral> IPCIeBridge.DownstreamPCIePeripherals => registeredPCIePeripherals;

    protected readonly IMachine machine;
    protected readonly BridgeType bridgeType;

    private static PCIeDeviceType ToDeviceType(BridgeType type)
    {
        return type switch
        {
            BridgeType.Default => PCIeDeviceType.RootPortOfPCIExpressRootComplex,
            BridgeType.Ingress => PCIeDeviceType.UpstreamPortOfPCIExpressSwitch,
            BridgeType.Egress => PCIeDeviceType.DownstreamPortOfPCIExpressSwitch,
            _ => throw new ArgumentException($"{type} is not valid for {nameof(PCIeBridge)}"),
        };
    }

    private readonly Dictionary<PCIAddress, IPCIePeripheral> registeredPCIePeripherals = new();

    public enum BridgeType
    {
        Default,
        // The ones below are used in a Switch construction
        Ingress,
        Egress,
    }
}
