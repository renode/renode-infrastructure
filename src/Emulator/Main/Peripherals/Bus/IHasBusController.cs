//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using Antmicro.Renode.Core;

namespace Antmicro.Renode.Peripherals.Bus;

public interface IHasBusController : IPeripheral
{
    public IBusController BusController => Machine.GetSystemBus(this);

    public IMachine Machine { get; }
}
