//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 USB Serial/JTAG controller, CDC-ACM serial side. The USB host is simulated: the serial port
// behaves like a UART in Renode (terminal, analyzer, Robot tests).
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/usb_serial_jtag_reg.h
//     EP1 0x00 (RDWR_BYTE 7:0), EP1_CONF 0x04 (WR_DONE 0, SERIAL_IN_EP_DATA_FREE 1, SERIAL_OUT_EP_DATA_AVAIL 2),
//     INT_RAW 0x08, INT_ST 0x0C, INT_ENA 0x10, INT_CLR 0x14 (SOF 1, SERIAL_OUT_RECV_PKT 2, SERIAL_IN_EMPTY 3),
//     FRAM_NUM 0x24, DATE 0x80
//   ESP-IDF v5.3.1 components/hal/esp32c6/include/hal/usb_serial_jtag_ll.h
//   ESP-IDF v5.3.1 components/esp_driver_usb_serial_jtag/src/usb_serial_jtag_connection_monitor.c:
//     the host is "connected" while SOF keeps coming (every 1 ms on a full speed bus)
//   ESP32-C6 TRM, chapter "USB Serial/JTAG Controller"
//
// - HostConnected (default true): SOF every 1 ms (INT_RAW bit 1, FRAM_NUM counts), bytes written to EP1 go
//   out at once, SERIAL_IN_EP_DATA_FREE stays set and SERIAL_IN_EMPTY is raised again after each write.
// - Host not connected: no SOF, the 64-byte IN FIFO fills up and DATA_FREE drops, as on the chip.
// - Characters sent to the port (monitor, Robot) are read from EP1; SERIAL_OUT_EP_DATA_AVAIL while some
//   are left, SERIAL_OUT_RECV_PKT when they arrive.
// JTAG, line coding and the other registers are stored without effect. IRQ source 48.
//
using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.UART
{
    public class ESP32C6_UsbSerialJtag : UARTBase, IDoubleWordPeripheral, IKnownSize
    {
        public ESP32C6_UsbSerialJtag(IMachine machine) : base(machine)
        {
            IRQ = new GPIO();
            registers = new DoubleWordRegisterCollection(this);
            sofTimer = new LimitTimer(machine.ClockSource, 1000, this, "sof", limit: 1, direction: Direction.Ascending,
                enabled: true, eventEnabled: true, autoUpdate: true, workMode: WorkMode.Periodic);
            sofTimer.LimitReached += OnStartOfFrame;
            DefineRegisters();
            Reset();
        }

        public override void Reset()
        {
            base.Reset();
            registers.Reset();
            intRaw = IntSerialInEmpty;
            frameNumber = 0;
            inFifoCount = 0;
            sofTimer.Enabled = hostConnected;
            Update();
        }

        public uint ReadDoubleWord(long offset)
        {
            return registers.Read(offset);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            registers.Write(offset, value);
        }

        public long Size => 0x100;

        public GPIO IRQ { get; }

        /// <summary>USB host present: SOF every 1 ms, data leaves the IN FIFO.</summary>
        public bool HostConnected
        {
            get => hostConnected;
            set
            {
                hostConnected = value;
                sofTimer.Enabled = value;
                inFifoCount = 0;
                this.Log(LogLevel.Info, "USB host {0}", value ? "connected" : "disconnected");
                Update();
            }
        }

        public override Bits StopBits => Bits.One;

        public override Parity ParityBit => Parity.None;

        public override uint BaudRate => 115200;

        protected override void CharWritten()
        {
            intRaw |= IntSerialOutRecvPkt;
            Update();
        }

        protected override void QueueEmptied()
        {
            Update();
        }

        private void OnStartOfFrame()
        {
            frameNumber = (frameNumber + 1) & 0x7FF;
            intRaw |= IntSof;
            Update();
        }

        private void DefineRegisters()
        {
            registers.DefineRegister(0x00)
                .WithValueField(0, 8, name: "RDWR_BYTE",
                    valueProviderCallback: _ => TryGetCharacter(out var c) ? c : (byte)0,
                    writeCallback: (_, v) => Send((byte)v))
                .WithReservedBits(8, 24)
                .WithReadCallback((_, __) => Update());
            registers.DefineRegister(0x04)
                .WithFlag(0, FieldMode.Write, name: "WR_DONE", writeCallback: (_, v) => { if(v) { Flush(); } })
                .WithFlag(1, FieldMode.Read, name: "SERIAL_IN_EP_DATA_FREE", valueProviderCallback: _ => inFifoCount < InFifoSize)
                .WithFlag(2, FieldMode.Read, name: "SERIAL_OUT_EP_DATA_AVAIL", valueProviderCallback: _ => Count > 0)
                .WithReservedBits(3, 29);
            registers.DefineRegister(0x08)
                .WithValueField(0, 32, name: "INT_RAW", valueProviderCallback: _ => intRaw,
                    writeCallback: (_, v) => { intRaw |= (uint)v; Update(); });
            registers.DefineRegister(0x0C)
                .WithValueField(0, 32, FieldMode.Read, name: "INT_ST", valueProviderCallback: _ => intRaw & (uint)intEna.Value);
            registers.DefineRegister(0x10)
                .WithValueField(0, 32, out intEna, name: "INT_ENA", changeCallback: (_, __) => Update());
            registers.DefineRegister(0x14)
                .WithValueField(0, 32, FieldMode.Write, name: "INT_CLR", writeCallback: (_, v) =>
                {
                    intRaw &= ~(uint)v;
                    Update();
                });
            registers.DefineRegister(0x24)
                .WithValueField(0, 11, FieldMode.Read, name: "SOF_FRAME_INDEX", valueProviderCallback: _ => frameNumber)
                .WithReservedBits(11, 21);
            registers.DefineRegister(0x80, 0x2109220).WithValueField(0, 32, name: "DATE");
            // Configuration, JTAG FIFO, endpoint status, line coding: stored
            for(long offset = 0x18; offset <= 0x7C; offset += 4)
            {
                if(offset != 0x24)
                {
                    registers.DefineRegister(offset).WithValueField(0, 32, name: $"CFG_0x{offset:X2}");
                }
            }
        }

        private void Send(byte b)
        {
            if(hostConnected)
            {
                TransmitCharacter(b);
                return;
            }
            if(inFifoCount < InFifoSize)
            {
                inFifoCount++;          // nobody reads the IN endpoint: the FIFO fills up
            }
            Update();
        }

        private void Flush()
        {
            if(hostConnected)
            {
                intRaw |= IntSerialInEmpty;
                Update();
            }
        }

        private void Update()
        {
            if(hostConnected)
            {
                intRaw |= IntSerialInEmpty;
            }
            if(Count > 0)
            {
                intRaw |= IntSerialOutRecvPkt;
            }
            IRQ.Set(intEna != null && (intRaw & (uint)intEna.Value) != 0);
        }

        private IValueRegisterField intEna;

        private bool hostConnected = true;

        private uint intRaw;

        private uint frameNumber;

        private int inFifoCount;

        private readonly DoubleWordRegisterCollection registers;

        private readonly LimitTimer sofTimer;

        private const uint IntSof = 1u << 1, IntSerialOutRecvPkt = 1u << 2, IntSerialInEmpty = 1u << 3;

        private const int InFifoSize = 64;
    }
}
