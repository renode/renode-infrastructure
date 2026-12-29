//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 TWAI controller (CAN 2.0, SJA1000 compatible), connected to a Renode CAN hub.
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/twai_reg.h
//     MODE 0x00 (RESET 0, LISTEN_ONLY 1, SELF_TEST 2, ACCEPTANCE_FILTER 3), CMD 0x04 (TX_REQUEST 0, ABORT_TX 1,
//     RELEASE_BUFFER 2, CLEAR_DATA_OVERRUN 3, SELF_RX_REQUEST 4), STATUS 0x08, INTERRUPT 0x0C, INTERRUPT_ENABLE 0x10,
//     BUS_TIMING_0/1 0x18/0x1C, ERR_WARNING_LIMIT 0x34, RX_ERR_CNT 0x38, TX_ERR_CNT 0x3C, DATA_0..12 0x40..0x70,
//     RX_MESSAGE_COUNTER 0x74, CLOCK_DIVIDER 0x7C
//   ESP-IDF v5.3.1 components/hal/esp32c6/include/hal/twai_ll.h: frame buffer layout (frame info, big-endian left
//     aligned identifier, data), acceptance code and mask in DATA_0..7 in reset mode, bus timing
//   SJA1000 data sheet (PeliCAN mode): acceptance filter, 64-byte receive FIFO, interrupt register clear on read
//
// Operating mode: writing DATA_0..12 fills the TX buffer, reading them returns the oldest frame of the RX FIFO.
// A transmission lasts the frame duration at the configured bit rate (no bit stuffing), then the frame goes to
// the hub, TX_COMPLETE and the TX interrupt are set. SELF_RX_REQUEST also receives the frame. Received frames pass
// the acceptance filter (single or dual) and are queued (64 bytes as on the chip); a full FIFO sets DATA_OVERRUN.
// Frames are always acknowledged: bus errors, arbitration, error counters and bus-off are not modeled (TEC, REC
// and the limit are stored). Listen-only mode receives but does not transmit. IRQ sources 46 (TWAI0), 47 (TWAI1).
//
using System;
using System.Collections.Generic;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.CAN;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.CAN
{
    public class ESP32C6_Twai : IDoubleWordPeripheral, IKnownSize, ICAN
    {
        public ESP32C6_Twai(IMachine machine, ulong clockHz = 40000000)
        {
            this.machine = machine;
            this.clockHz = clockHz;
            Reset();
        }

        public void OnFrameReceived(CANMessageFrame frame)
        {
            if(ResetMode || frame.FDFormat)
            {
                return;
            }
            Receive(frame);
            UpdateInterrupt();
        }

        public uint ReadDoubleWord(long offset)
        {
            if(offset >= Data0 && offset <= Data12)
            {
                var index = (int)(offset - Data0) / 4;
                if(ResetMode)
                {
                    return index < 8 ? filter[index] : 0u;
                }
                return rxFifo.Count > 0 && index < rxFifo.Peek().Length ? rxFifo.Peek()[index] : 0u;
            }
            switch(offset)
            {
            case Mode: return mode;
            case Status: return GetStatus();
            case Interrupt:
                var value = interrupts | (rxFifo.Count > 0 ? IntRx : 0);
                interrupts = 0;                 // all bits but RX are cleared on read
                UpdateInterrupt();
                return value;
            case InterruptEnable: return interruptEnable;
            case BusTiming0: return busTiming0;
            case BusTiming1: return busTiming1;
            case ErrWarningLimit: return errWarningLimit;
            case RxErrCnt: return rec;
            case TxErrCnt: return tec;
            case RxMessageCounter: return (uint)rxFifo.Count;
            case ClockDivider: return clockDivider;
            default: return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset >= Data0 && offset <= Data12)
            {
                var index = (int)(offset - Data0) / 4;
                if(ResetMode)
                {
                    if(index < 8)
                    {
                        filter[index] = (byte)value;
                    }
                }
                else
                {
                    txBuffer[index] = (byte)value;
                }
                return;
            }
            switch(offset)
            {
            case Mode:
                var enterReset = (value & ModeReset) != 0 && !ResetMode;
                mode = value & 0xF;
                if(enterReset)
                {
                    EnterResetMode();
                }
                break;
            case Command:
                HandleCommand(value);
                break;
            case InterruptEnable: interruptEnable = value & 0x1FF; break;
            case BusTiming0: if(ResetMode) { busTiming0 = value & 0xFFFF; } break;
            case BusTiming1: if(ResetMode) { busTiming1 = value & 0xFF; } break;
            case ErrWarningLimit: if(ResetMode) { errWarningLimit = value & 0xFF; } break;
            case RxErrCnt: if(ResetMode) { rec = value & 0xFF; } break;
            case TxErrCnt: if(ResetMode) { tec = value & 0xFF; } break;
            case ClockDivider: clockDivider = value & 0x1FF; break;
            }
            UpdateInterrupt();
        }

        public void Reset()
        {
            mode = ModeReset;
            interrupts = interruptEnable = 0;
            busTiming0 = busTiming1 = 0;
            errWarningLimit = 96;
            rec = tec = 0;
            clockDivider = 0;
            overrun = false;
            Array.Clear(filter, 0, filter.Length);
            Array.Clear(txBuffer, 0, txBuffer.Length);
            rxFifo.Clear();
            transmitting = false;
            lastTxComplete = true;
            txGeneration++;
            UpdateInterrupt();
        }

        public long Size => 0x1000;

        public GPIO IRQ { get; } = new GPIO();

        /// <summary>Frames sent to the bus since the start.</summary>
        public ulong FramesSent { get; private set; }

        /// <summary>Frames accepted by the filter since the start.</summary>
        public ulong FramesReceived { get; private set; }

        /// <summary>Bit rate from BUS_TIMING_0/1, in bit/s.</summary>
        public ulong BitRate
        {
            get
            {
                var brp = 2 * ((busTiming0 & 0x3FFF) + 1);
                var quanta = 1 + (busTiming1 & 0xF) + 1 + ((busTiming1 >> 4) & 0x7) + 1;
                return clockHz / (brp * quanta);
            }
        }

        public event Action<CANMessageFrame> FrameSent;

        private static byte[] EncodeRxFrame(CANMessageFrame frame)
        {
            var length = Math.Min(8, frame.Data?.Length ?? 0);
            var bytes = new List<byte> { (byte)(length | (frame.RemoteFrame ? 0x40 : 0) | (frame.ExtendedFormat ? 0x80 : 0)) };
            if(frame.ExtendedFormat)
            {
                var id = (frame.Id & 0x1FFFFFFF) << 3;
                bytes.AddRange(new[] { (byte)(id >> 24), (byte)(id >> 16), (byte)(id >> 8), (byte)id });
            }
            else
            {
                var id = (frame.Id & 0x7FF) << 5;
                bytes.AddRange(new[] { (byte)(id >> 8), (byte)id });
            }
            if(!frame.RemoteFrame && length > 0)
            {
                bytes.AddRange(frame.Data.Take(length));
            }
            return bytes.ToArray();
        }

        private void EnterResetMode()
        {
            // The receive buffer is cleared and a pending transmission is dropped
            rxFifo.Clear();
            overrun = false;
            if(transmitting)
            {
                transmitting = false;
                lastTxComplete = false;
                txGeneration++;
            }
        }

        private void HandleCommand(uint value)
        {
            if((value & CmdReleaseBuffer) != 0 && rxFifo.Count > 0)
            {
                rxFifo.Dequeue();
            }
            if((value & CmdClearOverrun) != 0)
            {
                overrun = false;
            }
            var request = value & (CmdTxRequest | CmdSelfRxRequest);
            if(request != 0)
            {
                // TX_REQUEST or SELF_RX_REQUEST with ABORT_TX is a single shot transmission
                StartTransmission((value & CmdSelfRxRequest) != 0);
            }
            else if((value & CmdAbortTx) != 0 && transmitting)
            {
                transmitting = false;
                lastTxComplete = false;
                txGeneration++;
                interrupts |= IntTx;
            }
        }

        private void StartTransmission(bool selfReception)
        {
            if(ResetMode || transmitting)
            {
                return;
            }
            if((mode & ModeListenOnly) != 0)
            {
                this.Log(LogLevel.Warning, "transmission requested in listen-only mode, ignored");
                return;
            }
            var frame = DecodeTxBuffer();
            transmitting = true;
            lastTxComplete = false;
            var generation = ++txGeneration;
            var bits = (frame.ExtendedFormat ? 67 : 47) + 8 * (frame.RemoteFrame ? 0 : frame.Data.Length);
            var rate = BitRate;
            var duration = rate > 0 ? TimeInterval.FromMicroseconds(Math.Max(1UL, (ulong)bits * 1000000UL / rate)) : TimeInterval.FromMicroseconds(1);
            machine.ScheduleAction(duration, _ =>
            {
                if(generation != txGeneration)
                {
                    return;
                }
                transmitting = false;
                lastTxComplete = true;
                FramesSent++;
                this.Log(LogLevel.Debug, "sent {0}", frame);
                FrameSent?.Invoke(frame);
                if(selfReception)
                {
                    Receive(frame);
                }
                interrupts |= IntTx;
                UpdateInterrupt();
            });
        }

        // TX buffer: frame info (DLC 3:0, RTR 6, extended 7), identifier left aligned and big-endian, data
        private CANMessageFrame DecodeTxBuffer()
        {
            var info = txBuffer[0];
            var extended = (info & 0x80) != 0;
            var remote = (info & 0x40) != 0;
            var length = Math.Min(8, info & 0xF);
            uint id;
            int dataStart;
            if(extended)
            {
                id = (uint)(txBuffer[1] << 24 | txBuffer[2] << 16 | txBuffer[3] << 8 | txBuffer[4]) >> 3;
                dataStart = 5;
            }
            else
            {
                id = (uint)(txBuffer[1] << 8 | txBuffer[2]) >> 5;
                dataStart = 3;
            }
            var data = remote ? new byte[0] : txBuffer.Skip(dataStart).Take(length).ToArray();
            return new CANMessageFrame(id, data, extended, remote);
        }

        private void Receive(CANMessageFrame frame)
        {
            if(!Accepted(frame))
            {
                return;
            }
            var bytes = EncodeRxFrame(frame);
            if(rxFifo.Sum(f => f.Length) + bytes.Length > FifoSize)
            {
                overrun = true;
                interrupts |= IntDataOverrun;
                this.Log(LogLevel.Warning, "RX FIFO full, frame 0x{0:X} lost", frame.Id);
                return;
            }
            rxFifo.Enqueue(bytes);
            FramesReceived++;
        }

        // ACR0..3 and AMR0..3 (mask bit set = don't care), compared most significant byte first
        private bool Accepted(CANMessageFrame frame)
        {
            var code = (uint)(filter[0] << 24 | filter[1] << 16 | filter[2] << 8 | filter[3]);
            var mask = (uint)(filter[4] << 24 | filter[5] << 16 | filter[6] << 8 | filter[7]);
            var rtr = frame.RemoteFrame ? 1u : 0u;
            var data = frame.Data ?? new byte[0];
            if((mode & ModeSingleFilter) != 0)
            {
                uint word, care;
                if(frame.ExtendedFormat)
                {
                    word = (frame.Id & 0x1FFFFFFF) << 3 | rtr << 2;
                    care = 0xFFFFFFFC;
                }
                else
                {
                    // ID 10..0, RTR, then the first two data bytes when present
                    word = (frame.Id & 0x7FF) << 21 | rtr << 20;
                    care = 0xFFF00000;
                    if(!frame.RemoteFrame && data.Length > 0)
                    {
                        word |= (uint)data[0] << 8;
                        care |= 0xFF00;
                    }
                    if(!frame.RemoteFrame && data.Length > 1)
                    {
                        word |= data[1];
                        care |= 0xFF;
                    }
                }
                return ((word ^ code) & ~mask & care) == 0;
            }
            if(frame.ExtendedFormat)
            {
                // Both filters compare ID 28..13
                var id = (frame.Id & 0x1FFFFFFF) >> 13;
                return ((id ^ (code >> 16)) & ~(mask >> 16) & 0xFFFF) == 0 || ((id ^ code) & ~mask & 0xFFFF) == 0;
            }
            // Filter 1: ACR0, ACR1, ACR3 low nibble (ID, RTR, first data byte); filter 2: ACR2, ACR3 high nibble
            var head = (frame.Id & 0x7FF) << 5 | rtr << 4;
            var care1 = 0xFFF0u;
            var word1 = head;
            if(!frame.RemoteFrame && data.Length > 0)
            {
                word1 |= (uint)data[0] >> 4;
                care1 |= 0xF;
            }
            var code1 = code >> 16;
            var mask1 = mask >> 16;
            var data1Ok = (care1 & 0xF) == 0 || (((uint)data[0] ^ ((code1 & 0xF) << 4 | (code & 0xF))) & ~((mask1 & 0xF) << 4 | (mask & 0xF)) & 0xFF) == 0;
            var filter1 = ((head ^ code1) & ~mask1 & 0xFFF0) == 0 && data1Ok;
            var code2 = (code & 0xFFF0) >> 4;
            var mask2 = (mask & 0xFFF0) >> 4;
            var filter2 = (((head >> 4) ^ code2) & ~mask2 & 0xFFF) == 0;
            return filter1 || filter2;
        }

        private uint GetStatus()
        {
            var status = 0u;
            status |= rxFifo.Count > 0 ? StatusRxBuffer : 0;
            status |= overrun ? StatusOverrun : 0;
            status |= !transmitting ? StatusTxBuffer : 0;
            status |= lastTxComplete ? StatusTxComplete : 0;
            status |= transmitting ? StatusTransmit : 0;
            return status;
        }

        private void UpdateInterrupt()
        {
            var pending = interrupts | (rxFifo.Count > 0 ? IntRx : 0);
            IRQ.Set((pending & interruptEnable) != 0);
        }

        private bool ResetMode => (mode & ModeReset) != 0;

        private uint mode, interrupts, interruptEnable, busTiming0, busTiming1, errWarningLimit, rec, tec, clockDivider;

        private bool overrun, transmitting, lastTxComplete;

        private int txGeneration;

        private readonly IMachine machine;

        private readonly ulong clockHz;

        private readonly byte[] filter = new byte[8];

        private readonly byte[] txBuffer = new byte[13];

        private readonly Queue<byte[]> rxFifo = new Queue<byte[]>();

        private const long Mode = 0x00, Command = 0x04, Status = 0x08, Interrupt = 0x0C, InterruptEnable = 0x10,
            BusTiming0 = 0x18, BusTiming1 = 0x1C, ErrWarningLimit = 0x34, RxErrCnt = 0x38, TxErrCnt = 0x3C,
            Data0 = 0x40, Data12 = 0x70, RxMessageCounter = 0x74, ClockDivider = 0x7C;

        private const uint ModeReset = 1u << 0, ModeListenOnly = 1u << 1, ModeSingleFilter = 1u << 3;

        private const uint CmdTxRequest = 1u << 0, CmdAbortTx = 1u << 1, CmdReleaseBuffer = 1u << 2,
            CmdClearOverrun = 1u << 3, CmdSelfRxRequest = 1u << 4;

        private const uint StatusRxBuffer = 1u << 0, StatusOverrun = 1u << 1, StatusTxBuffer = 1u << 2,
            StatusTxComplete = 1u << 3, StatusTransmit = 1u << 5;

        private const uint IntRx = 1u << 0, IntTx = 1u << 1, IntDataOverrun = 1u << 3;

        private const int FifoSize = 64;
    }
}
