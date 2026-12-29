//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// WS2812 / SK6812 addressable RGB LED strip, fed by the pulses of an RMT transmit channel (IRmtReceiver).
//
// Each bit is a high pulse followed by a low pulse: high longer than 0.6 us = 1 (T1H 0.7-0.9 us),
// shorter = 0 (T0H 0.35-0.45 us) (WS2812B datasheet). Bytes go G, R, B per LED, first LED first.
// A transmission (RMT end marker) is one frame: the received LEDs are updated, the others keep their color.
//
using System;
using System.Collections.Generic;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public class WS2812Strip : IRmtReceiver
    {
        public WS2812Strip(int ledCount = 1)
        {
            colors = new uint[ledCount];
        }

        /// <summary>Color of a LED, "#RRGGBB".</summary>
        public string Color(int led)
        {
            return $"#{colors[led]:X6}";
        }

        public void Reset()
        {
            Array.Clear(colors, 0, colors.Length);
            bits.Clear();
            pendingHigh = null;
            Frames = 0;
        }

        public void OnPulses(IReadOnlyList<RmtPulse> pulses)
        {
            foreach(var p in pulses)
            {
                if(p.Level)
                {
                    pendingHigh = p.Seconds;
                }
                else if(pendingHigh.HasValue)
                {
                    bits.Add(pendingHigh.Value > BitThresholdSeconds);
                    pendingHigh = null;
                }
            }
        }

        public void OnTransmissionEnd()
        {
            if(pendingHigh.HasValue)
            {
                bits.Add(pendingHigh.Value > BitThresholdSeconds);   // last bit, low part merged with the reset time
                pendingHigh = null;
            }
            var bytes = new List<byte>();
            for(var i = 0; i + 8 <= bits.Count; i += 8)
            {
                byte b = 0;
                for(var k = 0; k < 8; k++)
                {
                    b = (byte)((b << 1) | (bits[i + k] ? 1 : 0));
                }
                bytes.Add(b);
            }
            for(var led = 0; led < colors.Length && 3 * led + 2 < bytes.Count; led++)
            {
                var g = bytes[3 * led];
                var r = bytes[3 * led + 1];
                var b = bytes[3 * led + 2];
                colors[led] = (uint)(r << 16 | g << 8 | b);
            }
            if(bits.Count % 24 != 0)
            {
                this.Log(LogLevel.Warning, "frame of {0} bits is not a whole number of LEDs", bits.Count);
            }
            bits.Clear();
            Frames++;
            this.Log(LogLevel.Debug, "frame {0}: {1}", Frames, Colors);
        }

        public int LedCount => colors.Length;

        /// <summary>Frames received since the start.</summary>
        public int Frames { get; private set; }

        /// <summary>Colors of all LEDs, "#RRGGBB" separated by spaces.</summary>
        public string Colors => string.Join(" ", colors.Select(c => $"#{c:X6}"));

        private double? pendingHigh;

        private readonly uint[] colors;

        private readonly List<bool> bits = new List<bool>();

        private const double BitThresholdSeconds = 0.6e-6;
    }
}
