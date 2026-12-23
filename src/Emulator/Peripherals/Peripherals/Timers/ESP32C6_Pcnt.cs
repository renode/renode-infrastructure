//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 pulse counter (PCNT): 4 units of 2 channels, 16-bit signed counters with watch points.
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/pcnt_reg.h, pcnt_struct.h
//     Un_CONF0 0x00 + 12n (filter 9:0, filter enable 10, event enables 11..15: zero, h_lim, l_lim, thres0, thres1,
//     ch0 neg/pos/hctrl/lctrl modes 17:16..23:22, ch1 25:24..31:30), Un_CONF1 (thres0 15:0, thres1 31:16),
//     Un_CONF2 (h_lim 15:0, l_lim 31:16), Un_CNT 0x30 + 4n, INT_RAW/ST/ENA/CLR 0x40..0x4C,
//     Un_STATUS 0x50 + 4n (zero mode 1:0, latched thres1 2, thres0 3, l_lim 4, h_lim 5, zero 6),
//     CTRL 0x60 (unit n: counter reset 2n, pause 2n + 1)
//   ESP-IDF v5.3.1 components/hal/esp32c6/include/hal/pcnt_ll.h: edge actions 0 hold, 1 increase, 2 decrease;
//     level actions 0 keep, 1 inverse, 2 hold
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/gpio_sig_map.h: unit n channel c pulse input 101 + 4n + c,
//     control input 103 + 4n + c
//
// The inputs are read through the GPIO matrix: an edge on the pulse input of a channel counts up or down, as set
// for that edge and changed by the level of the control input. Reaching h_lim or l_lim clears the counter. Each
// enabled event (zero, h_lim, l_lim, thres0, thres1) latches in STATUS and raises the unit interrupt.
// The glitch filter is not modeled (pin levels in the emulation are clean). IRQ source 62.
//
using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.GPIOPort;

namespace Antmicro.Renode.Peripherals.Timers
{
    public class ESP32C6_Pcnt : IDoubleWordPeripheral, IKnownSize
    {
        public ESP32C6_Pcnt(ESP32C6_GPIO gpio)
        {
            this.gpio = gpio;
            gpio.PinChanged += OnPinChanged;
            Reset();
        }

        /// <summary>Current count of a unit.</summary>
        public int Count(int unit) => count[unit];

        public uint ReadDoubleWord(long offset)
        {
            if(offset < Cnt)
            {
                return conf[offset / 4];
            }
            if(offset < IntRaw)
            {
                return (ushort)count[(offset - Cnt) / 4];
            }
            if(offset >= Status && offset < Ctrl)
            {
                return status[(offset - Status) / 4];
            }
            switch(offset)
            {
            case IntRaw: return intRaw;
            case IntSt: return intRaw & intEna;
            case IntEna: return intEna;
            case Ctrl: return ctrl;
            case Date: return 0x22063000;
            default: return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset < Cnt)
            {
                conf[offset / 4] = value;
                SampleInputs();
                return;
            }
            switch(offset)
            {
            case IntEna: intEna = value & 0xF; break;
            case IntClr: intRaw &= ~value; break;
            case Ctrl:
                ctrl = value;
                for(var u = 0; u < Units; u++)
                {
                    if((ctrl & (1u << (2 * u))) != 0)
                    {
                        count[u] = 0;
                    }
                }
                SampleInputs();
                break;
            }
            UpdateInterrupt();
        }

        public void Reset()
        {
            Array.Clear(conf, 0, conf.Length);
            Array.Clear(count, 0, count.Length);
            Array.Clear(status, 0, status.Length);
            intRaw = intEna = 0;
            ctrl = 0x55;                // all counters held in reset
            SampleInputs();
            UpdateInterrupt();
        }

        public long Size => 0x100;

        public GPIO IRQ { get; } = new GPIO();

        private static int PulseSignal(int unit, int channel) => 101 + 4 * unit + channel;

        private static int ControlSignal(int unit, int channel) => 103 + 4 * unit + channel;

        private void SampleInputs()
        {
            for(var u = 0; u < Units; u++)
            {
                for(var c = 0; c < 2; c++)
                {
                    lastPulse[u, c] = gpio.GetInputSignal(PulseSignal(u, c));
                }
            }
        }

        private void OnPinChanged(int pin)
        {
            for(var u = 0; u < Units; u++)
            {
                for(var c = 0; c < 2; c++)
                {
                    var level = gpio.GetInputSignal(PulseSignal(u, c));
                    if(level == lastPulse[u, c])
                    {
                        continue;
                    }
                    lastPulse[u, c] = level;
                    Edge(u, c, level);
                }
            }
            UpdateInterrupt();
        }

        private void Edge(int unit, int channel, bool rising)
        {
            var conf0 = conf[3 * unit];
            if((ctrl & (3u << (2 * unit))) != 0)
            {
                return;                 // held in reset or paused
            }
            var shift = 16 + 8 * channel;
            var action = (conf0 >> (shift + (rising ? 2 : 0))) & 3;
            var control = gpio.GetInputSignal(ControlSignal(unit, channel));
            var levelAction = (conf0 >> (shift + (control ? 4 : 6))) & 3;
            if(action == 0 || levelAction == 2)
            {
                return;
            }
            var step = action == 1 ? 1 : action == 2 ? -1 : 0;
            if(levelAction == 1)
            {
                step = -step;
            }
            if(step != 0)
            {
                Step(unit, step);
            }
        }

        private void Step(int unit, int step)
        {
            var conf0 = conf[3 * unit];
            var conf1 = conf[3 * unit + 1];
            var conf2 = conf[3 * unit + 2];
            var high = (short)(conf2 & 0xFFFF);
            var low = (short)(conf2 >> 16);
            var thres0 = (short)(conf1 & 0xFFFF);
            var thres1 = (short)(conf1 >> 16);
            var old = count[unit];
            var now = old + step;
            uint events = 0;
            if((conf0 & ThrThres0En) != 0 && now == thres0)
            {
                events |= LatThres0;
            }
            if((conf0 & ThrThres1En) != 0 && now == thres1)
            {
                events |= LatThres1;
            }
            if((conf0 & ThrZeroEn) != 0 && now == 0)
            {
                events |= LatZero;
            }
            if(high > 0 && now >= high)
            {
                events |= (conf0 & ThrHLimEn) != 0 ? LatHLim : 0;
                now = 0;
            }
            else if(low < 0 && now <= low)
            {
                events |= (conf0 & ThrLLimEn) != 0 ? LatLLim : 0;
                now = 0;
            }
            count[unit] = now;
            // Zero mode: 0 positive to zero, 1 negative to zero, 2 negative, 3 positive
            var zeroMode = now == 0 ? (old > 0 ? 0u : 1u) : now < 0 ? 2u : 3u;
            if(events != 0)
            {
                var latched = (intRaw & (1u << unit)) != 0 ? status[unit] & ~3u : 0u;
                status[unit] = latched | events | zeroMode;
                intRaw |= 1u << unit;
                this.Log(LogLevel.Debug, "unit {0}: count {1}, events 0x{2:X}", unit, now, events >> 2);
            }
            else
            {
                status[unit] = (status[unit] & ~3u) | zeroMode;
            }
        }

        private void UpdateInterrupt()
        {
            IRQ.Set((intRaw & intEna) != 0);
        }

        private uint intRaw, intEna, ctrl;

        private readonly ESP32C6_GPIO gpio;

        private readonly uint[] conf = new uint[3 * Units];

        private readonly int[] count = new int[Units];

        private readonly uint[] status = new uint[Units];

        private readonly bool[,] lastPulse = new bool[Units, 2];

        private const int Units = 4;

        private const long Cnt = 0x30, IntRaw = 0x40, IntSt = 0x44, IntEna = 0x48, IntClr = 0x4C, Status = 0x50,
            Ctrl = 0x60, Date = 0xFC;

        private const uint ThrZeroEn = 1u << 11, ThrHLimEn = 1u << 12, ThrLLimEn = 1u << 13, ThrThres0En = 1u << 14,
            ThrThres1En = 1u << 15;

        private const uint LatThres1 = 1u << 2, LatThres0 = 1u << 3, LatLLim = 1u << 4, LatHLim = 1u << 5, LatZero = 1u << 6;
    }
}
