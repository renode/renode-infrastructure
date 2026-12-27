//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Memory;
using Antmicro.Renode.Peripherals.SPI;

using NUnit.Framework;

namespace Antmicro.Renode.PeripheralsTests
{
    [TestFixture]
    public class GenericSpiFlashTest
    {
        [SetUp]
        public void SetUp()
        {
            machine = new Machine();
            memory = new MappedMemory(machine, MemorySize);
            changes = new List<(long, long)>();
        }

        [Test]
        public void ShouldReportProgramWhenItsTransferEnds()
        {
            var flash = CreateFlash();
            Send(flash, WriteEnable);
            Transmit(flash, PageProgram, 0x01, 0x23, 0x40, 0x11, 0x22, 0x33);
            Assert.IsEmpty(changes);

            flash.FinishTransmission();
            CollectionAssert.AreEqual(new[] { (0x12340L, 3L) }, changes);
            Assert.AreEqual(0x22, memory.ReadByte(0x12341));
        }

        [Test]
        public void ShouldReportErasedRangesAsTheEraseRuns()
        {
            var flash = CreateFlash();
            Send(flash, WriteEnable);
            Transmit(flash, SubsectorErase4K, 0x01, 0x23, 0x45);
            CollectionAssert.AreEqual(new[] { (0x12000L, 0x1000L) }, changes);
            flash.FinishTransmission();

            Send(flash, WriteEnable);
            Send(flash, SubsectorErase32K, 0x01, 0x23, 0x45);
            Send(flash, WriteEnable);
            Send(flash, SectorErase, 0x01, 0x23, 0x45);
            Send(flash, WriteEnable);
            Send(flash, ChipErase);
            CollectionAssert.AreEqual(new[] { (0x12000L, 0x1000L), (0x10000L, 0x8000L), (0x10000L, 0x10000L), (0L, MemorySize) }, changes);
        }

        [Test]
        public void ShouldNotReportProgramOrEraseWithoutWriteEnable()
        {
            var flash = CreateFlash();
            Send(flash, PageProgram, 0x01, 0x23, 0x40, 0x11);
            Send(flash, SubsectorErase4K, 0x01, 0x23, 0x45);
            Assert.IsEmpty(changes);
        }

        [Test]
        public void ShouldReportProgramOfSubclassAndOnlyUnlockedPartsOfErase()
        {
            var flash = new Macronix_MX25R(memory);
            flash.MemoryChanged += (offset, length) => changes.Add((offset, length));
            // BP = 1 locks the topmost 64 KB sector
            Send(flash, WriteEnable);
            Send(flash, WriteStatusRegister, 0x04);
            Send(flash, WriteEnable);
            Send(flash, SectorErase, 0x0F, 0x00, 0x00);
            Assert.IsEmpty(changes);

            Send(flash, WriteEnable);
            Send(flash, SubsectorErase4K, 0x0E, 0x00, 0x00);
            Send(flash, WriteEnable);
            Send(flash, PageProgram, 0x0E, 0x00, 0x10, 0x0F, 0xF0);
            CollectionAssert.AreEqual(new[] { (0xE0000L, 0x1000L), (0xE0010L, 2L) }, changes);
        }

        private static void Transmit(GenericSpiFlash flash, params byte[] bytes)
        {
            foreach(var b in bytes)
            {
                flash.Transmit(b);
            }
        }

        private static void Send(GenericSpiFlash flash, params byte[] bytes)
        {
            Transmit(flash, bytes);
            flash.FinishTransmission();
        }

        private GenericSpiFlash CreateFlash()
        {
            var flash = new GenericSpiFlash(memory, manufacturerId: 0x20, memoryType: 0x40);
            flash.MemoryChanged += (offset, length) => changes.Add((offset, length));
            return flash;
        }

        private Machine machine;
        private MappedMemory memory;
        private List<(long, long)> changes;

        private const long MemorySize = 0x100000;
        private const byte WriteStatusRegister = 0x01;
        private const byte PageProgram = 0x02;
        private const byte WriteEnable = 0x06;
        private const byte SubsectorErase4K = 0x20;
        private const byte SubsectorErase32K = 0x52;
        private const byte ChipErase = 0xC7;
        private const byte SectorErase = 0xD8;
    }
}
