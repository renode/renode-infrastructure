//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Memory;
using Antmicro.Renode.Peripherals.MTD;

using NUnit.Framework;

namespace Antmicro.Renode.PeripheralsTests
{
    [TestFixture]
    public class STM32F4_FlashControllerTests
    {
        [SetUp]
        public void CreatePeripherals()
        {
            machine = new Machine();
            flash = new MappedMemory(machine, FlashSize);
            controller = new STM32F4_FlashController(machine, flash);
            // Programmed flash: every byte is 0x00, an erased one reads 0xFF
            flash.WriteBytes(0, new byte[FlashSize]);
            controller.WriteDoubleWord(Key, 0x45670123);
            controller.WriteDoubleWord(Key, 0xCDEF89AB);
        }

        [TearDown]
        public void DisposeMemory()
        {
            flash.Dispose();
        }

        // Sector layout of a 1 MB STM32F4 (RM0090, "Flash module organization")
        [TestCase(0u, 0x00000, 0x4000)]
        [TestCase(1u, 0x04000, 0x4000)]
        [TestCase(2u, 0x08000, 0x4000)]
        [TestCase(3u, 0x0C000, 0x4000)]
        [TestCase(4u, 0x10000, 0x10000)]
        [TestCase(5u, 0x20000, 0x20000)]
        [TestCase(6u, 0x40000, 0x20000)]
        [TestCase(11u, 0xE0000, 0x20000)]
        public void ShouldEraseExactlyOneSector(uint sector, int offset, int size)
        {
            controller.WriteDoubleWord(Control, StartErase | SectorErase | (sector << 3));

            var content = flash.ReadBytes(0, FlashSize);
            for(var i = 0; i < FlashSize; i++)
            {
                var expected = (i >= offset && i < offset + size) ? 0xFF : 0x00;
                if(content[i] != expected)
                {
                    Assert.Fail($"Byte at 0x{i:X} is 0x{content[i]:X2}, expected 0x{expected:X2}");
                }
            }
        }

        [Test]
        public void ShouldEraseWholeFlashOnMassErase()
        {
            controller.WriteDoubleWord(Control, StartErase | MassErase);

            Assert.AreEqual(-1, Array.FindIndex(flash.ReadBytes(0, FlashSize), x => x != 0xFF), "Offset of the first byte that was not erased");
        }

        private Machine machine;
        private MappedMemory flash;
        private STM32F4_FlashController controller;

        private const int FlashSize = 0x100000;
        private const long Key = 0x04;
        private const long Control = 0x10;
        private const uint SectorErase = 1u << 1;
        private const uint MassErase = 1u << 2;
        private const uint StartErase = 1u << 16;
    }
}
