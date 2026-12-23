//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 I2S controller (I2S0): one TX and one RX unit fed by GDMA, standard/TDM framing on the bus.
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/i2s_reg.h
//     INT_RAW/ST/ENA/CLR 0x0C..0x18 (RX_DONE 0, TX_DONE 1, RX_HUNG 2, TX_HUNG 3), RX_CONF 0x20 / TX_CONF 0x24
//     (RESET 0, FIFO_RESET 1, START 2, MONO 5, UPDATE 8, TX SIG_LOOPBACK 27), RX_CONF1 0x28 / TX_CONF1 0x2C
//     (BCK_DIV_NUM 12:7, BITS_MOD 17:13, TDM_CHAN_BITS 28:24), RX_TDM_CTRL 0x50 / TX_TDM_CTRL 0x54
//     (CHANn_EN 15:0, TOT_CHAN_NUM 19:16), RXEOF_NUM 0x64, STATE 0x6C (TX_IDLE 0), DATE 0x80
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/pcr_reg.h: PCR_I2S_TX_CLKM_CONF 0x70 / RX 0x78
//     (DIV_NUM 19:12, CLKM_SEL 21:20: 0 XTAL, 1 PLL240, 2 PLL160, 3 external), PCR_I2S_TX_CLKM_DIV_CONF 0x74 / RX 0x7C
//     (Z 8:0, Y 17:9, X 26:18, YN1 27)
//   ESP-IDF v5.3.1 components/hal/esp32c6/include/hal/i2s_ll.h (i2s_ll_tx_set_mclk: fractional divider encoding)
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/gpio_sig_map.h: I2SO_SD_OUT 15, I2SI_SD_IN 15
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/gdma_channel.h: GDMA peripheral I2S0 = 3
//
// Once started, the TX unit takes one DMA frame (one descriptor of the driver ring) at a time, at the bit clock
// rate: bclk = sclk / (DIV_NUM + fraction) / (BCK_DIV_NUM + 1), one data line, so bclk / 8 bytes per second.
// What it sends can be recorded into a WAV file (StartRecording). The RX unit receives:
//   - the TX data when the GPIO matrix routes the I2SI_SD input from the pin driven by I2SO_SD (loopback),
//   - otherwise the bytes queued with FeedInput / LoadInput (a raw or WAV file), then silence.
// It closes a DMA frame every RXEOF_NUM bytes. Not modeled: PDM, the pins (BCK, WS, SD levels), slave mode,
// the I2S interrupts (the driver works on the GDMA ones). IRQ source 41.
//
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Antmicro.Migrant;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.DMA;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Sound
{
    public class ESP32C6_I2s : IDoubleWordPeripheral, IKnownSize
    {
        public ESP32C6_I2s(IMachine machine, ESP32C6_Gdma dma, ESP32C6_GPIO gpio, ulong pcrAddress = 0x60096000)
        {
            this.machine = machine;
            this.dma = dma;
            this.gpio = gpio;
            this.pcrAddress = pcrAddress;
            Reset();
        }

        /// <summary>Records what the TX unit sends into a WAV file (PCM, rate and slots from the registers).</summary>
        public void StartRecording(string path)
        {
            StopRecording();
            recording = new FileStream(path, FileMode.Create, FileAccess.Write);
            recordedBytes = 0;
            WriteWavHeader();
        }

        public void StopRecording()
        {
            if(recording == null)
            {
                return;
            }
            WriteWavHeader();
            recording.Dispose();
            recording = null;
        }

        /// <summary>Queues bytes (DMA layout) for the RX unit.</summary>
        public void FeedInput(byte[] data)
        {
            foreach(var b in data)
            {
                rxInput.Enqueue(b);
            }
        }

        /// <summary>Queues a file for the RX unit: a WAV file (data chunk) or raw bytes.</summary>
        public void LoadInput(string path)
        {
            var bytes = File.ReadAllBytes(path);
            FeedInput(WavData(bytes));
        }

        public uint ReadDoubleWord(long offset)
        {
            switch(offset)
            {
            case IntSt: return Reg(IntRaw) & Reg(IntEna);
            case RxConf: return Reg(RxConf) & ~ConfUpdate;
            case TxConf: return Reg(TxConf) & ~ConfUpdate;
            case State: return txRunning ? 0u : 1u;
            case Date: return 0x2201260;
            default: return Reg(offset);
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            switch(offset)
            {
            case IntClr:
                registers[IntRaw] = Reg(IntRaw) & ~value;
                break;
            case TxConf:
                registers[offset] = value;
                SetTx((value & ConfStart) != 0 && (value & ConfReset) == 0);
                break;
            case RxConf:
                registers[offset] = value;
                SetRx((value & ConfStart) != 0 && (value & ConfReset) == 0);
                break;
            default:
                registers[offset] = value;
                break;
            }
            IRQ.Set((Reg(IntRaw) & Reg(IntEna)) != 0);
        }

        public void Reset()
        {
            registers.Clear();
            registers[RxConf] = 0x9600;
            registers[TxConf] = 0xF200;
            registers[RxConf1] = registers[TxConf1] = 0x2F3DE300;
            registers[RxTdmCtrl] = registers[TxTdmCtrl] = 0x1FFFF;
            registers[RxEofNum] = 0x40;
            txRunning = rxRunning = false;
            txGeneration++;
            rxGeneration++;
            rxInput.Clear();
            rxFrameFill = 0;
            TxBytes = RxBytes = 0;
            IRQ.Unset();
        }

        public long Size => 0x1000;

        public GPIO IRQ { get; } = new GPIO();

        /// <summary>Bytes sent by the TX unit since reset.</summary>
        public ulong TxBytes { get; private set; }

        /// <summary>Bytes received by the RX unit since reset.</summary>
        public ulong RxBytes { get; private set; }

        /// <summary>Frequency of the external I2S_MCLK_IN clock (CLKM_SEL = 3).</summary>
        public double ExternalClockHz { get; set; }

        public double TxBitClock => BitClock(true);

        public double RxBitClock => BitClock(false);

        /// <summary>TX sample rate (frames per second) from the clock and slot configuration.</summary>
        public double TxSampleRate => TxBitClock / (SlotBits(true) * SlotCount(true));

        public double RxSampleRate => RxBitClock / (SlotBits(false) * SlotCount(false));

        /// <summary>Whether the RX unit gets the TX data (I2SI_SD routed from the I2SO_SD pin).</summary>
        public bool Loopback
        {
            get
            {
                var pin = gpio.GetInputPin(SdInSignal);
                return pin >= 0 && gpio.GetOutputSignal(pin) == SdOutSignal;
            }
        }

        private static byte[] WavData(byte[] file)
        {
            if(file.Length < 12 || file[0] != 'R' || file[1] != 'I' || file[2] != 'F' || file[3] != 'F')
            {
                return file;
            }
            var position = 12;
            while(position + 8 <= file.Length)
            {
                var size = BitConverter.ToInt32(file, position + 4);
                if(file[position] == 'd' && file[position + 1] == 'a' && file[position + 2] == 't' && file[position + 3] == 'a')
                {
                    return file.Skip(position + 8).Take(Math.Min(size, file.Length - position - 8)).ToArray();
                }
                position += 8 + size + (size & 1);
            }
            return new byte[0];
        }

        private void SetTx(bool start)
        {
            if(start == txRunning)
            {
                return;
            }
            txRunning = start;
            txGeneration++;
            if(start)
            {
                this.Log(LogLevel.Debug, "TX start: bclk {0} Hz, {1} Hz x {2} slots of {3} bits",
                    TxBitClock, TxSampleRate, SlotCount(true), SlotBits(true));
                TxTick(txGeneration);
            }
        }

        private void SetRx(bool start)
        {
            if(start == rxRunning)
            {
                return;
            }
            rxRunning = start;
            rxGeneration++;
            if(start)
            {
                rxFrameFill = 0;
                RxTick(rxGeneration);
            }
        }

        private void TxTick(ulong generation)
        {
            if(!txRunning || generation != txGeneration)
            {
                return;
            }
            var rate = ByteRate(true);
            if(rate <= 0)
            {
                this.Log(LogLevel.Warning, "TX started without a bit clock");
                return;
            }
            byte[] data;
            if(dma.IsRunning(DmaPeripheral, true))
            {
                data = dma.ReadFromMemory(DmaPeripheral, MaxFrame, out var _);
            }
            else
            {
                data = new byte[0];
            }
            if(data.Length == 0)
            {
                data = new byte[UnderflowChunk];      // nothing to send: the line stays low
            }
            TxBytes += (ulong)data.Length;
            Record(data);
            if(Loopback && rxRunning)
            {
                Receive(data);
            }
            machine.ScheduleAction(TimeInterval.FromSeconds(data.Length / rate), _ => TxTick(generation));
        }

        private void RxTick(ulong generation)
        {
            if(!rxRunning || generation != rxGeneration)
            {
                return;
            }
            var rate = ByteRate(false);
            if(rate <= 0)
            {
                this.Log(LogLevel.Warning, "RX started without a bit clock");
                return;
            }
            var size = (int)Math.Max(4, Math.Min(MaxFrame, EofNum));
            if(!(Loopback && txRunning))
            {
                var data = new byte[size];
                for(var i = 0; i < size && rxInput.Count > 0; i++)
                {
                    data[i] = rxInput.Dequeue();
                }
                Receive(data);
            }
            machine.ScheduleAction(TimeInterval.FromSeconds(size / rate), _ => RxTick(generation));
        }

        private void Receive(byte[] data)
        {
            if(!dma.IsRunning(DmaPeripheral, false))
            {
                return;
            }
            var position = 0;
            while(position < data.Length)
            {
                var count = (int)Math.Min(data.Length - position, EofNum - rxFrameFill);
                var chunk = new byte[count];
                Array.Copy(data, position, chunk, 0, count);
                position += count;
                rxFrameFill += count;
                var eof = rxFrameFill >= EofNum;
                if(eof)
                {
                    rxFrameFill = 0;
                }
                dma.WriteToMemory(DmaPeripheral, chunk, eof);
                RxBytes += (ulong)count;
            }
        }

        private double ByteRate(bool tx)
        {
            var activeSlots = ActiveSlots(tx);
            return BitClock(tx) / 8 * activeSlots / SlotCount(tx) * DataBytes(tx) * 8 / SlotBits(tx);
        }

        private double BitClock(bool tx)
        {
            var clkm = machine.GetSystemBus(this).ReadDoubleWord(pcrAddress + (tx ? PcrTxClkm : PcrRxClkm));
            var divConf = machine.GetSystemBus(this).ReadDoubleWord(pcrAddress + (tx ? PcrTxClkm : PcrRxClkm) + 4);
            double source;
            switch((clkm >> 20) & 3)
            {
            case 0: source = 40e6; break;
            case 1: source = 240e6; break;
            case 2: source = 160e6; break;
            default: source = ExternalClockHz; break;
            }
            var integer = (clkm >> 12) & 0xFF;
            if(integer == 0)
            {
                return 0;
            }
            // Fraction numerator / denominator from the X, Y, Z, YN1 coefficients (i2s_ll_tx_set_mclk)
            var z = divConf & 0x1FF;
            var y = (divConf >> 9) & 0x1FF;
            var x = (divConf >> 18) & 0x1FF;
            var yn1 = (divConf >> 27) & 1;
            double fraction = 0;
            if(z != 0)
            {
                var denominator = (x + 1.0) * z + y;
                var numerator = yn1 != 0 ? denominator - z : z;
                fraction = numerator / denominator;
            }
            var mclk = source / (integer + fraction);
            var bck = ((Reg(tx ? TxConf1 : RxConf1) >> 7) & 0x3F) + 1;
            return mclk / bck;
        }

        private int SlotBits(bool tx) => (int)((Reg(tx ? TxConf1 : RxConf1) >> 24) & 0x1F) + 1;

        private int SlotCount(bool tx) => (int)((Reg(tx ? TxTdmCtrl : RxTdmCtrl) >> 16) & 0xF) + 1;

        private int DataBytes(bool tx) => ((int)((Reg(tx ? TxConf1 : RxConf1) >> 13) & 0x1F) + 8) / 8;

        // Slots carried by DMA: mono sends one slot on both sides, otherwise the enabled slots
        private int ActiveSlots(bool tx)
        {
            if(tx && (Reg(TxConf) & ConfMono) != 0)
            {
                return 1;
            }
            var mask = Reg(tx ? TxTdmCtrl : RxTdmCtrl) & ((1u << SlotCount(tx)) - 1);
            var count = 0;
            for(; mask != 0; mask &= mask - 1)
            {
                count++;
            }
            return Math.Max(1, count);
        }

        private void Record(byte[] data)
        {
            if(recording == null)
            {
                return;
            }
            recording.Write(data, 0, data.Length);
            recordedBytes += data.Length;
            WriteWavHeader();
        }

        private void WriteWavHeader()
        {
            var channels = ActiveSlots(true);
            var bytes = DataBytes(true);
            var rate = (int)Math.Round(TxSampleRate > 0 && !double.IsInfinity(TxSampleRate) ? TxSampleRate : 0);
            var header = new List<byte>();
            void Add(uint v, int n) { for(var i = 0; i < n; i++) header.Add((byte)(v >> (8 * i))); }
            void Text(string s) { header.AddRange(s.Select(c => (byte)c)); }
            Text("RIFF"); Add((uint)(36 + recordedBytes), 4); Text("WAVE");
            Text("fmt "); Add(16, 4); Add(1, 2); Add((uint)channels, 2); Add((uint)rate, 4);
            Add((uint)(rate * channels * bytes), 4); Add((uint)(channels * bytes), 2); Add((uint)(8 * bytes), 2);
            Text("data"); Add((uint)recordedBytes, 4);
            var end = recording.Position;
            recording.Seek(0, SeekOrigin.Begin);
            recording.Write(header.ToArray(), 0, header.Count);
            recording.Seek(Math.Max(end, header.Count), SeekOrigin.Begin);
            recording.Flush();
        }

        private uint Reg(long offset) => registers.TryGetValue(offset, out var v) ? v : 0;

        private long EofNum => Math.Max(1, Reg(RxEofNum) & 0xFFF);

        private bool txRunning, rxRunning;

        private ulong txGeneration, rxGeneration;

        private long rxFrameFill;

        [Transient]
        private FileStream recording;

        private long recordedBytes;

        private readonly IMachine machine;

        private readonly ESP32C6_Gdma dma;

        private readonly ESP32C6_GPIO gpio;

        private readonly ulong pcrAddress;

        private readonly Dictionary<long, uint> registers = new Dictionary<long, uint>();

        private readonly Queue<byte> rxInput = new Queue<byte>();

        private const int DmaPeripheral = 3, SdOutSignal = 15, SdInSignal = 15;

        private const int MaxFrame = 4092, UnderflowChunk = 64;

        private const long IntRaw = 0x0C, IntSt = 0x10, IntEna = 0x14, IntClr = 0x18, RxConf = 0x20, TxConf = 0x24,
            RxConf1 = 0x28, TxConf1 = 0x2C, RxTdmCtrl = 0x50, TxTdmCtrl = 0x54, RxEofNum = 0x64, State = 0x6C, Date = 0x80;

        private const ulong PcrTxClkm = 0x70, PcrRxClkm = 0x78;

        private const uint ConfReset = 1u << 0, ConfStart = 1u << 2, ConfMono = 1u << 5, ConfUpdate = 1u << 8;
    }
}
