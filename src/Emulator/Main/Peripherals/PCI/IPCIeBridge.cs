//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

using Antmicro.Renode.Logging;

namespace Antmicro.Renode.Peripherals.PCI;

public interface IPCIeBridge : IPeripheral
{
    public bool TryGetPeripheral(PCIAddress target, out IPCIePeripheral device)
    {
        device = null;
        if(IsLinkDisabled || SecondaryBus == 0 || target.Bus < SecondaryBus || target.Bus > SubordinateBus)
        {
            return false;
        }
        if(target.Bus == SecondaryBus)
        {
            return DownstreamPCIePeripherals.TryGetValue(new PCIAddress(target.Device, target.Function), out device);
        }
        foreach(var bridge in DownstreamPCIePeripherals.Values.OfType<IPCIeBridge>())
        {
            if(bridge.TryGetPeripheral(target, out var candidate))
            {
                if(device != null)
                {
                    this.ErrorLog($"Ambiguous PCIe config routing for {target}: multiple downstream bridges claim bus {target.Bus}, first two matched: {device} and {candidate}");
                    device = null;
                    return false;
                }
                device = candidate;
            }
        }
        return device != null;
    }

    public bool TryGetPeripheralAddress(IPCIePeripheral peripheral, [NotNullWhen(true)] out PCIAddress? address)
    {
        address = null;
        if(IsLinkDisabled || SecondaryBus == 0 || SubordinateBus < SecondaryBus)
        {
            // Non functional, or misconfigured link; we can't return the address, because it's not valid
            return false;
        }
        foreach(var entry in DownstreamPCIePeripherals)
        {
            if(entry.Value == peripheral)
            {
                address = new PCIAddress(SecondaryBus, entry.Key.Device, entry.Key.Function);
                return true;
            }
        }
        foreach(var bridge in DownstreamPCIePeripherals.Values.OfType<IPCIeBridge>())
        {
            if(bridge.TryGetPeripheralAddress(peripheral, out var downstreamAddress))
            {
                if(downstreamAddress.Value.Bus > SecondaryBus && downstreamAddress.Value.Bus <= SubordinateBus)
                {
                    // After going up, we again check if the address is valid
                    // otherwise, warn the user
                    address = downstreamAddress;
                    return true;
                }
                else
                {
                    this.ErrorLog($"Found the peripheral at {downstreamAddress} but the link is misconfigured");
                    continue;
                }
            }
        }
        return false;
    }

    public byte SecondaryBus { get; }

    public byte SubordinateBus { get; }

    public bool IsLinkDisabled { get; }

    protected Dictionary<PCIAddress, IPCIePeripheral> DownstreamPCIePeripherals { get; }
}
