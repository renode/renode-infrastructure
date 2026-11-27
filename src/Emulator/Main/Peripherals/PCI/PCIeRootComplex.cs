//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;

namespace Antmicro.Renode.Peripherals.PCI;

public class PCIeRootComplex : IPeripheral, IPeripheralContainer<IPCIePeripheral, PCIAddress>
{
    public PCIeRootComplex(IMachine machine, byte rootBusNumber = 0)
    {
        rootComplexVirtualBus = rootBusNumber;
        this.machine = machine;
    }

    public virtual void Reset()
    {
    }

    public bool TryGetPeripheral(PCIAddress address, out IPCIePeripheral device)
    {
        if(address.Bus == rootComplexVirtualBus)
        {
            return registeredPCIePeripherals.TryGetValue(new PCIAddress(address.Device, address.Function), out device);
        }
        device = null;
        foreach(var bridge in registeredPCIePeripherals.Values.OfType<IPCIeBridge>())
        {
            if(bridge.TryGetPeripheral(address, out var candidate))
            {
                if(device != null)
                {
                    this.ErrorLog($"Ambiguous PCIe config routing for {address}: multiple downstream bridges claim bus {address.Bus}, first two matched: {device} and {candidate}");
                    device = null;
                    return false;
                }
                device = candidate;
            }
        }
        return device != null;
    }

    // Type address separately, so the method can be seen in the Monitor
    public IPCIePeripheral GetPeripheral(byte bus, byte device, byte function)
    {
        var address = new PCIAddress(bus, device, function);
        if(!TryGetPeripheral(address, out var peripheral))
        {
            throw new RecoverableException($"No such address in the PCIe topology or the routing is not configured properly: {address}");
        }
        return peripheral;
    }

    public bool TryGetPeripheralAddress(IPCIePeripheral peripheral, [NotNullWhen(true)] out PCIAddress? address)
    {
        foreach(var entry in registeredPCIePeripherals)
        {
            if(entry.Value == peripheral)
            {
                address = new PCIAddress(rootComplexVirtualBus, entry.Key.Device, entry.Key.Function);
                return true;
            }
        }
        foreach(var bridge in registeredPCIePeripherals.Values.OfType<IPCIeBridge>())
        {
            if(bridge.TryGetPeripheralAddress(peripheral, out address))
            {
                return true;
            }
        }
        address = null;
        return false;
    }

    public PCIAddress GetPeripheralAddress(IPCIePeripheral peripheral)
    {
        if(!TryGetPeripheralAddress(peripheral, out var address))
        {
            // Peripherals will not show in the topology if the Secondary Bus number is not configured
            throw new RecoverableException($"No such peripheral in the PCIe topology or the routing is not configured properly: {peripheral.GetName()}");
        }
        return address.Value;
    }

    public IEnumerable<PCIAddress> GetRegistrationPoints(IPCIePeripheral peripheral)
    {
        return registeredPCIePeripherals.Keys;
    }

    public void Register(IPCIePeripheral peripheral, PCIAddress registrationPoint)
    {
        if(!registeredPCIePeripherals.TryAdd(registrationPoint, peripheral))
        {
            throw new RegistrationException($"The specified registration point: {registrationPoint} is already in use.");
        }
        machine.RegisterAsAChildOf(this, peripheral, registrationPoint);
    }

    public void Unregister(IPCIePeripheral peripheral)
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

    public IEnumerable<IRegistered<IPCIePeripheral, PCIAddress>> Children => registeredPCIePeripherals.Select(x => Registered.Create(x.Value, x.Key));

    // Peripherals directly connected to the Root Complex (Registered on Bus 0 - such as Root Port or Root Complex Integrated Endpoints)
    private readonly Dictionary<PCIAddress, IPCIePeripheral> registeredPCIePeripherals = new();
    private readonly IMachine machine;

    private readonly byte rootComplexVirtualBus;
}
