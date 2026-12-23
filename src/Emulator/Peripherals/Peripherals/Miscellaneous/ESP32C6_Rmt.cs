//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 RMT (remote control transceiver), transmit side. Channels 0-1 transmit, 2-3 receive.
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/rmt_reg.h, rmt_struct.h
//     CHnCONF0 0x10 + 4n (TX_START 0, MEM_RD_RST 1, APB_MEM_RST 2, TX_CONTI_MODE 3, MEM_TX_WRAP_EN 4,
//     IDLE_OUT_LV 5, IDLE_OUT_EN 6, TX_STOP 7, DIV_CNT 15:8 (0 = 256), MEM_SIZE 18:16, CONF_UPDATE 24),
//     CHnSTATUS 0x28 + 4n, INT_RAW 0x38, INT_ST 0x3C, INT_ENA 0x40, INT_CLR 0x44 (TX_END ch0/1 bits 0/1,
//     RX_END ch2/3 bits 2/3, ERR bits 4..7, TX_THR_EVENT ch0/1 bits 8/9, RX_THR ch2/3 bits 10/11,
//     TX_LOOP ch0/1 bits 12/13), CHn_TX_LIM 0x58 + 4n (TX_LIM 8:0), SYS_CONF 0x68, DATE 0xCC
//   Channel memory (RMTMEM) at offset 0x400: 48 words per channel, a channel may use MEM_SIZE blocks.
//   A word holds two parts: duration0 14:0, level0 15, duration1 30:16, level1 31; a zero duration ends the data.
//   ESP-IDF v5.3.1 components/hal/esp32c6/include/hal/rmt_ll.h: clock = PCR_RMT_SCLK_CONF (0x60096030,
//     SEL 21:20: 1 PLL 80 MHz, 2 RC_FAST 17.5 MHz, 3 XTAL 40 MHz; DIV_NUM 19:12) / (DIV_NUM + 1) / DIV_CNT
//
// TX_START reads the channel memory TX_LIM words at a time, at the real pace. With MEM_TX_WRAP_EN each chunk
// raises TX_THR_EVENT so the driver refills the half that was just sent (ping-pong), and the read pointer wraps.
// The end marker raises TX_END. Pulses are published through the Transmitted event (consumed by e.g. WS2812).
// Not modeled: receive channels, loop mode, carrier, synchronous start of several channels.
// IRQ source 49 (ETS_RMT_INTR_SOURCE).
//
using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public class ESP32C6_Rmt : IDoubleWordPeripheral, IKnownSize, IRegisterablePeripheral<IRmtReceiver, NumberRegistrationPoint<int>>
    {
        public ESP32C6_Rmt(IMachine machine, ulong pcrSclkConfAddress = 0x60096030)
        {
            this.machine = machine;
            this.pcrSclkConfAddress = pcrSclkConfAddress;
            IRQ = new GPIO();
            Reset();
        }

        // "led: Miscellaneous.WS2812Strip @ rmt 0" attaches a receiver (e.g. a LED strip) to TX channel 0
        public void Register(IRmtReceiver receiver, NumberRegistrationPoint<int> registrationPoint)
        {
            machine.RegisterAsAChildOf(this, receiver, registrationPoint);
            var ch = registrationPoint.Address;
            Transmitted += (c, pulses) => { if(c == ch) { receiver.OnPulses(pulses); } };
            TransmissionEnded += c => { if(c == ch) { receiver.OnTransmissionEnd(); } };
        }

        public void Unregister(IRmtReceiver receiver)
        {
            machine.UnregisterAsAChildOf(this, receiver);
        }

        /// <summary>Number of finished transmissions of a channel.</summary>
        public int Transmissions(int channel) => transmissions[channel];

        /// <summary>Resolution of a channel in Hz (ticks per second).</summary>
        public double Resolution(int channel)
        {
            var pcr = machine.GetSystemBus(this).ReadDoubleWord(pcrSclkConfAddress);
            var sel = (pcr >> 20) & 0x3;
            var clk = sel == 1 ? 80e6 : sel == 2 ? 17.5e6 : sel == 3 ? 40e6 : 0;
            var groupDiv = ((pcr >> 12) & 0xFF) + 1;
            var div = (conf0[channel] >> 8) & 0xFF;
            return clk / groupDiv / (div == 0 ? 256 : div);
        }

        public uint ReadDoubleWord(long offset)
        {
            if(offset >= MemoryBase && offset < MemoryBase + 4 * MemoryWords)
            {
                return memory[(offset - MemoryBase) / 4];
            }
            if(offset >= Conf0Base && offset < Conf0Base + 4 * TxChannels)
            {
                var ch = (int)((offset - Conf0Base) / 4);
                return conf0[ch];
            }
            switch(offset)
            {
            case IntRaw: return intRaw;
            case IntSt: return intRaw & intEna;
            case IntEna: return intEna;
            case Date: return 0x2206250;
            default: return registers.TryGetValue(offset, out var v) ? v : 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset >= MemoryBase && offset < MemoryBase + 4 * MemoryWords)
            {
                memory[(offset - MemoryBase) / 4] = value;
                return;
            }
            if(offset >= Conf0Base && offset < Conf0Base + 4 * TxChannels)
            {
                var ch = (int)((offset - Conf0Base) / 4);
                conf0[ch] = value & ~(TxStart | MemReadReset | ApbMemReset | ConfUpdate | TxStop);
                if((value & MemReadReset) != 0)
                {
                    readPointer[ch] = 0;
                }
                if((value & TxStop) != 0 && busy[ch])
                {
                    generation[ch]++;
                    busy[ch] = false;
                }
                if((value & TxStart) != 0)
                {
                    StartTransmission(ch);
                }
                return;
            }
            switch(offset)
            {
            case IntEna:
                intEna = value;
                UpdateInterrupt();
                return;
            case IntClr:
                intRaw &= ~value;
                UpdateInterrupt();
                return;
            case IntRaw:
                return;
            default:
                registers[offset] = value;
                return;
            }
        }

        public void Reset()
        {
            Array.Clear(memory, 0, memory.Length);
            registers.Clear();
            for(var ch = 0; ch < TxChannels; ch++)
            {
                conf0[ch] = 0x00010200;      // DIV_CNT = 2, MEM_SIZE = 1
                generation[ch]++;
                busy[ch] = false;
                readPointer[ch] = 0;
                transmissions[ch] = 0;
            }
            intRaw = 0;
            intEna = 0;
            UpdateInterrupt();
        }

        public long Size => 0x1000;

        public GPIO IRQ { get; }

        /// <summary>Pulses sent by a channel: (channel, pulses as (level, duration in seconds)). Raised chunk by chunk.</summary>
        public event Action<int, IReadOnlyList<RmtPulse>> Transmitted;

        /// <summary>A transmission of a channel ended (end marker reached).</summary>
        public event Action<int> TransmissionEnded;

        private void StartTransmission(int ch)
        {
            if((conf0[ch] & ContinuousMode) != 0)
            {
                this.Log(LogLevel.Warning, "channel {0}: loop mode not modeled, sending once", ch);
            }
            generation[ch]++;
            busy[ch] = true;
            readPointer[ch] = 0;
            SendChunk(ch, generation[ch]);
        }

        // Sends up to TX_LIM words (or until the end marker), then schedules the next step after their duration
        private void SendChunk(int ch, int gen)
        {
            if(gen != generation[ch])
            {
                return;
            }
            var blocks = Math.Max(1, (int)((conf0[ch] >> 16) & 0x7));
            var size = Math.Min(blocks * WordsPerChannel, MemoryWords - ch * WordsPerChannel);
            var wrap = (conf0[ch] & WrapEnable) != 0;
            var limit = registers.TryGetValue(TxLimBase + 4 * ch, out var lim) ? (int)(lim & 0x1FF) : size;
            if(limit == 0 || !wrap)
            {
                limit = size;
            }
            var resolution = Resolution(ch);
            var pulses = new List<RmtPulse>();
            var ticks = 0L;
            var ended = false;
            for(var n = 0; n < limit && !ended; n++)
            {
                if(readPointer[ch] >= size)
                {
                    if(!wrap)
                    {
                        this.Log(LogLevel.Warning, "channel {0}: end of memory without end marker", ch);
                        intRaw |= 1u << (4 + ch);       // error
                        ended = true;
                        break;
                    }
                    readPointer[ch] = 0;
                }
                var word = memory[ch * WordsPerChannel + readPointer[ch]];
                readPointer[ch]++;
                for(var part = 0; part < 2; part++)
                {
                    var bits = part == 0 ? word & 0xFFFF : word >> 16;
                    var duration = bits & 0x7FFF;
                    if(duration == 0)
                    {
                        ended = true;
                        break;
                    }
                    ticks += duration;
                    pulses.Add(new RmtPulse((bits & 0x8000) != 0, resolution > 0 ? duration / resolution : 0));
                }
            }
            if(pulses.Count > 0)
            {
                Transmitted?.Invoke(ch, pulses);
            }
            var delay = resolution > 0 ? TimeInterval.FromSeconds(ticks / resolution) : TimeInterval.Empty;
            machine.ScheduleAction(delay, _ =>
            {
                if(gen != generation[ch])
                {
                    return;
                }
                if(ended)
                {
                    busy[ch] = false;
                    transmissions[ch]++;
                    intRaw |= 1u << ch;                 // TX_END
                    UpdateInterrupt();
                    TransmissionEnded?.Invoke(ch);
                    return;
                }
                intRaw |= 1u << (8 + ch);               // TX_THR_EVENT: refill the half just sent
                UpdateInterrupt();
                SendChunk(ch, gen);
            });
        }

        private void UpdateInterrupt()
        {
            IRQ.Set((intRaw & intEna) != 0);
        }

        private uint intRaw;

        private uint intEna;

        private readonly IMachine machine;

        private readonly ulong pcrSclkConfAddress;

        private readonly uint[] memory = new uint[MemoryWords];

        private readonly uint[] conf0 = new uint[TxChannels];

        private readonly int[] readPointer = new int[TxChannels];

        private readonly int[] generation = new int[TxChannels];

        private readonly bool[] busy = new bool[TxChannels];

        private readonly int[] transmissions = new int[TxChannels];

        private readonly Dictionary<long, uint> registers = new Dictionary<long, uint>();

        private const int TxChannels = 2, WordsPerChannel = 48, MemoryWords = 4 * WordsPerChannel;

        private const long Conf0Base = 0x10, IntRaw = 0x38, IntSt = 0x3C, IntEna = 0x40, IntClr = 0x44, TxLimBase = 0x58,
            Date = 0xCC, MemoryBase = 0x400;

        private const uint TxStart = 1u << 0, MemReadReset = 1u << 1, ApbMemReset = 1u << 2, ContinuousMode = 1u << 3,
            WrapEnable = 1u << 4, TxStop = 1u << 7, ConfUpdate = 1u << 24;
    }

    /// <summary>Device driven by an RMT transmit channel.</summary>
    public interface IRmtReceiver : IPeripheral
    {
        void OnPulses(IReadOnlyList<RmtPulse> pulses);
        void OnTransmissionEnd();
    }

    public struct RmtPulse
    {
        public RmtPulse(bool level, double seconds)
        {
            Level = level;
            Seconds = seconds;
        }

        public bool Level { get; }
        public double Seconds { get; }
    }
}
