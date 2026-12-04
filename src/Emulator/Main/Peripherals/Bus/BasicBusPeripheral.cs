//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using Antmicro.Renode.Core;

namespace Antmicro.Renode.Peripherals.Bus;

public abstract class BasicBusPeripheral : IBusPeripheral, IHasBusController
{
    public abstract void Reset();

    // `IHasBusController` has the same property with the same implementation but it can only be called on `this` casted
    // to `IHasBusController`. With this property one can simply use `BusController` in derived classes without casting.
    //
    // There is no way to use the interface's `BusController` here, not at all, because `BusController` on `this` will
    // always call this property regardless of casting.
    public IBusController BusController => Machine.GetSystemBus(this);

    public IMachine Machine { get; }

    protected BasicBusPeripheral(IMachine machine)
    {
        Machine = machine;
    }
}
