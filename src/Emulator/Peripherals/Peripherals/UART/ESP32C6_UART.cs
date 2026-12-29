//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 UART (UART0/UART1), transmit and receive.
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/uart_reg.h
//     FIFO 0x00, INT_RAW 0x04, INT_ST 0x08, INT_ENA 0x0C, INT_CLR 0x10, STATUS 0x1C (RXFIFO_CNT 7:0,
//     TXFIFO_CNT 23:16), CONF0 0x20 (RXFIFO_RST 22, TXFIFO_RST 23), CONF1 0x24 (RXFIFO_FULL_THRHD 7:0,
//     TXFIFO_EMPTY_THRHD 15:8), TOUT_CONF 0x64 (RX_TOUT_EN 0), FSM_STATUS 0x70, DATE 0x8C,
//     REG_UPDATE 0x98 (bit 0, self-clearing), ID 0x9C
//     Interrupts: RXFIFO_FULL 0, TXFIFO_EMPTY 1, RXFIFO_TOUT 8, TX_DONE 14
//   ESP-IDF v5.3.1 components/hal/esp32c6/include/hal/uart_ll.h
//   ESP32-C6 TRM, chapter "UART Controller (UART)"
//
// Transmit is instant (TX_DONE and TXFIFO_EMPTY at once). Receive goes through the UARTBase queue
// (characters from the monitor, the analyzer or a Robot test); RXFIFO_FULL when the queue reaches the threshold,
// RXFIFO_TOUT 100 us after the last received character if RX_TOUT_EN.
// Baud rate, parity and flow control are stored without effect. The Renode ESP32_UART model does not match the C6.
//
using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.UART
{
    public class ESP32C6_UART : UARTBase, IDoubleWordPeripheral, IKnownSize
    {
        public ESP32C6_UART(IMachine machine) : base(machine)
        {
            this.machine = machine;
            IRQ = new GPIO();
            registers = new DoubleWordRegisterCollection(this);
            DefineRegisters();
            Reset();
        }

        public override void Reset()
        {
            base.Reset();
            registers.Reset();
            intRaw = IntTxFifoEmpty;
            UpdateInterrupt();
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

        public override Bits StopBits => Bits.One;

        public override Parity ParityBit => Parity.None;

        public override uint BaudRate => 115200;

        protected override void CharWritten()
        {
            // Character received from outside (already in the UARTBase queue)
            Evaluate();
            if(rxTimeoutEnabled.Value)
            {
                machine.ScheduleAction(TimeInterval.FromMicroseconds(100), _ =>
                {
                    if(Count > 0)
                    {
                        intRaw |= IntRxFifoTout;
                        UpdateInterrupt();
                    }
                });
            }
        }

        protected override void QueueEmptied()
        {
            Evaluate();
        }

        private void DefineRegisters()
        {
            registers.DefineRegister(0x00)
                .WithValueField(0, 8, name: "RXFIFO_RD_BYTE",
                    valueProviderCallback: _ => TryGetCharacter(out var c) ? c : (byte)0,
                    writeCallback: (_, v) =>
                    {
                        TransmitCharacter((byte)v);
                        intRaw |= IntTxDone | IntTxFifoEmpty;
                        UpdateInterrupt();
                    })
                .WithReservedBits(8, 24)
                .WithReadCallback((_, __) => Evaluate());
            registers.DefineRegister(0x04)
                .WithValueField(0, 32, name: "INT_RAW", valueProviderCallback: _ => intRaw,
                    writeCallback: (_, v) => { intRaw |= (uint)v; UpdateInterrupt(); });
            registers.DefineRegister(0x08)
                .WithValueField(0, 32, FieldMode.Read, name: "INT_ST", valueProviderCallback: _ => intRaw & (uint)intEna.Value);
            registers.DefineRegister(0x0C)
                .WithValueField(0, 32, out intEna, name: "INT_ENA", changeCallback: (_, __) => UpdateInterrupt());
            registers.DefineRegister(0x10)
                .WithValueField(0, 32, FieldMode.Write, name: "INT_CLR", writeCallback: (_, v) =>
                {
                    intRaw &= ~(uint)v;
                    // TXFIFO_EMPTY is set again at once (Evaluate): the TX FIFO is always empty
                    Evaluate();
                });
            registers.DefineRegister(0x1C, 0xE000C000)
                .WithValueField(0, 8, FieldMode.Read, name: "RXFIFO_CNT", valueProviderCallback: _ => (ulong)Math.Min(Count, 255))
                .WithValueField(8, 8, FieldMode.Read, name: "STATUS_MID", valueProviderCallback: _ => 0xC0) // DSRN/CTSN/RXD high
                .WithValueField(16, 8, FieldMode.Read, name: "TXFIFO_CNT", valueProviderCallback: _ => 0)
                .WithValueField(24, 8, FieldMode.Read, name: "STATUS_HIGH", valueProviderCallback: _ => 0xE0); // DTRN/RTSN/TXD high
            registers.DefineRegister(0x20, 0x1C)
                .WithValueField(0, 22, name: "CONF0_LOW")
                .WithFlag(22, name: "RXFIFO_RST", changeCallback: (_, v) => { if(v) { ClearBuffer(); Evaluate(); } })
                .WithFlag(23, name: "TXFIFO_RST")
                .WithValueField(24, 8, name: "CONF0_HIGH");
            registers.DefineRegister(0x24, 0x6060)
                .WithValueField(0, 8, out rxFullThreshold, name: "RXFIFO_FULL_THRHD", changeCallback: (_, __) => Evaluate())
                .WithValueField(8, 8, out txEmptyThreshold, name: "TXFIFO_EMPTY_THRHD")
                .WithValueField(16, 16, name: "CONF1_HIGH");
            registers.DefineRegister(0x64, 0x28)
                .WithFlag(0, out rxTimeoutEnabled, name: "RX_TOUT_EN")
                .WithValueField(1, 31, name: "TOUT_CONF");
            registers.DefineRegister(0x70).WithValueField(0, 32, FieldMode.Read, name: "FSM_STATUS", valueProviderCallback: _ => 0);
            registers.DefineRegister(0x8C, 0x2208270).WithValueField(0, 32, name: "DATE");
            registers.DefineRegister(0x98)
                .WithFlag(0, name: "REG_UPDATE", valueProviderCallback: _ => false)
                .WithReservedBits(1, 31);
            registers.DefineRegister(0x9C, 0x40000000).WithValueField(0, 32, name: "ID");
            // Other configuration registers: stored
            foreach(var offset in new long[] { 0x14, 0x18, 0x2C, 0x30, 0x34, 0x38, 0x3C, 0x40, 0x44, 0x48, 0x4C, 0x50, 0x54,
                                              0x58, 0x5C, 0x60, 0x68, 0x6C, 0x74, 0x78, 0x7C, 0x80, 0x84, 0x88, 0x90, 0x94 })
            {
                registers.DefineRegister(offset).WithValueField(0, 32, name: $"CFG_0x{offset:X2}");
            }
        }

        private void Evaluate()
        {
            if(rxFullThreshold != null && Count >= Math.Max(1, (int)rxFullThreshold.Value))
            {
                intRaw |= IntRxFifoFull;
            }
            intRaw |= IntTxFifoEmpty;
            UpdateInterrupt();
        }

        private void UpdateInterrupt()
        {
            IRQ.Set(intEna != null && (intRaw & (uint)intEna.Value) != 0);
        }

        private IValueRegisterField intEna;

        private IValueRegisterField rxFullThreshold;

        private IValueRegisterField txEmptyThreshold;

        private IFlagRegisterField rxTimeoutEnabled;

        private uint intRaw;

        private readonly IMachine machine;

        private readonly DoubleWordRegisterCollection registers;

        private const uint IntRxFifoFull = 1u << 0, IntTxFifoEmpty = 1u << 1, IntRxFifoTout = 1u << 8, IntTxDone = 1u << 14;
    }
}
