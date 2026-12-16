//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.Analog;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Sensor;

using NUnit.Framework;

namespace Antmicro.Renode.PeripheralsTests
{
    [TestFixture]
    public class STM32H7_ADCTests
    {
        [Test]
        public void ShouldConvertChannel19()
        {
            using var machine = new Machine();
            var adc = new STM32H7_ADC(machine, referenceVoltage: 3.3, externalEventFrequency: 1000);
            machine.SystemBus.Register(adc, new BusPointRegistration(0x58026000));
            machine.SetLocalName(adc, "adc3");

            adc.WriteDoubleWord(ChannelPreselection, 1u << 19);
            Assert.AreEqual(1u << 19, adc.ReadDoubleWord(ChannelPreselection));

            adc.SetVoltage(1_650_000, 19); // Half the reference voltage, in microvolts
            adc.WriteDoubleWord(Control, 0x1); // ADEN
            adc.WriteDoubleWord(RegularSequence1, 19u << 6); // SQ1
            adc.WriteDoubleWord(Control, 0x5); // ADEN | ADSTART

            Assert.That(adc.ReadDoubleWord(InterruptAndStatus) & EndOfConversion, Is.Not.Zero);
            Assert.AreEqual(0x8000, adc.ReadDoubleWord(Data));
        }

        private const uint EndOfConversion = 1u << 2;
        private const long InterruptAndStatus = 0x00;
        private const long Control = 0x08;
        private const long ChannelPreselection = 0x1C;
        private const long RegularSequence1 = 0x30;
        private const long Data = 0x40;
    }
}
