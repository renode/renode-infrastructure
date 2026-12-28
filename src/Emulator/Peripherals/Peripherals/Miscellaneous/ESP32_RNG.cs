//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // The random number generator of the ESP32 (the TRM's "Random Number Generator" chapter): the single register
    // RNG_DATA, which gives a new number on every read. The numbers come from the emulation's seeded generator, so a
    // run with the same seed repeats.
    [AllowedTranslations(AllowedTranslation.ByteToDoubleWord | AllowedTranslation.WordToDoubleWord)]
    public class ESP32_RNG : BasicDoubleWordPeripheral, IKnownSize
    {
        public ESP32_RNG(IMachine machine) : base(machine)
        {
            DefineRegisters();
        }

        public long Size => 0x4;

        private void DefineRegisters()
        {
            Registers.Data.Define(this)
                .WithValueField(0, 32, FieldMode.Read, valueProviderCallback: _ => (uint)random.NextUlong(), name: "RNG_DATA");
        }

        private readonly PseudorandomNumberGenerator random = EmulationManager.Instance.CurrentEmulation.RandomGenerator;

        private enum Registers : long
        {
            Data = 0x0, // WDEV_RND_REG, the TRM's RNG_DATA_REG
        }
    }
}
