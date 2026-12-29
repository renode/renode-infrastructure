//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 SAR ADC (APB_SARADC), ADC1 oneshot conversions.
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/apb_saradc_reg.h
//     CTRL 0x00, CTRL2 0x04, ONETIME_SAMPLE 0x20 (ATTEN 24:23, CHANNEL 28:25 = unit << 3 | channel, START 29,
//     SARADC2_ONETIME_SAMPLE 30, SARADC1_ONETIME_SAMPLE 31), SAR1DATA_STATUS 0x2C (data 16:0),
//     INT_ENA 0x40, INT_RAW 0x44, INT_ST 0x48, INT_CLR 0x4C (ADC1_DONE bit 31, ADC2_DONE bit 30), DATE 0x3FC
//   ESP-IDF v5.3.1 components/hal/esp32c6/include/hal/adc_ll.h, components/hal/adc_oneshot_hal.c
//   ESP32-C6 datasheet, "ADC characteristics": nominal ranges 0-1000, 0-1300, 0-1900, 0-3300 mV
//   for 0 / 2.5 / 6 / 12 dB
//
// The input voltage is set with SetChannelVoltage(channel, V). On START:
// code = round(V / full_scale(atten) * 4095), clamped to 0..4095, in SAR1DATA_STATUS, and ADC1_DONE is raised
// (IRQ source 60). No noise, no non-linearity, no eFuse calibration: ESP-IDF finds no calibration curve
// (eFuse at 0) and the firmware gets the raw code.
// Temperature sensor: TSENS_OUT (APB_TSENS_CTRL 0x58) gives the Temperature property, for the default range only
// (-10..80 degrees, DAC offset 0: the range is chosen over the analog I2C bus, not modeled). Resolution 0.44 degree.
//
using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.Analog
{
    public class ESP32C6_SarAdc : BasicDoubleWordPeripheral, IKnownSize
    {
        public ESP32C6_SarAdc(IMachine machine) : base(machine)
        {
            IRQ = new GPIO();
            DefineRegisters();
            Reset();
        }

        /// <summary>Voltage (V) on ADC1_CHn (GPIOn for n = 0..6 on the C6).</summary>
        public void SetChannelVoltage(int channel, double volts)
        {
            voltages[channel] = volts;
        }

        public double GetChannelVoltage(int channel) => voltages[channel];

        public override void Reset()
        {
            base.Reset();
            intRaw = 0;
            lastCode = 0;
            UpdateInterrupt();
        }

        public long Size => 0x400;

        public GPIO IRQ { get; }

        /// <summary>Last converted code.</summary>
        public uint LastCode => lastCode;

        /// <summary>Die temperature in degrees Celsius, read by the temperature sensor.</summary>
        public double Temperature { get; set; } = 25.0;

        private void DefineRegisters()
        {
            foreach(var offset in new long[] { 0x00, 0x04, 0x08, 0x0C, 0x10, 0x14, 0x18, 0x1C, 0x24, 0x28, 0x34, 0x38, 0x3C })
            {
                ((Registers)offset).Define(this).WithValueField(0, 32, name: $"CFG_0x{offset:X2}");
            }
            Registers.OnetimeSample.Define(this)
                .WithValueField(0, 23, name: "ONETIME_LOW")
                .WithValueField(23, 2, out atten, name: "SARADC_ONETIME_ATTEN")
                .WithValueField(25, 4, out channelField, name: "SARADC_ONETIME_CHANNEL")
                .WithFlag(29, out start, name: "SARADC_ONETIME_START", changeCallback: (old, now) => { if(!old && now) { Convert(); } })
                .WithFlag(30, out adc2Enabled, name: "SARADC2_ONETIME_SAMPLE")
                .WithFlag(31, out adc1Enabled, name: "SARADC1_ONETIME_SAMPLE");
            Registers.Sar1DataStatus.Define(this)
                .WithValueField(0, 17, FieldMode.Read, name: "APB_SARADC1_DATA", valueProviderCallback: _ => lastCode)
                .WithReservedBits(17, 15);
            Registers.Sar2DataStatus.Define(this)
                .WithValueField(0, 17, FieldMode.Read, name: "APB_SARADC2_DATA", valueProviderCallback: _ => 0)
                .WithReservedBits(17, 15);
            Registers.IntEna.Define(this)
                .WithValueField(0, 32, out intEna, name: "INT_ENA", changeCallback: (_, __) => UpdateInterrupt());
            Registers.IntRaw.Define(this)
                .WithValueField(0, 32, FieldMode.Read, name: "INT_RAW", valueProviderCallback: _ => intRaw);
            Registers.IntSt.Define(this)
                .WithValueField(0, 32, FieldMode.Read, name: "INT_ST", valueProviderCallback: _ => intRaw & (uint)intEna.Value);
            Registers.IntClr.Define(this)
                .WithValueField(0, 32, FieldMode.Write, name: "INT_CLR", writeCallback: (_, v) => { intRaw &= ~(uint)v; UpdateInterrupt(); });
            Registers.Date.Define(this, 0x2206010).WithValueField(0, 32, name: "DATE");
            // Temperature sensor (APB_TSENS_CTRL): TSENS_OUT 7:0 follows Temperature while TSENS_PU (22) is set
            Registers.TsensCtrl.Define(this, 0x00018000)
                .WithValueField(0, 8, FieldMode.Read, name: "TSENS_OUT", valueProviderCallback: _ => tsensPowerUp.Value ? TsensCode() : 0)
                .WithValueField(8, 14, name: "TSENS_CONF")
                .WithFlag(22, out tsensPowerUp, name: "TSENS_PU")
                .WithValueField(23, 9, name: "TSENS_CTRL_HIGH");
            foreach(var offset in new long[] { 0x50, 0x54, 0x5C, 0x60, 0x64, 0x68, 0x6C, 0x70 })
            {
                ((Registers)offset).Define(this).WithValueField(0, 32, name: $"CFG_0x{offset:X2}");
            }
        }

        private void Convert()
        {
            // Unit = SARADC1/2_ONETIME_SAMPLE enable bit (adc_oneshot_ll_enable). A channel >= 8 is an internal
            // calibration channel (adc_hal_common.c read_cal_channel): input grounded, code 0
            var unit = adc2Enabled.Value && !adc1Enabled.Value ? 1 : 0;
            var channel = (int)channelField.Value;
            if(unit != 0 || channel >= 8)
            {
                lastCode = 0;
            }
            else
            {
                var fullScale = FullScaleVolts[(int)atten.Value];
                var code = Math.Round(voltages[channel] / fullScale * 4095.0);
                lastCode = (uint)Math.Max(0, Math.Min(4095, code));
                this.Log(LogLevel.Debug, "ADC1_CH{0}: {1:F3} V (atten {2}) -> {3}", channel, voltages[channel], atten.Value, lastCode);
            }
            intRaw |= unit == 0 ? Adc1Done : Adc2Done;
            UpdateInterrupt();
        }

        private void UpdateInterrupt()
        {
            IRQ.Set(intEna != null && (intRaw & (uint)intEna.Value) != 0);
        }

        // ESP-IDF temperature_sensor_ll.h: T = 0.4386 * TSENS_OUT - 27.88 * offset - 20.52. The offset comes from the
        // range set over the analog I2C bus, not modeled: offset 0, the default -10..80 degrees range.
        private uint TsensCode()
        {
            var code = Math.Round((Temperature + 20.52) / 0.4386);
            return (uint)Math.Max(0, Math.Min(255, code));
        }

        // Nominal ranges: 0 dB, 2.5 dB, 6 dB, 12 dB
        private static readonly double[] FullScaleVolts = { 1.0, 1.3, 1.9, 3.3 };

        private IValueRegisterField atten;

        private IValueRegisterField channelField;

        private IFlagRegisterField start;

        private IFlagRegisterField adc1Enabled;

        private IFlagRegisterField adc2Enabled;

        private IValueRegisterField intEna;

        private IFlagRegisterField tsensPowerUp;

        private uint intRaw;

        private uint lastCode;

        private readonly double[] voltages = new double[8];

        private const uint Adc1Done = 1u << 31, Adc2Done = 1u << 30;

        private enum Registers : long
        {
            OnetimeSample = 0x20,
            Sar1DataStatus = 0x2C,
            Sar2DataStatus = 0x30,
            IntEna = 0x40,
            IntRaw = 0x44,
            IntSt = 0x48,
            IntClr = 0x4C,
            TsensCtrl = 0x58,
            Date = 0x3FC,
        }
    }
}
