//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 LP_PERI block: clock and reset enables of the LP peripherals, and the hardware random number generator.
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/lpperi_reg.h
//     CLK_EN 0x00, RESET_EN 0x04, RNG_DATA 0x08, CPU 0x0C, BUS_TIMEOUT 0x10..0x18, MEM_CTRL 0x1C,
//     INTERRUPT_SOURCE 0x20, DATE 0x3FC
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/wdev_reg.h: WDEV_RND_REG = LPPERI_RNG_DATA_REG
//     (read by esp_random, esp_fill_random, bootloader_random)
//
// RNG_DATA returns a new 32-bit value on every read. The values come from the emulation pseudo-random generator,
// so a run is reproducible with the same seed (emulation SetSeed). The entropy sources of the chip (RF noise,
// SAR ADC, RC_FAST clock) are not modeled. Other registers are stored without effect.
//
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public class ESP32C6_LpPeri : IDoubleWordPeripheral, IKnownSize
    {
        public ESP32C6_LpPeri()
        {
            Reset();
        }

        public uint ReadDoubleWord(long offset)
        {
            switch(offset)
            {
            case RngData:
                RandomReads++;
                var random = EmulationManager.Instance.CurrentEmulation.RandomGenerator;
                return (uint)random.Next(0x10000) << 16 | (uint)random.Next(0x10000);
            case Date:
                return 0x2210250;
            default:
                return registers.TryGetValue(offset, out var v) ? v : 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            registers[offset] = value;
        }

        public void Reset()
        {
            registers.Clear();
        }

        public long Size => 0x400;

        /// <summary>Number of RNG_DATA reads since the start.</summary>
        public ulong RandomReads { get; private set; }

        private readonly Dictionary<long, uint> registers = new Dictionary<long, uint>();

        private const long RngData = 0x08;

        private const long Date = 0x3FC;
    }
}
