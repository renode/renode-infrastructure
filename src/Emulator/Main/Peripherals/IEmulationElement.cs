//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2011-2015 Realtime Embedded
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals;

namespace Antmicro.Renode
{
    public interface IEmulationElement
    {
    }

    public static class EmulationElementExtensions
    {
        public static string GetName(this IEmulationElement element)
        {
            var emulation = EmulationManager.Instance.CurrentEmulation;
            if(element is IPeripheral peripheral && peripheral.TryGetMachine(out var machine)
                && machine.TryGetLocalName(peripheral, out var localName) && emulation.TryGetMachineName(machine, out var machineName))
            {
                return $"{machineName}.{localName}";
            }
            return emulation.TryGetEmulationElementName(element, out var name) ? name : element.GetType().Name;
        }
    }
}
