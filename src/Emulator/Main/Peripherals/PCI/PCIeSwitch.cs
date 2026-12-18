//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;

namespace Antmicro.Renode.Peripherals.PCI;

public class PCIeSwitch : PCIeBridge
{
    // PCIeSwitch is a collection of Bridges, connected over a virtual PCIe bus
    // This class spawns one ingress Bridge, and a number of egress bridges and connects them together
    public PCIeSwitch(IMachine machine, uint numberOfEgressPorts, ushort vendorId = RenodeDeviceVendorId, ushort deviceId = 0xBBB0, bool incrementDeviceId = false)
        : base(machine, BridgeType.Ingress, vendorId, deviceId)
    {
        // Ingress (upstream) port (alias to self)
        IngressPort = this;

        if(numberOfEgressPorts > MaximumNumberOfEgressPorts)
        {
            throw new ConstructionException($"No more than 32 egress ports are permitted on the {nameof(PCIeSwitch)}, requested {numberOfEgressPorts}.");
        }

        for(int i = 0; i < numberOfEgressPorts; ++i)
        {
            if(incrementDeviceId)
            {
                ++deviceId;
            }
            EgressPorts.Add(new PCIeBridge(machine, PCIeBridge.BridgeType.Egress, vendorId, deviceId));
        }

        machine.PeripheralsChanged += RegisterBridges;
    }

    public override void Register(IPCIePeripheral peripheral, PCIAddress registrationPoint)
    {
        if(EgressPorts.Count <= registrationPoint.Device)
        {
            throw new RegistrationException($"Cannot register Device: {registrationPoint}, because this switch has only {EgressPorts.Count} egress ports");
        }
        EgressPorts[registrationPoint.Device].Register(peripheral, new PCIAddress(0, registrationPoint.Function));
    }

    public override void Unregister(IPCIePeripheral peripheral)
    {
        throw new RecoverableException($"Removing from {nameof(PCIeSwitch)} is unsupported; remove directly from egress ports instead");
    }

    public PCIeBridge IngressPort { get; }

    public List<PCIeBridge> EgressPorts { get; } = new();

    // Since the Switch itself, and the egress Bridges are not registered at the time of the construction,
    // we need to defer registering the egress Bridges until the Switch becomes registered in the Machine.
    // Similarly, since the peripheral starts without a name, we wait until it gets assigned a name,
    // to set the names for the egress Bridges
    private void RegisterBridges(IMachine machine, PeripheralsChangedEventArgs changedEventArgs)
    {
        if(changedEventArgs.Peripheral != this)
        {
            return;
        }
        if(changedEventArgs is PeripheralsAddedEventArgs addedEventArgs)
        {
            if(addedEventArgs.RegistrationPoint is PCIAddress)
            {
                // Self is already registered as the Ingress port
                // Register Egress ports as children of `this`
                byte dev = 0;
                foreach(var egress in EgressPorts)
                {
                    base.Register(egress, new PCIAddress(dev++));
                }
            }
        }
        else if(changedEventArgs.Operation == PeripheralsChangedEventArgs.PeripheralChangeType.NameChanged)
        {
            ushort dev = 0;
            foreach(var egress in EgressPorts)
            {
                // Set names only after the switch gets its own name
                machine.SetLocalName(egress, $"{machine.GetLocalName(this)}_egress_port_{dev++}");
            }
        }
    }

    // Creating more ports would result in unaddressable devices, due to how PCI addressing works
    private const int MaximumNumberOfEgressPorts = 32;
}
