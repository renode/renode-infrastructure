//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;

using Antmicro.Renode.Core.Structure;

namespace Antmicro.Renode.Peripherals.PCI;

public readonly struct PCIAddress : IRegistrationPoint, IEquatable<PCIAddress>
{
    public PCIAddress(byte device, byte function = 0)
    {
        Device = device;
        Function = function;
    }

    public PCIAddress(byte bus, byte device, byte function)
    {
        Bus = bus;
        Device = device;
        Function = function;
    }

    public override bool Equals(object other)
    {
        if(other is PCIAddress address)
        {
            return Equals(address);
        }
        return false;
    }

    public bool Equals(PCIAddress other)
    {
        return (Bus == other.Bus && Device == other.Device && Function == other.Function);
    }

    public override int GetHashCode()
    {
        // All components of the hash code are one byte wide only
        return HashCode.Combine(Bus, Device, Function);
    }

    public override string ToString()
    {
        if(Bus is null)
        {
            return $"Device: {Device}, Function {Function}";
        }
        else
        {
            return $"Bus: {Bus}, Device: {Device}, Function {Function}";
        }
    }

    public byte? Bus { get; init; }

    public byte Device
    {
        get;
        init
        {
            if(value >= 32)
            {
                throw new ArgumentException($"Device has to be less than 32, received {value}");
            }
            field = value;
        }
    }

    public byte Function
    {
        get;
        init
        {
            if(value >= 8)
            {
                throw new ArgumentException($"Function has to be less than 8, received {value}");
            }
            field = value;
        }
    }

    public string PrettyString => ToString();
}
