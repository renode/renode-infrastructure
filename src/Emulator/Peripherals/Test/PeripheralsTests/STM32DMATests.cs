//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.DMA;
using Antmicro.Renode.Peripherals.Memory;

using NUnit.Framework;

namespace Antmicro.Renode.PeripheralsTests
{
    [TestFixture]
    public class STM32DMATests
    {
        [SetUp]
        public void CreatePeripherals()
        {
            machine = new Machine();
            memory = new MappedMemory(machine, 0x1000);
            machine.SystemBus.Register(memory, new BusRangeRegistration(MemoryBase, 0x1000));
            dma = new STM32DMA(machine);
            machine.SystemBus.Register(dma, new BusRangeRegistration(0x40026000, 0x400));

            dma.WriteDoubleWord(PeripheralAddress, DataRegister);
            dma.WriteDoubleWord(Memory0Address, Buffer);
            dma.WriteDoubleWord(NumberOfData, BufferSize);
        }

        [TearDown]
        public void DisposeMemory()
        {
            memory.Dispose();
        }

        [Test]
        public void ShouldWrapAroundInCircularMode()
        {
            dma.WriteDoubleWord(Configuration, Enable | MemoryIncrement | Circular);

            Receive(1, 2, 3, 4);
            Assert.AreEqual(BufferSize, dma.ReadDoubleWord(NumberOfData));
            Assert.AreEqual(TransferComplete, dma.ReadDoubleWord(LowInterruptStatus) & TransferComplete);
            Assert.AreEqual(Enable, dma.ReadDoubleWord(Configuration) & Enable);

            Receive(5);
            Assert.AreEqual(BufferSize - 1, dma.ReadDoubleWord(NumberOfData));
            Assert.AreEqual(new byte[] { 5, 2, 3, 4 }, ReadBuffer());

            Receive(6, 7, 8, 9);
            Assert.AreEqual(BufferSize - 1, dma.ReadDoubleWord(NumberOfData));
            Assert.AreEqual(new byte[] { 9, 6, 7, 8 }, ReadBuffer());
        }

        [Test]
        public void ShouldReloadTheProgrammedCountAfterAConfigurationWrite()
        {
            dma.WriteDoubleWord(Configuration, Enable | MemoryIncrement | Circular);
            Receive(1, 2);

            // Changing an interrupt enable mid-transfer must not change the reload value
            dma.WriteDoubleWord(Configuration, Enable | MemoryIncrement | Circular | TransferCompleteInterruptEnable);
            Receive(3, 4);

            Assert.AreEqual(BufferSize, dma.ReadDoubleWord(NumberOfData));
        }

        [Test]
        public void ShouldStopAfterOneBufferInNormalMode()
        {
            dma.WriteDoubleWord(Configuration, Enable | MemoryIncrement);

            Receive(1, 2, 3, 4, 5);

            Assert.AreEqual(0, dma.ReadDoubleWord(NumberOfData));
            Assert.AreEqual(new byte[] { 1, 2, 3, 4 }, ReadBuffer());
        }

        private void Receive(params byte[] data)
        {
            foreach(var value in data)
            {
                machine.SystemBus.WriteByte(DataRegister, value);
                dma.OnGPIO(0, true);
                dma.OnGPIO(0, false);
            }
        }

        private byte[] ReadBuffer()
        {
            return memory.ReadBytes(Buffer - MemoryBase, (int)BufferSize);
        }

        private Machine machine;
        private MappedMemory memory;
        private STM32DMA dma;

        private const uint MemoryBase = 0x20000000;
        // Memory stands in for the peripheral's data register
        private const uint DataRegister = MemoryBase + 0x800;
        private const uint Buffer = MemoryBase;
        private const uint BufferSize = 4;

        private const long LowInterruptStatus = 0x00;
        private const long Configuration = 0x10;
        private const long NumberOfData = 0x14;
        private const long PeripheralAddress = 0x18;
        private const long Memory0Address = 0x1C;

        private const uint Enable = 1u << 0;
        private const uint TransferCompleteInterruptEnable = 1u << 4;
        private const uint Circular = 1u << 8;
        private const uint MemoryIncrement = 1u << 10;
        private const uint TransferComplete = 1u << 5;
    }
}
