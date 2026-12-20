//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 general DMA (GDMA, AHB): 3 RX ("in") and 3 TX ("out") channels with linked-list descriptors.
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/gdma_reg.h, gdma_struct.h
//     IN_INT_RAW/ST/ENA/CLR_CHn 0x00 + 0x10 n, OUT_INT_RAW/ST/ENA/CLR_CHn 0x30 + 0x10 n, MISC_CONF 0x64, DATE 0x68
//     channel n, base 0xC0 n: IN_CONF0 0x70 (IN_RST 0, MEM_TRANS_EN 4), IN_LINK 0x80 (ADDR 19:0, STOP 21, START 22,
//     RESTART 23), IN_SUC_EOF_DES_ADDR 0x88, IN_DSCR 0x90, IN_PERI_SEL 0xA0;
//     OUT_CONF0 0xD0 (OUT_RST 0, OUT_AUTO_WRBACK 2), OUT_LINK 0xE0 (ADDR 19:0, STOP 20, START 21, RESTART 22),
//     IN_CONF1 0x74 / OUT_CONF1 0xD4 (CHECK_OWNER 12), OUT_EOF_DES_ADDR 0xE8, OUT_EOF_BFR_DES_ADDR 0xEC, OUT_DSCR 0xF0, OUT_PERI_SEL 0x100
//     IN interrupts: DONE 0, SUC_EOF 1, ERR_EOF 2, DSCR_ERR 3, DSCR_EMPTY 4; OUT: DONE 0, EOF 1, DSCR_ERR 2, TOTAL_EOF 3
//   ESP-IDF v5.3.1 components/hal/include/hal/dma_types.h: descriptor = dw0 (SIZE 11:0, LENGTH 23:12, ERR_EOF 28,
//     SUC_EOF 30, OWNER 31 = DMA), buffer address, next descriptor address (0 = last)
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/gdma_channel.h: peripheral ids (SPI2 0, UHCI0 2, I2S0 3,
//     AES 6, SHA 7, ADC 8, PARLIO 9)
//
// The 20-bit link address is an offset in the HP SRAM (0x4080_0000). Peripherals move data with ReadFromMemory
// (TX: walk the out descriptors) and WriteToMemory (RX: fill the in descriptors). With MEM_TRANS_EN the in channel
// receives what its out channel sends (memory to memory, esp_async_memcpy). Transfers complete at once.
// The OWNER bit of a descriptor is only checked when CHECK_OWNER is set (I2S reuses its circular list as is).
// Not modeled: priorities, weights, ETM, burst options, FIFO status. IRQ sources 66..68 (in), 69..71 (out).
//
using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.DMA
{
    public class ESP32C6_Gdma : IDoubleWordPeripheral, IKnownSize, INumberedGPIOOutput
    {
        public ESP32C6_Gdma(IMachine machine)
        {
            this.machine = machine;
            var irqs = new Dictionary<int, IGPIO>();
            for(var i = 0; i < 2 * ChannelCount; i++)
            {
                irqs[i] = new GPIO();
            }
            Connections = irqs;
            Reset();
        }

        /// <summary>
        /// TX path: reads up to maxBytes from the out channel bound to the peripheral. Stops after a descriptor with
        /// SUC_EOF (end of frame). Returns the bytes read; eof tells whether the frame ended.
        /// </summary>
        public byte[] ReadFromMemory(int peripheral, int maxBytes, out bool eof)
        {
            eof = false;
            var ch = FindChannel(outPeripheral, outRunning, peripheral);
            if(ch < 0)
            {
                this.Log(LogLevel.Warning, "no running out channel for peripheral {0}", peripheral);
                return new byte[0];
            }
            return ReadOut(ch, maxBytes, out eof);
        }

        /// <summary>Whether a running out (TX) or in (RX) channel is bound to the peripheral.</summary>
        public bool IsRunning(int peripheral, bool output)
        {
            return output ? FindChannel(outPeripheral, outRunning, peripheral) >= 0
                : FindChannel(inPeripheral, inRunning, peripheral) >= 0;
        }

        /// <summary>RX path: writes bytes into the in channel bound to the peripheral; eof closes the frame.</summary>
        public void WriteToMemory(int peripheral, byte[] data, bool eof)
        {
            var ch = FindChannel(inPeripheral, inRunning, peripheral);
            if(ch < 0)
            {
                this.Log(LogLevel.Warning, "no running in channel for peripheral {0}", peripheral);
                return;
            }
            WriteIn(ch, data, eof);
        }

        public uint ReadDoubleWord(long offset)
        {
            if(offset < 0x60)
            {
                var isOut = offset >= 0x30;
                var ch = (int)((isOut ? offset - 0x30 : offset) / 0x10);
                var raw = isOut ? outIntRaw : inIntRaw;
                var ena = isOut ? outIntEna : inIntEna;
                switch(offset % 0x10)
                {
                case 0x0: return raw[ch];
                case 0x4: return raw[ch] & ena[ch];
                case 0x8: return ena[ch];
                default: return 0;
                }
            }
            if(TryChannelRegister(offset, out var c, out var reg))
            {
                switch(reg)
                {
                case 0x70 - 0x70: return inConf0[c] & ~1u;
                case 0xD0 - 0x70: return outConf0[c] & ~1u;
                case 0x80 - 0x70: return inLink[c] & 0xFFFFF;
                case 0x88 - 0x70: return inSucEofDescriptor[c];
                case 0x90 - 0x70: return (uint)inDescriptor[c];
                case 0xA0 - 0x70: return (uint)inPeripheral[c];
                case 0xE0 - 0x70: return outLink[c] & 0xFFFFF;
                case 0xE8 - 0x70: return outEofDescriptor[c];
                case 0xEC - 0x70: return outEofBufferDescriptor[c];
                case 0xF0 - 0x70: return (uint)outDescriptor[c];
                case 0x100 - 0x70: return (uint)outPeripheral[c];
                }
            }
            return offset == Date ? 0x2202250u : registers.TryGetValue(offset, out var v) ? v : 0;
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset < 0x60)
            {
                var isOut = offset >= 0x30;
                var ch = (int)((isOut ? offset - 0x30 : offset) / 0x10);
                var raw = isOut ? outIntRaw : inIntRaw;
                var ena = isOut ? outIntEna : inIntEna;
                switch(offset % 0x10)
                {
                case 0x8: ena[ch] = value; break;
                case 0xC: raw[ch] &= ~value; break;
                }
                UpdateInterrupts();
                return;
            }
            if(TryChannelRegister(offset, out var c, out var reg))
            {
                switch(reg)
                {
                case 0x70 - 0x70:
                    inConf0[c] = value;
                    if((value & 1) != 0)
                    {
                        inRunning[c] = false;
                    }
                    return;
                case 0x80 - 0x70:
                    inLink[c] = value & 0xFFFFF;
                    if((value & InStop) != 0)
                    {
                        inRunning[c] = false;
                    }
                    if((value & (InStart | InRestart)) != 0)
                    {
                        if((value & InStart) != 0)
                        {
                            inDescriptor[c] = Address(value);
                        }
                        inRunning[c] = true;
                        TryMemoryToMemory(c);
                    }
                    return;
                case 0xA0 - 0x70:
                    inPeripheral[c] = (int)(value & 0x3F);
                    return;
                case 0xD0 - 0x70:
                    outConf0[c] = value;
                    if((value & 1) != 0)
                    {
                        outRunning[c] = false;
                    }
                    return;
                case 0xE0 - 0x70:
                    outLink[c] = value & 0xFFFFF;
                    if((value & OutStop) != 0)
                    {
                        outRunning[c] = false;
                    }
                    if((value & (OutStart | OutRestart)) != 0)
                    {
                        if((value & OutStart) != 0)
                        {
                            outDescriptor[c] = Address(value);
                        }
                        outRunning[c] = true;
                        TryMemoryToMemory(c);
                    }
                    return;
                case 0x100 - 0x70:
                    outPeripheral[c] = (int)(value & 0x3F);
                    return;
                }
            }
            registers[offset] = value;
        }

        public void Reset()
        {
            registers.Clear();
            for(var c = 0; c < ChannelCount; c++)
            {
                inIntRaw[c] = inIntEna[c] = outIntRaw[c] = outIntEna[c] = 0;
                inConf0[c] = outConf0[c] = inLink[c] = outLink[c] = 0;
                inDescriptor[c] = outDescriptor[c] = inSucEofDescriptor[c] = outEofDescriptor[c] = outEofBufferDescriptor[c] = 0;
                inPeripheral[c] = outPeripheral[c] = NoPeripheral;
                inRunning[c] = outRunning[c] = false;
            }
            UpdateInterrupts();
        }

        public long Size => 0x1000;

        /// <summary>0..2: in channel interrupts, 3..5: out channel interrupts.</summary>
        public IReadOnlyDictionary<int, IGPIO> Connections { get; }

        private static bool TryChannelRegister(long offset, out int channel, out long register)
        {
            channel = (int)((offset - 0x70) / 0xC0);
            register = (offset - 0x70) % 0xC0;
            return offset >= 0x70 && channel < ChannelCount;
        }

        private static ulong Address(uint link) => SramBase | (link & 0xFFFFF);

        private byte[] ReadOut(int ch, int maxBytes, out bool eof)
        {
            eof = false;
            var data = new List<byte>();
            var bus = machine.GetSystemBus(this);
            while(outDescriptor[ch] != 0 && data.Count < maxBytes)
            {
                var d = outDescriptor[ch];
                var dw0 = bus.ReadDoubleWord(d);
                if((dw0 & Owner) == 0 && CheckOwner(OutConf1, ch))
                {
                    outIntRaw[ch] |= OutDscrErr;
                    this.Log(LogLevel.Warning, "out channel {0}: descriptor 0x{1:X8} owned by the CPU", ch, d);
                    break;
                }
                var length = (int)((dw0 >> 12) & 0xFFF);
                var buffer = bus.ReadDoubleWord(d + 4);
                data.AddRange(bus.ReadBytes(buffer, length));
                if((outConf0[ch] & OutAutoWriteBack) != 0)
                {
                    bus.WriteDoubleWord(d, dw0 & ~Owner);
                }
                outIntRaw[ch] |= OutDone;
                outEofBufferDescriptor[ch] = (uint)d;
                outDescriptor[ch] = bus.ReadDoubleWord(d + 8);
                if((dw0 & SucEof) != 0)
                {
                    outEofDescriptor[ch] = (uint)d;
                    outIntRaw[ch] |= OutEof;
                    eof = true;
                    break;
                }
            }
            if(outDescriptor[ch] == 0)
            {
                outIntRaw[ch] |= OutTotalEof;
                outRunning[ch] = false;
            }
            UpdateInterrupts();
            return data.ToArray();
        }

        private void WriteIn(int ch, byte[] data, bool eof)
        {
            var bus = machine.GetSystemBus(this);
            var position = 0;
            while(true)
            {
                var d = inDescriptor[ch];
                if(d == 0)
                {
                    inIntRaw[ch] |= InDscrEmpty;
                    this.Log(LogLevel.Warning, "in channel {0}: out of descriptors, {1} bytes dropped", ch, data.Length - position);
                    break;
                }
                var dw0 = bus.ReadDoubleWord(d);
                if((dw0 & Owner) == 0 && CheckOwner(InConf1, ch))
                {
                    inIntRaw[ch] |= InDscrErr;
                    this.Log(LogLevel.Warning, "in channel {0}: descriptor 0x{1:X8} owned by the CPU", ch, d);
                    break;
                }
                var size = (int)(dw0 & 0xFFF);
                var count = Math.Min(size, data.Length - position);
                var buffer = bus.ReadDoubleWord(d + 4);
                if(count > 0)
                {
                    var chunk = new byte[count];
                    Array.Copy(data, position, chunk, 0, count);
                    bus.WriteBytes(chunk, buffer);
                }
                position += count;
                var last = position >= data.Length;
                var full = count == size;
                if(!full && !(last && eof))
                {
                    break;      // descriptor partly filled, wait for more data
                }
                dw0 = (dw0 & ~(0xFFFu << 12) & ~Owner) | ((uint)count << 12);
                if(last && eof)
                {
                    dw0 |= SucEof;
                }
                bus.WriteDoubleWord(d, dw0);
                inIntRaw[ch] |= InDone;
                inDescriptor[ch] = bus.ReadDoubleWord(d + 8);
                if(last && eof)
                {
                    inSucEofDescriptor[ch] = (uint)d;
                    inIntRaw[ch] |= InSucEof;
                    break;
                }
                if(last)
                {
                    break;
                }
            }
            UpdateInterrupts();
        }

        private void TryMemoryToMemory(int ch)
        {
            if((inConf0[ch] & MemTransEnable) == 0 || !inRunning[ch] || !outRunning[ch])
            {
                return;
            }
            var data = ReadOut(ch, int.MaxValue, out var eof);
            WriteIn(ch, data, true);
        }

        private bool CheckOwner(long conf1, int ch)
        {
            return registers.TryGetValue(conf1 + 0xC0 * ch, out var v) && (v & CheckOwnerBit) != 0;
        }

        private int FindChannel(int[] peripherals, bool[] running, int peripheral)
        {
            for(var c = 0; c < ChannelCount; c++)
            {
                if(peripherals[c] == peripheral && running[c])
                {
                    return c;
                }
            }
            return -1;
        }

        private void UpdateInterrupts()
        {
            for(var c = 0; c < ChannelCount; c++)
            {
                Connections[c].Set((inIntRaw[c] & inIntEna[c]) != 0);
                Connections[ChannelCount + c].Set((outIntRaw[c] & outIntEna[c]) != 0);
            }
        }

        private readonly IMachine machine;

        private readonly Dictionary<long, uint> registers = new Dictionary<long, uint>();

        private readonly uint[] inIntRaw = new uint[ChannelCount], inIntEna = new uint[ChannelCount];

        private readonly uint[] outIntRaw = new uint[ChannelCount], outIntEna = new uint[ChannelCount];

        private readonly uint[] inConf0 = new uint[ChannelCount], outConf0 = new uint[ChannelCount];

        private readonly uint[] inLink = new uint[ChannelCount], outLink = new uint[ChannelCount];

        private readonly ulong[] inDescriptor = new ulong[ChannelCount], outDescriptor = new ulong[ChannelCount];

        private readonly uint[] inSucEofDescriptor = new uint[ChannelCount];

        private readonly uint[] outEofDescriptor = new uint[ChannelCount], outEofBufferDescriptor = new uint[ChannelCount];

        private readonly int[] inPeripheral = new int[ChannelCount], outPeripheral = new int[ChannelCount];

        private readonly bool[] inRunning = new bool[ChannelCount], outRunning = new bool[ChannelCount];

        private const int ChannelCount = 3;

        private const int NoPeripheral = 0x3F;

        private const long Date = 0x68;

        private const ulong SramBase = 0x40800000;

        private const uint Owner = 1u << 31, SucEof = 1u << 30;

        private const uint InStop = 1u << 21, InStart = 1u << 22, InRestart = 1u << 23;

        private const uint OutStop = 1u << 20, OutStart = 1u << 21, OutRestart = 1u << 22;

        private const long InConf1 = 0x74, OutConf1 = 0xD4;

        private const uint CheckOwnerBit = 1u << 12;

        private const uint MemTransEnable = 1u << 4, OutAutoWriteBack = 1u << 2;

        private const uint InDone = 1u << 0, InSucEof = 1u << 1, InDscrErr = 1u << 3, InDscrEmpty = 1u << 4;

        private const uint OutDone = 1u << 0, OutEof = 1u << 1, OutDscrErr = 1u << 2, OutTotalEof = 1u << 3;
    }
}
