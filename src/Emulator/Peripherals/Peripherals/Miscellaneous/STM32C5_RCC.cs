//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using System.Diagnostics;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;

namespace Antmicro.Renode.Peripherals.Miscellaneous;

#nullable enable

public class STM32C5_RCC : BasicDoubleWordPeripheral, IKnownSize
{
    public STM32C5_RCC(IMachine machine, Variant variant) : base(machine)
    {
        this.variant = variant;
        DefineRegisters();
    }

    public Variant GetVariant()
    {
        return variant;
    }

    public long Size => 0x200;

    private void DefineRegisters()
    {
        // Most fields/flags are implemented as read-write value, so that the guest software
        // can read back the configuration.

        Registers.ClockControl1.Define(this, ClockControl1ResetValue)
            .WithFlag(0, out var hsisClockEnable, name: "HSISON")
            .WithFlag(1, out var hsiDiv3ClockEnable, name: "HSIDIV3ON")
            .WithFlag(2, out var hsikClockEnable, name: "HSIKON")
            .WithFlag(3, name: "HSIKERON")
            .WithFlag(4, FieldMode.Read, valueProviderCallback: _ => hsisClockEnable.Value, name: "HSISRDY")
            .WithFlag(5, FieldMode.Read, valueProviderCallback: _ => hsiDiv3ClockEnable.Value, name: "HSIDIV3RDY")
            .WithFlag(6, FieldMode.Read, valueProviderCallback: _ => hsikClockEnable.Value, name: "HSIKRDY")
            .WithReservedBits(7, 1)
            .WithFlag(8, out var psisClockEnable, name: "PSISON")
            .WithFlag(9, out var psiDiv3ClockEnable, name: "PSIDIV3ON")
            .WithFlag(10, out var psikClockEnable, name: "PSIKON")
            .WithFlag(11, name: "PSIKERON")
            .WithFlag(12, FieldMode.Read, valueProviderCallback: _ => psisClockEnable.Value, name: "PSISRDY")
            .WithFlag(13, FieldMode.Read, valueProviderCallback: _ => psiDiv3ClockEnable.Value, name: "PSIDIV3RDY")
            .WithFlag(14, FieldMode.Read, valueProviderCallback: _ => psikClockEnable.Value, name: "PSIKRDY")
            .WithReservedBits(15, 1)
            .WithFlag(16, out var hseClockEnable, name: "HSEON")
            .WithFlag(17, FieldMode.Read, valueProviderCallback: _ => hseClockEnable.Value, name: "HSERDY")
            .WithFlag(18, name: "HSEBYP")
            .WithFlag(19, FieldMode.Read | FieldMode.Set, name: "HSECSSON")
            .WithFlag(20, name: "HSEEXT")
            .WithReservedBits(21, 11)
        ;

        Registers.ClockControl2.Define(this)
            .WithValueField(0, 4, name: "HSIKDIV")
            .WithReservedBits(4, 4)
            .WithValueField(8, 4, name: "PSIKDIV")
            .WithReservedBits(12, 4)
            .WithValueField(16, 2, name: "PSIREFSRC")
            .WithReservedBits(18, 2)
            .WithValueField(20, 3, name: "PSIREF")
            .WithReservedBits(23, 5)
            .WithValueField(28, 2, name: "PSIFREQ")
            .WithReservedBits(30, 2)
        ;

        Registers.ClockConfiguration1.Define(this)
            .WithValueField(0, 2, out var systemClockSwitch, name: "SW")
            .WithReservedBits(2, 1)
            .WithValueField(3, 2, FieldMode.Read, valueProviderCallback: _ => systemClockSwitch.Value, name: "SWS")
            .WithReservedBits(5, 1)
            .WithFlag(6, name: "STOPWUCK")
            .WithValueField(7, 9, name: "RTCPRE")
            .WithReservedBits(16, 2)
            .WithValueField(18, 4, name: "MCO1PRE")
            .WithValueField(22, 3, name: "MCO1SEL")
            .WithValueField(25, 4, name: "MCO2PRE")
            .WithValueField(29, 3, name: "MCO2SEL")
        ;

        Registers.ClockConfiguration2.Define(this)
            .WithValueField(0, 4, name: "HPRE")
            .WithValueField(4, 3, name: "PPRE1")
            .WithReservedBits(7, 1)
            .WithValueField(8, 3, name: "PPRE2")
            .WithReservedBits(11, 1)
            .WithValueField(12, 3, name: "PPRE3")
            .WithReservedBits(15, 1)
            .WithFlag(16, name: "AHB1DIS")
            .WithFlag(17, name: "AHB2DIS")
            .WithReservedBits(18, 1)
            .WithFlag(19, name: "AHB4DIS")
            .WithFlag(20, name: "APB1DIS")
            .WithFlag(21, name: "APB2DIS")
            .WithFlag(22, name: "APB3DIS")
            .WithReservedBits(23, 9)
        ;

        Registers.ClockSourceInterruptEnable.Define(this)
            .WithFlag(0, name: "LSIRDYIE")
            .WithFlag(1, name: "LSERDYIE")
            .WithFlag(2, name: "HSISRDYIE")
            .WithFlag(3, name: "HSIDIV3RDYIE")
            .WithFlag(4, name: "HSIKRDYIE")
            .WithFlag(5, name: "PSISRDYIE")
            .WithFlag(6, name: "PSIDIV3RDYIE")
            .WithFlag(7, name: "PSIKRDYIE")
            .WithFlag(8, name: "HSERDYIE")
            .WithReservedBits(9, 23)
        ;

        Registers.ClockSourceInterruptFlag.Define(this)
            .WithTaggedFlag("LSIRDYF", 0)
            .WithTaggedFlag("LSERDYF", 1)
            .WithTaggedFlag("HSISRDYF", 2)
            .WithTaggedFlag("HSIDIV3RDYF", 3)
            .WithTaggedFlag("HSIKRDYF", 4)
            .WithTaggedFlag("PSISRDYF", 5)
            .WithTaggedFlag("PSIDIV3RDYF", 6)
            .WithTaggedFlag("PSIKRDYF", 7)
            .WithTaggedFlag("HSERDYF", 8)
            .WithReservedBits(9, 1)
            .WithTaggedFlag("HSECSSF", 10)
            .WithTaggedFlag("LSECSSF", 11)
            .WithReservedBits(12, 20)
        ;

        Registers.ClockSourceInterruptClear.Define(this)
            .WithTaggedFlag("LSIRDYF", 0)
            .WithTaggedFlag("LSERDYF", 1)
            .WithTaggedFlag("HSISRDYF", 2)
            .WithTaggedFlag("HSIDIV3RDYF", 3)
            .WithTaggedFlag("HSIKRDYF", 4)
            .WithTaggedFlag("PSISRDYF", 5)
            .WithTaggedFlag("PSIDIV3RDYF", 6)
            .WithTaggedFlag("PSIKRDYF", 7)
            .WithTaggedFlag("HSERDYF", 8)
            .WithReservedBits(9, 1)
            .WithTaggedFlag("HSECSSF", 10)
            .WithTaggedFlag("LSECSSF", 11)
            .WithReservedBits(12, 20)
        ;

        Registers.Ahb1Reset.Define(this)
            .WithFlag(0, name: "LPDMA1RST")
            .WithFlag(1, name: "LPDMA2RST")
            .WithReservedBits(2, 10)
            .WithFlag(12, name: "CRCRST")
            .WithReservedBits(13, 1)
            .WithFlag(14, name: "CORDICRST")
            .WithReservedBits(15, 2)
            .WithFlag(17, name: "RAMCFGRST")
            .WithReservedBits(18, 1)
            .WithFlag(19, name: "ETH1RST")
            .WithReservedBits(20, 12)
        ;

        Registers.Ahb2Reset.Define(this)
            .WithFlag(0, name: "GPIOARST")
            .WithFlag(1, name: "GPIOBRST")
            .WithFlag(2, name: "GPIOCRST")
            .WithFlag(3, name: "GPIODRST")
            .WithFlag(4, name: "GPIOERST")
            .WithFlag(5, name: "GPIOFRST")
            .WithFlag(6, name: "GPIOGRST")
            .WithFlag(7, name: "GPIOHRST")
            .WithReservedBits(8, 2)
            .WithFlag(10, name: "ADC12RST")
            .WithFlag(11, name: "DAC1RST")
            .WithReservedBits(12, 4)
            .WithFlag(16, name: "AESRST")
            .WithFlag(17, name: "HASHRST")
            .WithFlag(18, name: "RNGRST")
            .WithFlag(19, name: "PKARST")
            .WithFlag(20, name: "SAESRST")
            .WithFlag(21, name: "CCBRST")
            .WithReservedBits(22, 2)
            .WithFlag(24, name: "ADC3RST")
            .WithReservedBits(25, 7)
        ;

        Registers.Ahb4Reset.Define(this)
            .WithReservedBits(0, 20)
            .WithFlag(20, name: "XSPI1RST")
            .WithReservedBits(21, 11)
        ;

        Registers.Apb1PeripheralLowReset.Define(this)
            .WithFlag(0, name: "TIM2RST")
            .WithFlag(1, name: "TIM3RST")
            .WithFlag(2, name: "TIM4RST")
            .WithFlag(3, name: "TIM5RST")
            .WithFlag(4, name: "TIM6RST")
            .WithFlag(5, name: "TIM7RST")
            .WithFlag(6, name: "TIM12RST")
            .WithReservedBits(7, 6)
            .WithFlag(13, name: "OPAMP1RST")
            .WithFlag(14, name: "SPI2RST")
            .WithFlag(15, name: "SPI3RST")
            .WithReservedBits(16, 1)
            .WithFlag(17, name: "USART2RST")
            .WithFlag(18, name: "USART3RST")
            .WithFlag(19, name: "UART4RST")
            .WithFlag(20, name: "UART5RST")
            .WithFlag(21, name: "I2C1RST")
            .WithFlag(22, name: "I2C2RST")
            .WithFlag(23, name: "I3C1RST")
            .WithFlag(24, name: "CRSRST")
            .WithFlag(25, name: "USART6RST")
            .WithReservedBits(26, 4)
            .WithFlag(30, name: "UART7RST")
            .WithReservedBits(31, 1)
        ;

        Registers.Apb1PeripheralHighReset.Define(this)
            .WithReservedBits(0, 3)
            .WithFlag(3, name: "COMPRST")
            .WithReservedBits(4, 5)
            .WithFlag(9, name: "FDCANRST")
            .WithReservedBits(10, 22)
        ;

        Registers.Apb2PeripheralReset.Define(this)
            .WithReservedBits(0, 11)
            .WithFlag(11, name: "TIM1RST")
            .WithFlag(12, name: "SPI1RST")
            .WithFlag(13, name: "TIM8RST")
            .WithFlag(14, name: "USART1RST")
            .WithReservedBits(15, 1)
            .WithFlag(16, name: "TIM15RST")
            .WithFlag(17, name: "TIM16RST")
            .WithFlag(18, name: "TIM17RST")
            .WithReservedBits(19, 5)
            .WithFlag(24, name: "USBRST")
            .WithReservedBits(25, 7)
        ;

        Registers.Apb3PeripheralReset.Define(this)
            .WithReservedBits(0, 1)
            .WithFlag(1, name: "SBSRST")
            .WithReservedBits(2, 4)
            .WithFlag(6, name: "LPUART1RST")
            .WithReservedBits(7, 4)
            .WithFlag(11, name: "LPTIM1RST")
            .WithReservedBits(12, 20)
        ;

        Registers.Ahb1PeripheralClock.Define(this)
            .WithFlag(0, name: "LPDMA1EN")
            .WithFlag(1, name: "LPDMA2EN")
            .WithReservedBits(2, 6)
            .WithFlag(8, name: "FLASHEN")
            .WithReservedBits(9, 3)
            .WithFlag(12, name: "CRCEN")
            .WithReservedBits(13, 1)
            .WithFlag(14, name: "CORDICEN")
            .WithReservedBits(15, 2)
            .WithFlag(17, name: "RAMCFGEN")
            .WithFlag(18, name: "ETH1CKEN")
            .WithFlag(19, name: "ETH1EN")
            .WithFlag(20, name: "ETH1TXEN")
            .WithFlag(21, name: "ETH1RXEN")
            .WithReservedBits(22, 8)
            .WithFlag(30, name: "SRAM2EN")
            .WithFlag(31, name: "SRAM1EN")
        ;

        Registers.Ahb2PeripheralClock.Define(this)
            .WithFlag(0, name: "GPIOAEN")
            .WithFlag(1, name: "GPIOBEN")
            .WithFlag(2, name: "GPIOCEN")
            .WithFlag(3, name: "GPIODEN")
            .WithFlag(4, name: "GPIOEEN")
            .WithFlag(5, name: "GPIOFEN")
            .WithFlag(6, name: "GPIOGEN")
            .WithFlag(7, name: "GPIOHEN")
            .WithReservedBits(8, 2)
            .WithFlag(10, name: "ADC12EN")
            .WithFlag(11, name: "DAC1EN")
            .WithReservedBits(12, 4)
            .WithFlag(16, name: "AESEN")
            .WithFlag(17, name: "HASHEN")
            .WithFlag(18, name: "RNGEN")
            .WithFlag(19, name: "PKAEN")
            .WithFlag(20, name: "SAESEN")
            .WithFlag(21, name: "CCBEN")
            .WithReservedBits(22, 2)
            .WithFlag(24, name: "ADC3EN")
            .WithReservedBits(25, 7)
        ;

        Registers.Ahb4PeripheralClock.Define(this)
            .WithReservedBits(0, 20)
            .WithFlag(20, name: "XSPI1EN")
            .WithReservedBits(21, 11)
        ;

        Registers.Apb1PeripheralLowClock.Define(this)
            .WithFlag(0, name: "TIM2EN")
            .WithFlag(1, name: "TIM3EN")
            .WithFlag(2, name: "TIM4EN")
            .WithFlag(3, name: "TIM5EN")
            .WithFlag(4, name: "TIM6EN")
            .WithFlag(5, name: "TIM7EN")
            .WithFlag(6, name: "TIM12EN")
            .WithReservedBits(7, 4)
            .WithFlag(11, name: "WWDGEN")
            .WithReservedBits(12, 1)
            .WithFlag(13, name: "OPAMP1EN")
            .WithFlag(14, name: "SPI2EN")
            .WithFlag(15, name: "SPI3EN")
            .WithReservedBits(16, 1)
            .WithFlag(17, name: "USART2EN")
            .WithFlag(18, name: "USART3EN")
            .WithFlag(19, name: "UART4EN")
            .WithFlag(20, name: "UART5EN")
            .WithFlag(21, name: "I2C1EN")
            .WithFlag(22, name: "I2C2EN")
            .WithFlag(23, name: "I3C1EN")
            .WithFlag(24, name: "CRSEN")
            .WithFlag(25, name: "USART6EN")
            .WithReservedBits(26, 4)
            .WithFlag(30, name: "UART7EN")
            .WithReservedBits(31, 1)
        ;

        Registers.Apb1PeripheralHighClock.Define(this)
            .WithReservedBits(0, 3)
            .WithFlag(3, name: "COMPEN")
            .WithReservedBits(4, 5)
            .WithFlag(9, name: "FDCANEN")
            .WithReservedBits(10, 22)
        ;

        Registers.Apb2PeripheralClock.Define(this)
            .WithReservedBits(0, 11)
            .WithFlag(11, name: "TIM1EN")
            .WithFlag(12, name: "SPI1EN")
            .WithFlag(13, name: "TIM8EN")
            .WithFlag(14, name: "USART1EN")
            .WithReservedBits(15, 1)
            .WithFlag(16, name: "TIM15EN")
            .WithFlag(17, name: "TIM16EN")
            .WithFlag(18, name: "TIM17EN")
            .WithReservedBits(19, 5)
            .WithFlag(24, name: "USBEN")
            .WithReservedBits(25, 7)
        ;

        Registers.Apb3PeripheralClock.Define(this)
            .WithReservedBits(0, 1)
            .WithFlag(1, name: "SBSEN")
            .WithReservedBits(2, 4)
            .WithFlag(6, name: "LPUART1EN")
            .WithReservedBits(7, 4)
            .WithFlag(11, name: "LPTIM1EN")
            .WithReservedBits(12, 9)
            .WithFlag(21, name: "RTCAPBEN")
            .WithReservedBits(22, 10)
        ;

        Registers.Ahb1SleepClock.Define(this, Ahb1SleepClockResetValue)
            .WithFlag(0, name: "LPDMA1LPEN")
            .WithFlag(1, name: "LPDMA2LPEN")
            .WithReservedBits(2, 6)
            .WithFlag(8, name: "FLASHLPEN")
            .WithReservedBits(9, 3)
            .WithFlag(12, name: "CRCLPEN")
            .WithReservedBits(13, 1)
            .WithFlag(14, name: "CORDICLPEN")
            .WithReservedBits(15, 2)
            .WithFlag(17, name: "RAMCFGLPEN")
            .WithFlag(18, name: "ETH1CKLPEN")
            .WithFlag(19, name: "ETH1LPEN")
            .WithFlag(20, name: "ETH1TXLPEN")
            .WithFlag(21, name: "ETH1RXLPEN")
            .WithReservedBits(22, 4)
            .WithFlag(26, name: "ICACHELPEN")
            .WithReservedBits(27, 3)
            .WithFlag(30, name: "SRAM2LPEN")
            .WithFlag(31, name: "SRAM1LPEN")
        ;

        Registers.Ahb2SleepClock.Define(this, Ahb2SleepClockResetValue)
            .WithFlag(0, name: "GPIOALPEN")
            .WithFlag(1, name: "GPIOBLPEN")
            .WithFlag(2, name: "GPIOCLPEN")
            .WithFlag(3, name: "GPIODLPEN")
            .WithFlag(4, name: "GPIOELPEN")
            .WithFlag(5, name: "GPIOFLPEN")
            .WithFlag(6, name: "GPIOGLPEN")
            .WithFlag(7, name: "GPIOHLPEN")
            .WithReservedBits(8, 2)
            .WithFlag(10, name: "ADC12LPEN")
            .WithFlag(11, name: "DAC1LPEN")
            .WithReservedBits(12, 4)
            .WithFlag(16, name: "AESLPEN")
            .WithFlag(17, name: "HASHLPEN")
            .WithFlag(18, name: "RNGLPEN")
            .WithFlag(19, name: "PKALPEN")
            .WithFlag(20, name: "SAESLPEN")
            .WithFlag(21, name: "CCBLPEN")
            .WithReservedBits(22, 2)
            .WithFlag(24, name: "ADC3LPEN")
            .WithReservedBits(25, 7)
        ;

        Registers.Ahb4SleepClock.Define(this, Ahb4SleepClockResetValue)
            .WithReservedBits(0, 20)
            .WithFlag(20, name: "XSPI1LPEN")
            .WithReservedBits(21, 11)
        ;

        Registers.Apb1LowSleepClock.Define(this, Apb1LowSleepClockResetValue)
            .WithFlag(0, name: "TIM2LPEN")
            .WithFlag(1, name: "TIM3LPEN")
            .WithFlag(2, name: "TIM4LPEN")
            .WithFlag(3, name: "TIM5LPEN")
            .WithFlag(4, name: "TIM6LPEN")
            .WithFlag(5, name: "TIM7LPEN")
            .WithFlag(6, name: "TIM12LPEN")
            .WithReservedBits(7, 4)
            .WithFlag(11, name: "WWDGLPEN")
            .WithReservedBits(12, 1)
            .WithFlag(13, name: "OPAMP1LPEN")
            .WithFlag(14, name: "SPI2LPEN")
            .WithFlag(15, name: "SPI3LPEN")
            .WithReservedBits(16, 1)
            .WithFlag(17, name: "USART2LPEN")
            .WithFlag(18, name: "USART3LPEN")
            .WithFlag(19, name: "UART4LPEN")
            .WithFlag(20, name: "UART5LPEN")
            .WithFlag(21, name: "I2C1LPEN")
            .WithFlag(22, name: "I2C2LPEN")
            .WithFlag(23, name: "I3C1LPEN")
            .WithFlag(24, name: "CRSLPEN")
            .WithFlag(25, name: "USART6LPEN")
            .WithReservedBits(26, 4)
            .WithFlag(30, name: "UART7LPEN")
            .WithReservedBits(31, 1)
        ;

        Registers.Apb1HighSleepClock.Define(this, Apb1HighSleepClockResetValue)
            .WithReservedBits(0, 3)
            .WithFlag(3, name: "COMPLPEN")
            .WithReservedBits(4, 5)
            .WithFlag(9, name: "FDCANLPEN")
            .WithReservedBits(10, 22)
        ;

        Registers.Apb2SleepClock.Define(this, Apb2SleepClockResetValue)
            .WithReservedBits(0, 11)
            .WithFlag(11, name: "TIM1LPEN")
            .WithFlag(12, name: "SPI1LPEN")
            .WithFlag(13, name: "TIM8LPEN")
            .WithFlag(14, name: "USART1LPEN")
            .WithReservedBits(15, 1)
            .WithFlag(16, name: "TIM15LPEN")
            .WithFlag(17, name: "TIM16LPEN")
            .WithFlag(18, name: "TIM17LPEN")
            .WithReservedBits(19, 5)
            .WithFlag(24, name: "USBLPEN")
            .WithReservedBits(25, 7)
        ;

        Registers.Apb3SleepClock.Define(this, Apb3SleepClockResetValue)
            .WithReservedBits(0, 1)
            .WithFlag(1, name: "SBSLPEN")
            .WithReservedBits(2, 4)
            .WithFlag(6, name: "LPUART1LPEN")
            .WithReservedBits(7, 4)
            .WithFlag(11, name: "LPTIM1LPEN")
            .WithReservedBits(12, 9)
            .WithFlag(21, name: "RTCAPBLPEN")
            .WithReservedBits(22, 10)
        ;

        Registers.KernelClockConfiguration1.Define(this, Apb3SleepClockResetValue)
            .WithValueField(0, 2, name: "USART1SEL")
            .WithValueField(2, 2, name: "USART2SEL")
            .WithValueField(4, 2, name: "USART3SEL")
            .WithValueField(6, 2, name: "UART4SEL")
            .WithValueField(8, 2, name: "UART5SEL")
            .WithValueField(10, 2, name: "USART6SEL")
            .WithValueField(12, 2, name: "UART7SEL")
            .WithValueField(14, 2, name: "LPUART1SEL")
            .WithValueField(16, 2, name: "SPI1SEL")
            .WithValueField(18, 2, name: "SPI2SEL")
            .WithValueField(20, 2, name: "SPI3SEL")
            .WithReservedBits(22, 4)
            .WithValueField(26, 2, name: "FDCANSEL")
            .WithReservedBits(28, 4)
        ;

        Registers.KernelClockConfiguration2.Define(this)
            .WithValueField(0, 2, name: "I2C1SEL")
            .WithValueField(2, 2, name: "I2C2SEL")
            .WithReservedBits(4, 2)
            .WithValueField(6, 2, name: "I3C1SEL")
            .WithReservedBits(8, 2)
            .WithValueField(10, 2, name: "ADCDACSEL")
            .WithValueField(12, 2, name: "ADCDACPRE")
            .WithFlag(15, name: "DACSEL")
            .WithValueField(16, 2, name: "LPTIM1SEL")
            .WithReservedBits(18, 6)
            .WithValueField(24, 2, name: "CK48SEL")
            .WithReservedBits(26, 4)
            .WithValueField(30, 2, name: "SYSTICKSEL")
        ;

        Registers.KernelClockConfiguration3.Define(this)
            .WithValueField(0, 2, name: "XSPI1SEL")
            .WithReservedBits(2, 6)
            .WithFlag(8, name: "ETH1REFCLKSEL")
            .WithReservedBits(9, 1)
            .WithValueField(10, 2, name: "ETH1PTPCLKSEL")
            .WithReservedBits(12, 1)
            .WithValueField(13, 2, name: "ETH1CLKSEL")
            .WithReservedBits(15, 11)
            .WithValueField(26, 2, name: "ETH1CLKDIV")
            .WithValueField(28, 4, name: "ETH1PTPDIV")
        ;

        Registers.RtcDomainControl.Define(this)
            .WithFlag(0, out var lseOscillatorEnabled, name: "LSEON")
            .WithFlag(1, FieldMode.Read, valueProviderCallback: _ => lseOscillatorEnabled.Value, name: "LSERDY")
            .WithFlag(2, name: "LSEBYP")
            .WithValueField(3, 2, name: "LSEDRV")
            .WithFlag(5, name: "LSECSSON")
            .WithFlag(6, FieldMode.Read, name: "LSECSSD")
            .WithFlag(7, name: "LSEEXT")
            .WithValueField(8, 2, name: "RTCSEL")
            .WithReservedBits(10, 5)
            .WithFlag(15, name: "RTCEN")
            .WithFlag(16, name: "RTCDRST")
            .WithReservedBits(17, 7)
            .WithFlag(24, name: "LSCOEN")
            .WithFlag(25, name: "LSCOSEL")
            .WithFlag(26, out var lsiOscillatorEnabled, name: "LSION")
            .WithFlag(27, FieldMode.Read, valueProviderCallback: _ => lsiOscillatorEnabled.Value, name: "LSIRDY")
            .WithReservedBits(28, 4)
        ;

        Registers.ResetStatus.Define(this)
            .WithReservedBits(0, 23)
            .WithFlag(23, FieldMode.Write, name: "RMVF")
            .WithReservedBits(24, 2)
            .WithFlag(26, FieldMode.Read, name: "PINRSTF")
            .WithFlag(27, FieldMode.Read, name: "BORRSTF")
            .WithFlag(28, FieldMode.Read, name: "SFTRSTF")
            .WithFlag(29, FieldMode.Read, name: "IWDGRSTF")
            .WithFlag(30, FieldMode.Read, name: "WWDGRSTF")
            .WithFlag(31, FieldMode.Read, name: "LPWRRSTF")
        ;

        Registers.PrivilegeConfiguration.Define(this)
            .WithReservedBits(0, 1)
            .WithFlag(1, name: "PRIV")
            .WithReservedBits(2, 30)
        ;
    }

    private uint Ahb1SleepClockResetValue => variant switch
    {
        Variant.C53x or Variant.C542 or Variant.C55x or Variant.C562 => 0xC402_5103,
        Variant.C59x or Variant.C5A3 => 0xC43E_5103,
        _ => throw new UnreachableException(),
    };

    private uint Ahb2SleepClockResetValue => variant switch
    {
        Variant.C53x or Variant.C542 or Variant.C55x or Variant.C562 => 0x0007_0C9F,
        Variant.C59x or Variant.C5A3 => 0x013F_0CFF,
        _ => throw new UnreachableException(),
    };

    private uint Apb1LowSleepClockResetValue => variant switch
    {
        Variant.C53x or Variant.C542 => 0x01BA_6871,
        Variant.C55x or Variant.C562 => 0x01FE_C879,
        Variant.C59x or Variant.C5A3 => 0x43FE_C87F,
        _ => throw new UnreachableException(),
    };

    private uint Apb2SleepClockResetValue => variant switch
    {
        Variant.C55x or Variant.C562 or Variant.C59x or Variant.C5A3 => 0x0107_7800,
        Variant.C53x or Variant.C542 => 0x0101_7800,
        _ => throw new UnreachableException(),
    };

    private readonly Variant variant;

    private const uint ClockControl1ResetValue = 0x0000_0022;
    private const uint Ahb4SleepClockResetValue = 0x0010_0000;
    private const uint Apb1HighSleepClockResetValue = 0x4000_0208;
    private const uint Apb3SleepClockResetValue = 0x0020_0842;

    public enum Variant
    {
        C53x,
        C542,
        C55x,
        C562,
        C59x,
        C5A3,
    }

    public enum Registers
    {
        ClockControl1 = 0x000, // RCC_CR1
        ClockControl2 = 0x004, // RCC_CR2
        // 0x008 - 0x018 Reserved
        ClockConfiguration1 = 0x01C, // RCC_CFGR1
        ClockConfiguration2 = 0x020, // RCC_CFGR2
        // 0x024 - 0x04C Reserved
        ClockSourceInterruptEnable = 0x050, // RCC_CIER
        ClockSourceInterruptFlag = 0x054, // RCC_CIFR
        ClockSourceInterruptClear = 0x058, // RCC_CICR
        // 0x05C Reserved
        Ahb1Reset = 0x060, // RCC_AHB1RSTR
        Ahb2Reset = 0x064, // RCC_AHB2RSTR
        // 0x068 Reserved
        Ahb4Reset = 0x06C, // RCC_AHB4RSTR
        Apb1PeripheralLowReset = 0x074, // RCC_APB1LRSTR
        Apb1PeripheralHighReset = 0x078, // RCC_APB1HRSTR
        Apb2PeripheralReset = 0x07C, // RCC_APB2RSTR
        Apb3PeripheralReset = 0x080, // RCC_APB3RSTR
        // 0x084 Reserved
        Ahb1PeripheralClock = 0x088, // RCC_AHB1ENR
        Ahb2PeripheralClock = 0x08C, // RCC_AHB2ENR
        // 0x090 Reserved
        Ahb4PeripheralClock = 0x094, // RCC_AHB4ENR
        Apb1PeripheralLowClock = 0x09C, // RCC_APB1LENR
        Apb1PeripheralHighClock = 0x0A0, // RCC_APB1HENR
        Apb2PeripheralClock = 0x0A4, // RCC_APB2ENR
        Apb3PeripheralClock = 0x0A8, // RCC_APB3ENR
        // 0x0AC Reserved
        Ahb1SleepClock = 0x0B0, // RCC_AHB1LPENR
        Ahb2SleepClock = 0x0B4, // RCC_AHB2LPENR
        // 0x0B8 Reserved
        Ahb4SleepClock = 0x0BC, // RCC_AHB4LPENR
        Apb1LowSleepClock = 0x0C4, // RCC_APB1LLPENR
        Apb1HighSleepClock= 0x0C8, // RCC_APB1HLPENR
        Apb2SleepClock= 0x0CC, // RCC_APB2LPENR
        Apb3SleepClock = 0x0D0, // RCC_APB3LPENR
        // 0x0D4 Reserved
        KernelClockConfiguration1 = 0x0D8, // RCC_CCIPR1
        KernelClockConfiguration2 = 0x0DC, // RCC_CCIPR2
        KernelClockConfiguration3 = 0x0E0, // RCC_CCIPR3
        // 0x0E4 - 0x0EC Reserved
        RtcDomainControl = 0x0F0, // RCC_RTCCR
        ResetStatus = 0x0F4, // RCC_RSR
        // 0x0F8 - 0x110 Reserved
        PrivilegeConfiguration = 0x114, // RCC_PRIVCFGR
    }
}
