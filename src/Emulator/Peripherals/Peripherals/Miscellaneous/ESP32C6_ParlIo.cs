//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 parallel IO (PARL_IO): one TX and one RX unit, 1..16 data lines, fed by GDMA.
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/parl_io_reg.h
//     RX_CFG0 0x00 (EOF_GEN_SEL 0, RX_START 1, DATA_BYTELEN 17:2, SW_EN 18, SMP_MODE_SEL 25:24: 0 level, 1 pulse,
//     2 soft, BUS_WID_SEL 30:28), RX_CFG1 0x04, TX_CFG0 0x08 (BYTELEN 17:2, TX_START 19, HW_VALID_EN 20,
//     BUS_WID_SEL 29:27: 0 = 16 .. 4 = 1 line), TX_CFG1 0x0C (IDLE_VALUE 31:16), ST 0x10 (TX_READY 31),
//     INT_ENA/RAW/ST/CLR 0x14..0x20 (TX_FIFO_REMPTY 0, RX_FIFO_WFULL 1, TX_EOF 2), CLK 0x120, VERSION 0x3FC
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/pcr_reg.h: PCR_PARL_CLK_RX_CONF 0xA8 / TX 0xAC
//     (DIV_NUM 15:0, SEL 17:16: 0 XTAL, 1 PLL240, 2 RC_FAST, 3 external)
//   ESP-IDF v5.3.1 components/hal/esp32c6/include/hal/parlio_ll.h
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/gpio_sig_map.h: PARL_TX_DATAn_OUT / PARL_RX_DATAn_IN 47 + n
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/gdma_channel.h: GDMA peripheral PARLIO = 9
//
// TX_START sends BYTELEN bytes taken from DMA, at (data lines) bits per clock: the transfer lasts
// bytes * 8 / lines / f_clk, then TX_EOF is raised. The RX unit receives what TX sends when the GPIO matrix routes
// PARL_RX_DATA0 from the pin driven by PARL_TX_DATA0 (loopback), or the bytes queued with FeedInput. It runs while
// RX_START is set (soft mode: also SW_EN), and closes a DMA frame every DATA_BYTELEN bytes (EOF_GEN_SEL = 0) or
// at the end of each TX burst (EOF_GEN_SEL = 1, enable signal going inactive). Data is moved as bytes: both units
// must use the same bus width and bit order. Not modeled: pin levels, RX timeout, pulse delimiters, clock gating.
// IRQ source 63.
//
using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.DMA;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public class ESP32C6_ParlIo : IDoubleWordPeripheral, IKnownSize
    {
        public ESP32C6_ParlIo(IMachine machine, ESP32C6_Gdma dma, ESP32C6_GPIO gpio, ulong pcrAddress = 0x60096000)
        {
            this.machine = machine;
            this.dma = dma;
            this.gpio = gpio;
            this.pcrAddress = pcrAddress;
            Reset();
        }

        /// <summary>Queues bytes (DMA layout) for the RX unit.</summary>
        public void FeedInput(byte[] data)
        {
            foreach(var b in data)
            {
                rxInput.Enqueue(b);
            }
            if(RxRunning && rxInput.Count > 0)
            {
                Receive(DrainInput(), false);
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            switch(offset)
            {
            case RxCfg1: return Reg(RxCfg1) & ~RxRegUpdate;
            case St: return txBusy ? 0u : TxReady;
            case IntSt: return Reg(IntRaw) & Reg(IntEna);
            case Version: return 0x2202140;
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
            case TxCfg0:
                var wasStarted = (Reg(TxCfg0) & TxStart) != 0;
                registers[offset] = value;
                if((value & TxFifoReset) != 0)
                {
                    txGeneration++;
                    txBusy = false;
                }
                if(!wasStarted && (value & TxStart) != 0)
                {
                    StartTx();
                }
                break;
            case RxCfg0:
                var wasRunning = RxRunning;
                registers[offset] = value;
                if((value & RxFifoReset) != 0)
                {
                    rxFrameFill = 0;
                }
                if(!wasRunning && RxRunning && rxInput.Count > 0)
                {
                    Receive(DrainInput(), false);
                }
                break;
            default:
                registers[offset] = value;
                break;
            }
            UpdateInterrupt();
        }

        public void Reset()
        {
            registers.Clear();
            registers[RxCfg1] = 0x0FFFF000 | (1u << 3);
            txBusy = false;
            txGeneration++;
            rxFrameFill = 0;
            rxInput.Clear();
            lastTransfer.Clear();
            TxBytes = RxBytes = TxTransactions = 0;
            IRQ.Unset();
        }

        public long Size => 0x1000;

        public GPIO IRQ { get; } = new GPIO();

        /// <summary>Bytes sent by the TX unit since reset.</summary>
        public ulong TxBytes { get; private set; }

        /// <summary>Bytes received by the RX unit since reset.</summary>
        public ulong RxBytes { get; private set; }

        /// <summary>Completed TX transactions since reset.</summary>
        public ulong TxTransactions { get; private set; }

        /// <summary>Frequency of an external clock on the clock input pin (clock source 3).</summary>
        public double ExternalClockHz { get; set; }

        public double TxClock => Clock(true);

        public int TxDataLines => Lines(Reg(TxCfg0) >> 27);

        public int RxDataLines => Lines(Reg(RxCfg0) >> 28);

        /// <summary>Last bytes sent by the TX unit (up to 4096), for tests.</summary>
        public byte[] LastTransfer => lastTransfer.ToArray();

        /// <summary>Whether the RX unit gets the TX data (PARL_RX_DATA0 routed from the PARL_TX_DATA0 pin).</summary>
        public bool Loopback
        {
            get
            {
                var pin = gpio.GetInputPin(DataSignal);
                return pin >= 0 && gpio.GetOutputSignal(pin) == DataSignal;
            }
        }

        private static int Lines(uint widthSelect)
        {
            var sel = (int)(widthSelect & 7);
            return sel <= 4 ? 16 >> sel : 1;
        }

        private void StartTx()
        {
            var length = (int)((Reg(TxCfg0) >> 2) & 0xFFFF);
            var clock = Clock(true);
            if(length == 0 || clock <= 0)
            {
                this.Log(LogLevel.Warning, "TX started with {0} bytes at {1} Hz", length, clock);
                return;
            }
            var data = dma.IsRunning(DmaPeripheral, true) ? dma.ReadFromMemory(DmaPeripheral, length, out var _) : new byte[0];
            if(data.Length < length)
            {
                this.Log(LogLevel.Warning, "TX: DMA gave {0} of {1} bytes", data.Length, length);
            }
            txBusy = true;
            var generation = ++txGeneration;
            var seconds = length * 8.0 / TxDataLines / clock;
            this.Log(LogLevel.Debug, "TX {0} bytes on {1} lines at {2} Hz: {3} us", length, TxDataLines, clock, seconds * 1e6);
            machine.ScheduleAction(TimeInterval.FromSeconds(seconds), _ =>
            {
                if(generation != txGeneration)
                {
                    return;
                }
                txBusy = false;
                TxBytes += (ulong)data.Length;
                TxTransactions++;
                lastTransfer.Clear();
                lastTransfer.AddRange(data.Length > 4096 ? new ArraySegment<byte>(data, 0, 4096) : new ArraySegment<byte>(data));
                if(Loopback && RxRunning)
                {
                    if(RxDataLines != TxDataLines)
                    {
                        this.Log(LogLevel.Warning, "loopback with {0} TX lines and {1} RX lines", TxDataLines, RxDataLines);
                    }
                    Receive(data, true);
                }
                registers[IntRaw] = Reg(IntRaw) | TxEof;
                UpdateInterrupt();
            });
        }

        // endOfBurst: the enable signal goes inactive after these bytes (end of a TX transfer)
        private void Receive(byte[] data, bool endOfBurst)
        {
            if(!dma.IsRunning(DmaPeripheral, false))
            {
                this.Log(LogLevel.Warning, "RX: no DMA, {0} bytes dropped", data.Length);
                return;
            }
            var byLength = (Reg(RxCfg0) & RxEofByEnable) == 0;
            var frame = (int)((Reg(RxCfg0) >> 2) & 0xFFFF);
            var position = 0;
            while(position < data.Length)
            {
                var count = data.Length - position;
                if(byLength && frame > 0)
                {
                    count = Math.Min(count, frame - rxFrameFill);
                }
                var chunk = new byte[count];
                Array.Copy(data, position, chunk, 0, count);
                position += count;
                rxFrameFill += count;
                var eof = byLength ? frame > 0 && rxFrameFill >= frame : endOfBurst && position == data.Length;
                if(eof)
                {
                    rxFrameFill = 0;
                }
                dma.WriteToMemory(DmaPeripheral, chunk, eof);
                RxBytes += (ulong)count;
            }
        }

        private byte[] DrainInput()
        {
            var data = rxInput.ToArray();
            rxInput.Clear();
            return data;
        }

        private double Clock(bool tx)
        {
            var conf = machine.GetSystemBus(this).ReadDoubleWord(pcrAddress + (tx ? PcrTxClk : PcrRxClk));
            double source;
            switch((conf >> 16) & 3)
            {
            case 0: source = 40e6; break;
            case 1: source = 240e6; break;
            case 2: source = 17.5e6; break;
            default: source = ExternalClockHz; break;
            }
            return source / ((conf & 0xFFFF) + 1);
        }

        private void UpdateInterrupt()
        {
            IRQ.Set((Reg(IntRaw) & Reg(IntEna)) != 0);
        }

        private uint Reg(long offset) => registers.TryGetValue(offset, out var v) ? v : 0;

        private bool RxRunning
        {
            get
            {
                var cfg = Reg(RxCfg0);
                var soft = ((cfg >> 24) & 3) == 2;
                return (cfg & RxStart) != 0 && (!soft || (cfg & RxSwEnable) != 0);
            }
        }

        private bool txBusy;

        private ulong txGeneration;

        private int rxFrameFill;

        private readonly IMachine machine;

        private readonly ESP32C6_Gdma dma;

        private readonly ESP32C6_GPIO gpio;

        private readonly ulong pcrAddress;

        private readonly Dictionary<long, uint> registers = new Dictionary<long, uint>();

        private readonly Queue<byte> rxInput = new Queue<byte>();

        private readonly List<byte> lastTransfer = new List<byte>();

        private const int DmaPeripheral = 9, DataSignal = 47;

        private const long RxCfg0 = 0x00, RxCfg1 = 0x04, TxCfg0 = 0x08, St = 0x10, IntEna = 0x14, IntRaw = 0x18,
            IntSt = 0x1C, IntClr = 0x20, Version = 0x3FC;

        private const ulong PcrRxClk = 0xA8, PcrTxClk = 0xAC;

        private const uint RxEofByEnable = 1u << 0, RxStart = 1u << 1, RxSwEnable = 1u << 18, RxFifoReset = 1u << 31;

        private const uint RxRegUpdate = 1u << 2;

        private const uint TxStart = 1u << 19, TxFifoReset = 1u << 30, TxReady = 1u << 31, TxEof = 1u << 2;
    }
}
