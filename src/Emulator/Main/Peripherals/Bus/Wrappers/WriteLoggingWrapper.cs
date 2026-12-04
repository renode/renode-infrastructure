//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2011-2015 Realtime Embedded
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;

namespace Antmicro.Renode.Peripherals.Bus.Wrappers
{
    public sealed class WriteLoggingWrapper<T> : WriteHookWrapper<T>
    {
        public WriteLoggingWrapper(PeripheralAccessMethods pam, Action<long, T> originalMethod) : base(pam, originalMethod, null, null)
        {
            if(Peripheral is IHasMappedRegisters customMapperPeripheral)
            {
                // The peripheral might expose a proper mapper by itself
                mapper = customMapperPeripheral.GetRegisterMapperForRegion(pam.Tag);
            }
            if(mapper is null)
            {
                // Otherwise, construct the dynamic mapper
                mapper = new RegisterMapper(Peripheral.GetType(), pam.Tag);
            }
            machine = Peripheral.GetMachine();
        }

        public override void Write(long offset, T value)
        {
            Peripheral.Log(LogLevel.Info, machine.GetSystemBus(Peripheral).DecorateWithCPUNameAndPC($"Write{Name} to 0x{offset:X} ({mapper.ToString(offset)}), value 0x{value:X}"));
            OriginalMethod(offset, value);
        }

        private readonly IMachine machine;
        private readonly RegisterMapper mapper;
    }
}
