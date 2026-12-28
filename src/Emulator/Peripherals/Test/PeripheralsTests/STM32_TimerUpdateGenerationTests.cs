//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

using NUnit.Framework;

namespace Antmicro.Renode.PeripheralsTests
{
    [TestFixture]
    public class STM32_TimerUpdateGenerationTests
    {
        [SetUp]
        public void CreatePeripheral()
        {
            machine = new Machine();
            // One count per microsecond
            timer = new STM32_Timer(machine, 1000000, 0xFFFF);
        }

        [Test]
        public void ShouldLoadPreloadedAutoReloadOnUpdateGeneration()
        {
            timer.WriteDoubleWord(Control1, AutoReloadPreloadEnable);
            timer.WriteDoubleWord(AutoReload, 100);
            timer.WriteDoubleWord(EventGeneration, UpdateGeneration);
            timer.WriteDoubleWord(Status, 0);
            timer.WriteDoubleWord(Control1, AutoReloadPreloadEnable | CounterEnable);

            AdvanceByMicroseconds(90);
            Assert.AreEqual(0, timer.ReadDoubleWord(Status) & UpdateInterruptFlag);
            AdvanceByMicroseconds(20);
            Assert.AreEqual(UpdateInterruptFlag, timer.ReadDoubleWord(Status) & UpdateInterruptFlag);
        }

        [Test]
        public void ShouldNotLoadPreloadedAutoReloadWithoutUpdateEvent()
        {
            timer.WriteDoubleWord(Control1, AutoReloadPreloadEnable | UpdateDisable);
            timer.WriteDoubleWord(AutoReload, 100);
            // UDIS is set, so UG generates no update event
            timer.WriteDoubleWord(EventGeneration, UpdateGeneration);
            timer.WriteDoubleWord(Control1, AutoReloadPreloadEnable | CounterEnable);

            AdvanceByMicroseconds(200);
            Assert.AreEqual(0, timer.ReadDoubleWord(Status) & UpdateInterruptFlag);
        }

        [Test]
        public void ShouldAcceptUpdateGenerationWithZeroAutoReload()
        {
            timer.WriteDoubleWord(Control1, AutoReloadPreloadEnable | CounterEnable);
            timer.WriteDoubleWord(AutoReload, 0);
            timer.WriteDoubleWord(EventGeneration, UpdateGeneration);

            AdvanceByMicroseconds(100);
            Assert.AreEqual(0, timer.ReadDoubleWord(Counter));
        }

        private void AdvanceByMicroseconds(ulong microseconds)
        {
            ((BaseClockSource)machine.ClockSource).Advance(TimeInterval.FromMicroseconds(microseconds), true);
        }

        private Machine machine;
        private STM32_Timer timer;

        private const long Control1 = 0x00;
        private const long Status = 0x10;
        private const long EventGeneration = 0x14;
        private const long Counter = 0x24;
        private const long AutoReload = 0x2C;

        private const uint CounterEnable = 1u << 0;
        private const uint UpdateDisable = 1u << 1;
        private const uint AutoReloadPreloadEnable = 1u << 7;
        private const uint UpdateGeneration = 1u << 0;
        private const uint UpdateInterruptFlag = 1u << 0;
    }
}
