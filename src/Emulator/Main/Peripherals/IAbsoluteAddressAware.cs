//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2011-2015 Realtime Embedded
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals
{
    // The system bus records the address of an access for CurrentAccessAddress
    // only for peripherals that implement this interface, to avoid the overhead of recording it on every access.
    public interface IAbsoluteAddressAware : IBusPeripheral
    {
    }

    public static class AbsoluteAddressAwareExtensions
    {
        extension(IAbsoluteAddressAware peripheral)
        {
            /// <summary>
            /// The bus address of the access that the calling thread currently makes to this peripheral.
            /// </summary>
            /// <exception cref="Exceptions.RecoverableException">
            /// The peripheral is not accessed through the bus, for example because its access method is called from the Monitor.
            /// </exception>
            public ulong CurrentAccessAddress => SystemBus.GetCurrentAccessAddress(peripheral);
        }
    }
}