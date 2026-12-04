//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2011-2015 Realtime Embedded
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Exceptions;

using Endianess = ELFSharp.ELF.Endianess;

#nullable enable

namespace Antmicro.Renode.Peripherals
{
    public interface IPeripheral : IEmulationElement, IAnalyzable
    {
        void Reset();
    }

    public static class IPeripheralExtensions
    {
        public static bool HasGPIO(this IPeripheral peripheral)
        {
            return peripheral is INumberedGPIOOutput || GetNamedGPIOMembers(peripheral.GetType()).Any();
        }

        /// <summary>
        /// Enumerates the numbered and named GPIO outputs of a peripheral.
        /// </summary>
        /// <remarks>
        /// Named GPIO collections are reported as <c>PropertyName[index]</c>, where the index is the position in the collection.
        /// Null entries are skipped, but do not shift the index of the following entries.
        /// </remarks>
        /// <returns>Collection of tuples: local GPIO name mapped on endpoint to which it is connected. In case of INumberedGPIOOutput name is local number</returns>
        /// <param name="peripheral">Peripheral.</param>
        public static IEnumerable<Tuple<string, IGPIO>> GetGPIOs(this IPeripheral peripheral)
        {
            if(peripheral is INumberedGPIOOutput numbered)
            {
                foreach(var connection in numbered.Connections.Where(x => x.Value != null))
                {
                    yield return Tuple.Create(connection.Key.ToString(), connection.Value);
                }
            }

            foreach(var member in GetNamedGPIOMembers(peripheral.GetType()))
            {
                var value = member is PropertyInfo property ? property.GetValue(peripheral) : ((FieldInfo)member).GetValue(peripheral);
                if(value is GPIO gpio)
                {
                    yield return Tuple.Create(member.Name, (IGPIO)gpio);
                }
                else if(value is IEnumerable<GPIO?> gpios)
                {
                    var index = 0;
                    foreach(var line in gpios)
                    {
                        if(line != null)
                        {
                            yield return Tuple.Create($"{member.Name}[{index}]", (IGPIO)line);
                        }
                        index++;
                    }
                }
            }
        }

        public static bool TryGetMachine(this IPeripheral @this, [NotNullWhen(true)] out IMachine? machine)
        {
            if(EmulationManager.Instance.CurrentEmulation.TryGetMachineForPeripheral(@this, out machine))
            {
                return true;
            }

            // let's try a fallback:
            // check if the provided object is not a container of peripherals -
            // in such case if and only if all peripherals belong to the same machine we can return it
            var simpleContainer = @this as ISimpleContainer;
            if(simpleContainer != null)
            {
                try
                {
                    var allMachines = simpleContainer.ChildCollection.Select(x => x.Value.GetMachine()).Distinct().ToArray();
                    if(allMachines.Length == 1)
                    {
                        machine = allMachines[0];
                        return true;
                    }
                }
                catch(Exception)
                {
                    // the try/catch here is to obtain a more readable stack trace;
                    // do nothing, we'll throw in a second anyway
                }
            }
            return false;
        }

        public static IMachine GetMachine(this IPeripheral @this)
        {
            if(@this.TryGetMachine(out var machine))
            {
                return machine;
            }
            throw new ArgumentException($"Couldn't find machine for a given peripheral of type {@this.GetType().FullName}.");
        }

        public static Endianess GetEndianness(this IPeripheral @this, Endianess? defaultEndianness = null)
        {
            if(@this is IEndiannessAware endiannessAwarePeripheral)
            {
                return endiannessAwarePeripheral.Endianness;
            }
            if(defaultEndianness != null)
            {
                return defaultEndianness.Value;
            }

            return @this.GetMachine().TryGetBusController(@this, out var controller)
                ? controller.Endianess
                : throw new RecoverableException($"Establishing endianness isn't possible for '{@this}'");
        }

        public static bool IsHostEndian(this IPeripheral @this)
        {
            return (@this.GetEndianness() == Endianess.LittleEndian) == BitConverter.IsLittleEndian;
        }

        public static string GetName(this IPeripheral @this)
        {
            var machine = @this.GetMachine();
            var machineName = EmulationManager.Instance.CurrentEmulation[machine];
            return $"{machineName}.{machine.GetLocalName(@this)}";
        }

        private static IEnumerable<MemberInfo> GetNamedGPIOMembers(Type type)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
            static bool IsGPIO(Type memberType) => memberType == typeof(GPIO) || typeof(IEnumerable<GPIO>).IsAssignableFrom(memberType);

            var properties = type.GetProperties(flags).Where(p => p.GetMethod?.IsPublic == true && p.GetIndexParameters().Length == 0 && IsGPIO(p.PropertyType));
            var fields = type.GetFields(flags).Where(f => IsGPIO(f.FieldType));
            return properties.Cast<MemberInfo>().Concat(fields);
        }
    }
}
