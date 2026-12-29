//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 T-Ramo
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// ESP32-C6 I2C master controller (I2C0), command list execution.
//
// References:
//   ESP-IDF v5.3.1 components/soc/esp32c6/include/soc/i2c_reg.h
//     CTR 0x04 (TRANS_START bit 5, CONF_UPGATE bit 11), SR 0x08 (BUS_BUSY bit 4, RXFIFO_CNT 13:8,
//     TXFIFO_CNT 23:18), FIFO_CONF 0x18 (RX_FIFO_RST bit 12, TX_FIFO_RST bit 13), DATA 0x1C,
//     INT_RAW 0x20, INT_CLR 0x24, INT_ENA 0x28, INT_STATUS 0x2C, COMD0..7 0x58..0x74,
//     SCL_SP_CONF 0x80 (SCL_RST_SLV_EN bit 0), DATE 0xF8
//   ESP-IDF v5.3.1 components/hal/esp32c6/include/hal/i2c_ll.h (opcodes, interrupts),
//     i2c_ll_hw_cmd_t: BYTE_NUM 7:0, ACK_EN 8, ACK_EXP 9, ACK_VAL 10, OP_CODE 13:11, DONE 31
//   soc_caps.h SOC_I2C_FIFO_LEN = 32
//   ESP-IDF v5.3.1 components/esp_driver_i2c/i2c_master.c (splits transfers with END)
//   ESP32-C6 TRM, chapter "I2C Controller (I2C)"
//
// - TRANS_START runs COMD0..7 in order: RSTART, WRITE (first byte after RSTART = address), READ,
//   STOP (end, TRANS_COMPLETE), END (pause, END_DETECT; resumes on the next TRANS_START);
// - missing slave + ACK_EN: NACK (NACK interrupt, the list stops);
// - the bytes of a write phase reach the slave in one Write() (at RSTART, READ or STOP), even when they are
//   split over several END slices;
// - the end of the transaction is signaled after the time it takes at 400 kHz (9 bits per byte).
//   No clock stretching, no arbitration.
// Slaves are declared in the .repl: "sensor: Sensors.X @ i2c0 0x3A".
//
using System;
using System.Collections.Generic;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.I2C;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.I2C
{
    public class ESP32C6_I2C : BasicDoubleWordPeripheral, IKnownSize,
        IRegisterablePeripheral<II2CPeripheral, NumberRegistrationPoint<int>>
    {
        public ESP32C6_I2C(IMachine machine, long busFrequency = 400000) : base(machine)
        {
            this.busFrequency = busFrequency;
            IRQ = new GPIO();
            DefineRegisters();
            Reset();
        }

        public override void Reset()
        {
            base.Reset();
            txFifo.Clear();
            rxFifo.Clear();
            pendingWrite.Clear();
            current = null;
            addressPhase = false;
            busy = false;
            intRaw = 0;
            UpdateInterrupt();
        }

        public void Register(II2CPeripheral peripheral, NumberRegistrationPoint<int> registrationPoint)
        {
            if(children.ContainsKey(registrationPoint.Address))
            {
                throw new ArgumentException($"I2C address 0x{registrationPoint.Address:X2} already in use");
            }
            children[registrationPoint.Address] = peripheral;
            Machine.RegisterAsAChildOf(this, peripheral, registrationPoint);
        }

        public void Unregister(II2CPeripheral peripheral)
        {
            var address = children.First(x => x.Value == peripheral).Key;
            children.Remove(address);
            Machine.UnregisterAsAChildOf(this, peripheral);
        }

        /// <summary>Disconnects (false) or reconnects (true) the slave at this address. A disconnected slave NACKs.</summary>
        public void SetConnected(int address, bool connected)
        {
            if(connected)
            {
                disconnected.Remove(address);
            }
            else
            {
                disconnected.Add(address);
            }
            this.Log(LogLevel.Info, "slave 0x{0:X2} {1}", address, connected ? "connected" : "disconnected");
        }

        public long Size => 0x200;

        public GPIO IRQ { get; }

        private void DefineRegisters()
        {
            // Timing / configuration registers: stored without effect
            foreach(var offset in new long[] { 0x00, 0x0C, 0x10, 0x14, 0x30, 0x34, 0x38, 0x40, 0x44, 0x48, 0x4C, 0x50, 0x54, 0x78, 0x7C, 0x84 })
            {
                ((Registers)offset).Define(this).WithValueField(0, 32, name: $"CFG_0x{offset:X2}");
            }
            Registers.Ctr.Define(this, 0x20B)
                .WithValueField(0, 5, name: "CTR_LOW")
                .WithFlag(5, FieldMode.Read | FieldMode.WriteOneToClear, name: "TRANS_START",
                    writeCallback: (_, v) => { if(v) { StartTransaction(); } }, valueProviderCallback: _ => false)
                .WithValueField(6, 5, name: "CTR_MID")
                .WithFlag(11, FieldMode.Read | FieldMode.WriteOneToClear, name: "CONF_UPGATE", valueProviderCallback: _ => false)
                .WithValueField(12, 20, name: "CTR_HIGH");
            Registers.Sr.Define(this)
                .WithFlag(0, FieldMode.Read, name: "RESP_REC", valueProviderCallback: _ => lastAck)
                .WithReservedBits(1, 3)
                .WithFlag(4, FieldMode.Read, name: "BUS_BUSY", valueProviderCallback: _ => busy)
                .WithReservedBits(5, 3)
                .WithValueField(8, 6, FieldMode.Read, name: "RXFIFO_CNT", valueProviderCallback: _ => (ulong)rxFifo.Count)
                .WithReservedBits(14, 4)
                .WithValueField(18, 6, FieldMode.Read, name: "TXFIFO_CNT", valueProviderCallback: _ => (ulong)txFifo.Count)
                .WithReservedBits(24, 8);
            Registers.FifoConf.Define(this, 0x408B)
                .WithValueField(0, 12, name: "FIFO_CFG")
                .WithFlag(12, name: "RX_FIFO_RST", changeCallback: (_, v) => { if(v) { rxFifo.Clear(); } })
                .WithFlag(13, name: "TX_FIFO_RST", changeCallback: (_, v) => { if(v) { txFifo.Clear(); } })
                .WithValueField(14, 18, name: "FIFO_CFG_HIGH");
            Registers.Data.Define(this)
                .WithValueField(0, 8, name: "FIFO_RDATA",
                    valueProviderCallback: _ => rxFifo.Count > 0 ? rxFifo.Dequeue() : 0u,
                    writeCallback: (_, v) => { if(txFifo.Count < FifoLength) { txFifo.Enqueue((byte)v); } else { this.Log(LogLevel.Warning, "TX FIFO full"); } })
                .WithReservedBits(8, 24);
            Registers.IntRaw.Define(this)
                .WithValueField(0, 18, FieldMode.Read, name: "INT_RAW", valueProviderCallback: _ => intRaw)
                .WithReservedBits(18, 14);
            Registers.IntClr.Define(this)
                .WithValueField(0, 18, FieldMode.Write, name: "INT_CLR", writeCallback: (_, v) => { intRaw &= ~(uint)v; UpdateInterrupt(); })
                .WithReservedBits(18, 14);
            Registers.IntEna.Define(this)
                .WithValueField(0, 18, out intEna, name: "INT_ENA", changeCallback: (_, __) => UpdateInterrupt())
                .WithReservedBits(18, 14);
            Registers.IntStatus.Define(this)
                .WithValueField(0, 18, FieldMode.Read, name: "INT_STATUS", valueProviderCallback: _ => intRaw & (uint)intEna.Value)
                .WithReservedBits(18, 14);
            for(var i = 0; i < CommandCount; i++)
            {
                ((Registers)((long)Registers.Comd0 + 4 * i)).Define(this)
                    .WithValueField(0, 14, out command[i], name: "COMMAND")
                    .WithReservedBits(14, 17)
                    .WithFlag(31, out commandDone[i], name: "COMMAND_DONE");
            }
            // SCL_SP_CONF 0x80: SCL_RST_SLV_EN (bit 0) clears at once (bus release, i2c_ll_master_clr_bus)
            Registers.SclSpConf.Define(this)
                .WithFlag(0, name: "SCL_RST_SLV_EN", valueProviderCallback: _ => false)
                .WithValueField(1, 31, name: "SCL_SP_CFG");
            Registers.Date.Define(this, 0x2201172).WithValueField(0, 32, name: "DATE");
        }

        private void StartTransaction()
        {
            if(busy)
            {
                this.Log(LogLevel.Warning, "TRANS_START during a transaction: ignored");
                return;
            }
            busy = true;
            // Bus time: bytes x 9 bits at the SCL frequency, plus start/stop
            var bytes = 0;
            for(var i = 0; i < CommandCount; i++)
            {
                var op = (int)((command[i].Value >> 11) & 0x7);
                if(op == OpWrite || op == OpRead)
                {
                    bytes += (int)(command[i].Value & 0xFF);
                }
                if(op == OpStop || op == OpEnd)
                {
                    break;
                }
            }
            var micros = (ulong)Math.Max(1, (bytes * 9 + 2) * 1000000L / busFrequency);
            Machine.ScheduleAction(TimeInterval.FromMicroseconds(micros), _ => ExecuteCommands());
        }

        private void ExecuteCommands()
        {
            for(var i = 0; i < CommandCount; i++)
            {
                var cmd = command[i].Value;
                var op = (int)((cmd >> 11) & 0x7);
                var count = (int)(cmd & 0xFF);
                var ackCheck = (cmd & (1UL << 8)) != 0;
                switch(op)
                {
                case OpRestart:
                    FlushWrite();
                    addressPhase = true;
                    break;
                case OpWrite:
                    for(var k = 0; k < count; k++)
                    {
                        var b = txFifo.Count > 0 ? txFifo.Dequeue() : (byte)0;
                        if(addressPhase)
                        {
                            addressPhase = false;
                            var address = b >> 1;
                            current = (children.TryGetValue(address, out var dev) && !disconnected.Contains(address)) ? dev : null;
                            lastAck = current != null;
                            if(current == null && ackCheck)
                            {
                                this.Log(LogLevel.Debug, "NACK at address 0x{0:X2}", address);
                                commandDone[i].Value = true;
                                Finish(IntNack | IntTransComplete);
                                return;
                            }
                        }
                        else
                        {
                            pendingWrite.Add(b);
                        }
                    }
                    break;
                case OpRead:
                    FlushWrite();
                    var data = current?.Read(count) ?? new byte[0];
                    for(var k = 0; k < count; k++)
                    {
                        rxFifo.Enqueue(k < data.Length ? data[k] : (byte)0xFF);
                    }
                    break;
                case OpStop:
                    FlushWrite();
                    current?.FinishTransmission();
                    current = null;
                    commandDone[i].Value = true;
                    Finish(IntTransComplete);
                    return;
                case OpEnd:
                    commandDone[i].Value = true;
                    Finish(IntEndDetect);
                    return;
                default:
                    this.Log(LogLevel.Warning, "unknown I2C command {0} (COMD{1} = 0x{2:X})", op, i, cmd);
                    break;
                }
                commandDone[i].Value = true;
            }
            Finish(IntTransComplete);
        }

        private void FlushWrite()
        {
            if(pendingWrite.Count > 0)
            {
                current?.Write(pendingWrite.ToArray());
                pendingWrite.Clear();
            }
        }

        private void Finish(uint interrupts)
        {
            busy = false;
            intRaw |= interrupts;
            UpdateInterrupt();
        }

        private void UpdateInterrupt()
        {
            IRQ.Set(intEna != null && (intRaw & (uint)intEna.Value) != 0);
        }

        private IValueRegisterField intEna;

        private II2CPeripheral current;

        private bool addressPhase;

        private bool busy;

        private bool lastAck;

        private uint intRaw;

        private readonly long busFrequency;

        private readonly Dictionary<int, II2CPeripheral> children = new Dictionary<int, II2CPeripheral>();

        private readonly HashSet<int> disconnected = new HashSet<int>();

        private readonly Queue<byte> txFifo = new Queue<byte>();

        private readonly Queue<byte> rxFifo = new Queue<byte>();

        private readonly List<byte> pendingWrite = new List<byte>();

        private readonly IValueRegisterField[] command = new IValueRegisterField[CommandCount];

        private readonly IFlagRegisterField[] commandDone = new IFlagRegisterField[CommandCount];

        private const int CommandCount = 8;

        private const int FifoLength = 32;   // SOC_I2C_FIFO_LEN

        private const int OpWrite = 1, OpStop = 2, OpRead = 3, OpEnd = 4, OpRestart = 6; // I2C_LL_CMD_*

        private const uint IntEndDetect = 1u << 3, IntTransComplete = 1u << 7, IntNack = 1u << 10; // I2C_LL_INTR_*

        private enum Registers : long
        {
            Ctr = 0x04,
            Sr = 0x08,
            FifoConf = 0x18,
            Data = 0x1C,
            IntRaw = 0x20,
            IntClr = 0x24,
            IntEna = 0x28,
            IntStatus = 0x2C,
            Comd0 = 0x58,
            SclSpConf = 0x80,
            Date = 0xF8,
        }
    }
}
