//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.SPI
{
    public class Arm_PL022 : NullRegistrationPointPeripheralContainer<ISPIPeripheral>, ISPIController, IDoubleWordPeripheral, IProvidesRegisterCollection<DoubleWordRegisterCollection>, IKnownSize
    {
        public Arm_PL022(IMachine machine) : base(machine)
        {
            RegistersCollection = new DoubleWordRegisterCollection(this);

            BuildRegisterCollection();
        }

        public override void Reset()
        {
            CancelReceiveTimeout();
            receiveQueue.Clear();
            RegistersCollection.Reset();
            foreach(var irq in IRQs)
            {
                irq.Unset();
            }
        }

        public uint ReadDoubleWord(long address)
        {
            return RegistersCollection.Read(address);
        }

        public void WriteDoubleWord(long address, uint value)
        {
            RegistersCollection.Write(address, value);
        }

        public long Size => 0x1000;

        public GPIO IRQ { get; } = new();

        public GPIO ReceiveFifoThresholdIRQ { get; } = new();

        public GPIO TransmitFifoThresholdIRQ { get; } = new();

        public GPIO ReceiveFifoOverrunIRQ { get; } = new();

        public GPIO ReceiveFifoTimeoutIRQ { get; } = new();

        public DoubleWordRegisterCollection RegistersCollection { get; }

        public event Action<(byte pico, byte poci), IPeripheral> BytesExchanged;

        private void BuildRegisterCollection()
        {
            Registers.Control0.Define(this)
                .WithValueField(0, 4, out dataSizeSelect, writeCallback:
                (previousValue, value) =>
                {
                    if(DataSize < MinimalSupportedDataSize)
                    {
                        dataSizeSelect.Value = previousValue;
                        this.WarningLog("Attempted to set unsupported DSS value {0}, leaving DSS unchanged at {1}", value, previousValue);
                    }
                    else if(DataSize % 8 != 0)
                    {
                        this.WarningLog("Configured a {0}-bit SPI frame; Renode's SPI interface transfers whole bytes", DataSize);
                    }
                },
                name: "DSS (Data size select)")
                .WithValueField(4, 2, out frameFormat, name: "FRF (Frame format)",
                    writeCallback: (previousValue, value) =>
                    {
                        const ulong reservedFrameFormat = 0b11;
                        if(value == reservedFrameFormat)
                        {
                            this.WarningLog("Attempted to set unsupported frame format 0x{0:X}, leaving frame format unchanged at 0x{1:X}", value, previousValue);
                            frameFormat.Value = previousValue;
                        }
                    })
                .WithFlag(6, name: "SPO (SSPCLKOUT polarity)")
                .WithFlag(7, name: "SPH (SSPCLKOUT phase)")
                .WithValueField(8, 8, name: "SCR (Serial clock rate)")
                .WithReservedBits(16, 16);

            Registers.Control1.Define(this, 0x2 /* disabled SSE is not supported */ )
                .WithFlag(0, out loopbackMode, name: "LBM (Loopback mode)")
                .WithFlag(1, out synchronousSerialPortEnable, name: "SSE (Synchronous serial port enable)",
                    writeCallback: (_, requestedValue) =>
                    {
                        if(!requestedValue)
                        {
                            synchronousSerialPortEnable.Value = true;
                            this.WarningLog("Attempted to change SSE to false, leaving SSE enabled");
                        }
                    })
                .WithFlag(2, out slaveMode, name: "MS (Master or slave selection)", writeCallback: (_, requestedSlaveMode) =>
                {
                    if(requestedSlaveMode)
                    {
                        slaveMode.Value = false;
                        this.WarningLog("Attempted to select SPI slave mode, leaving controller mode unchanged (master)");
                    }
                })
                .WithTaggedFlag("SOD (Slave mode output disable)", 3)
                .WithReservedBits(4, 28);

            Registers.Data.Define(this)
                .WithValueField(0, 16, name: "DATA (Transmit and receive data)",
                valueProviderCallback: (_) =>
                {
                    if(receiveQueue.TryDequeue(out var dequeuedData))
                    {
                        if(receiveQueue.Count == 0)
                        {
                            CancelReceiveTimeout();
                            receiveFifoTimeoutInterrupt.Value = false;
                        }
                        UpdateInterrupts();
                        return dequeuedData;
                    }
                    return 0;
                },
                writeCallback: (_, value) =>
                {
                    TransmitDataAndStartTimeoutCounter((ushort)value);
                })
                .WithReservedBits(16, 16)
                .WithWriteCallback((_, __) => UpdateInterrupts());

            Registers.Status.Define(this, 0x03)
                .WithFlag(0, FieldMode.Read, valueProviderCallback: _ => true /* Data tranmission is immediate */, name: "TFE (Transmit FIFO empty)")
                .WithFlag(1, FieldMode.Read, valueProviderCallback: _ => true /* Data tranmission is immediate */, name: "TNF (Transmit FIFO not full)")
                .WithFlag(2, FieldMode.Read, valueProviderCallback: _ => receiveQueue.Count > 0,
                    name: "RNE (Receive FIFO not empty)")
                .WithFlag(3, FieldMode.Read, valueProviderCallback: _ => receiveQueue.Count == ReceiveFifoSize,
                    name: "RFF (Receive FIFO full)")
                .WithFlag(4, FieldMode.Read, valueProviderCallback: _ => false, name: "BSY (Busy)")
                .WithReservedBits(5, 27);

            Registers.ClockPrescale.Define(this)
                .WithReservedBits(0, 1)
                .WithValueField(1, 7, name: "CPSDVSR[7:1] (Clock prescale divisor bits 7:1)")
                .WithReservedBits(8, 24);

            Registers.InterruptMask.Define(this)
                .WithFlag(0, out receiveFifoOverrunInterruptMask, name: "RORIM (Receive overrun interrupt mask)")
                .WithFlag(1, out receiveFifoTimeoutInterruptMask, name: "RTIM (Receive timeout interrupt mask)")
                .WithFlag(2, out receiveFifoThresholdInterruptMask, name: "RXIM (Receive FIFO interrupt mask)")
                .WithFlag(3, out transmitFifoThresholdInterruptMask, name: "TXIM (Transmit FIFO interrupt mask)")
                .WithReservedBits(4, 28)
                .WithWriteCallback((_, __) => UpdateInterrupts());

            Registers.InterruptStatusRaw.Define(this, 0x08)
                .WithFlag(0, FieldMode.Read, valueProviderCallback: _ => receiveFifoOverrunInterrupt.Value,
                    name: "RORRIS (Receive overrun raw interrupt status)")
                .WithFlag(1, FieldMode.Read, valueProviderCallback: _ => receiveFifoTimeoutInterrupt.Value,
                    name: "RTRIS (Receive timeout raw interrupt status)")
                .WithFlag(2, FieldMode.Read, valueProviderCallback: _ => ReceiveFifoThresholdInterruptRaw,
                    name: "RXRIS (Receive FIFO raw interrupt status)")
                .WithFlag(3, FieldMode.Read, valueProviderCallback: _ => TransmitFifoThresholdInterruptRaw,
                    name: "TXRIS (Transmit FIFO raw interrupt status)")
                .WithReservedBits(4, 28);

            Registers.InterruptStatusMasked.Define(this)
                .WithFlag(0, FieldMode.Read, valueProviderCallback: _ => ReceiveFifoOverrunInterruptMasked,
                    name: "RORMIS (Receive overrun masked interrupt status)")
                .WithFlag(1, FieldMode.Read, valueProviderCallback: _ => ReceiveFifoTimeoutInterruptMasked,
                    name: "RTMIS (Receive timeout masked interrupt status)")
                .WithFlag(2, FieldMode.Read, valueProviderCallback: _ => ReceiveFifoThresholdInterruptMasked,
                    name: "RXMIS (Receive FIFO masked interrupt status)")
                .WithFlag(3, FieldMode.Read, valueProviderCallback: _ => TransmitFifoThresholdInterruptMasked,
                    name: "TXMIS (Transmit FIFO masked interrupt status)")
                .WithReservedBits(4, 28);

            Registers.InterruptClear.Define(this)
                .WithFlag(0, out receiveFifoOverrunInterrupt, FieldMode.WriteOneToClear,
                    name: "RORIC (Receive overrun interrupt clear)")
                .WithFlag(1, out receiveFifoTimeoutInterrupt, FieldMode.WriteOneToClear,
                    name: "RTIC (Receive timeout interrupt clear)")
                .WithReservedBits(2, 30)
                .WithWriteCallback((_, __) => UpdateInterrupts());

            Registers.DmaControl.Define(this)
                .WithFlag(0, out receiveDmaEnable, name: "RXDMAE (Receive DMA enable)",
                    writeCallback: (previousValue, value) =>
                    {
                        if(value != previousValue)
                        {
                            receiveDmaEnable.Value = previousValue;
                            this.WarningLog("Attempted to change unsupported RXDMAE to {0}, leaving RXDMAE unchanged at {1}",
                                value, previousValue);
                        }
                    })
                .WithFlag(1, out transmitDmaEnable, name: "TXDMAE (Transmit DMA enable)",
                    writeCallback: (previousValue, value) =>
                    {
                        if(value != previousValue)
                        {
                            transmitDmaEnable.Value = previousValue;
                            this.WarningLog("Attempted to change unsupported TXDMAE to {0}, leaving TXDMAE unchanged at {1}",
                                value, previousValue);
                        }
                    })
                .WithReservedBits(2, 30);

            Registers.SSPPeriphID0.Define(this, 0x22)
                .WithValueField(0, 8, FieldMode.Read, name: "PARTNUM[7:0] (Part number bits 7:0)")
                .WithReservedBits(8, 24);
            Registers.SSPPeriphID1.Define(this, 0x10)
                .WithValueField(0, 8, FieldMode.Read, name: "DES0/PARTNUM[11:8] (Designer code and part number bits 11:8)")
                .WithReservedBits(8, 24);
            Registers.SSPPeriphID2.Define(this, 0x24)
                .WithValueField(0, 8, FieldMode.Read, name: "REV/DES1 (Revision and designer code)")
                .WithReservedBits(8, 24);
            Registers.SSPPeriphID3.Define(this)
                .WithValueField(0, 8, FieldMode.Read, name: "CFG (Configuration)")
                .WithReservedBits(8, 24);

            Registers.SSPPCellID0.Define(this, 0x0D)
                .WithValueField(0, 8, FieldMode.Read, name: "PCellID0 (PrimeCell identification byte 0)")
                .WithReservedBits(8, 24);
            Registers.SSPPCellID1.Define(this, 0xF0)
                .WithValueField(0, 8, FieldMode.Read, name: "PCellID1 (PrimeCell identification byte 1)")
                .WithReservedBits(8, 24);
            Registers.SSPPCellID2.Define(this, 0x05)
                .WithValueField(0, 8, FieldMode.Read, name: "PCellID2 (PrimeCell identification byte 2)")
                .WithReservedBits(8, 24);
            Registers.SSPPCellID3.Define(this, 0xB1)
                .WithValueField(0, 8, FieldMode.Read, name: "PCellID3 (PrimeCell identification byte 3)")
                .WithReservedBits(8, 24);
        }

        private void TransmitDataAndStartTimeoutCounter(ushort data)
        {
            if(DataSize < MinimalSupportedDataSize)
            {
                this.WarningLog("SPI transfer requested with invalid DSS {0}; continuing with data 0x{1:X}", dataSizeSelect.Value, data);
            }

            ushort response;
            if(loopbackMode.Value)
            {
                response = data;
            }
            else
            {
                if(RegisteredPeripheral == null)
                {
                    this.WarningLog("Attempted SPI transfer with no peripheral attached, returning 0 for data 0x{0:X}", data);
                    response = 0;
                }
                else
                {
                    var bytesToSendAmount = ((int)DataSize).DivCeil(8); // 1 <= bytesToSendAmount <= 2
                    var mask = (ushort)BitHelper.CalculateMask((int)DataSize, 0);
                    var maskedData = mask & data;
                    // Renode passes SPI data as bytes. For partial frames, this model
                    // fills the unused high bits with zeros. They are not sent on the bus.
                    byte TransmitAndNotifyByteExchange(byte byteToSend)
                    {
                        var receivedByte = RegisteredPeripheral.Transmit(byteToSend);
                        BytesExchanged?.Invoke((byteToSend, receivedByte), RegisteredPeripheral);
                        return receivedByte;
                    }
                    var bytesToSend = Enumerable.Range(0, bytesToSendAmount).Reverse()
                        .Select(i => (byte)(maskedData >> (8 * i)));
                    var receivedBytes = bytesToSend.Select(TransmitAndNotifyByteExchange).ToArray();
                    response = (ushort)(receivedBytes.Reverse().ToArray().ToUInt32Smart() & mask);
                }
            }

            if(receiveQueue.Count == ReceiveFifoSize)
            {
                receiveFifoOverrunInterrupt.Value = true;
                return;
            }

            receiveQueue.Enqueue(response);
            receiveFifoTimeoutInterrupt.Value = false;
            StartTimeoutCounter();
        }

        private void StartTimeoutCounter()
        {
            CancelReceiveTimeout();
            receiveTimeoutTokenSource = new CancellationTokenSource();
            var token = receiveTimeoutTokenSource.Token;
            Machine.ScheduleAction(ReceiveTimeoutTimeInterval, _ =>
            {
                if(token.IsCancellationRequested)
                {
                    return;
                }
                receiveFifoTimeoutInterrupt.Value = true;
                UpdateInterrupts();
            });
        }

        private void CancelReceiveTimeout()
        {
            receiveTimeoutTokenSource.Cancel();
        }

        private void UpdateInterrupts()
        {
            var irqs = new (string Name, bool interruptMasked, GPIO gpio)[]
            {
                ("ReceiveFifoOverrun", ReceiveFifoOverrunInterruptMasked, ReceiveFifoOverrunIRQ),
                ("ReceiveFifoTimeout", ReceiveFifoTimeoutInterruptMasked, ReceiveFifoTimeoutIRQ),
                ("ReceiveFifoThreshold", ReceiveFifoThresholdInterruptMasked, ReceiveFifoThresholdIRQ),
                ("TransmitFifoThreshold", TransmitFifoThresholdInterruptMasked, TransmitFifoThresholdIRQ),
            };

            var anyIrqChanged = irqs.Any(irq => irq.interruptMasked ^ irq.gpio.IsSet);

            if(!anyIrqChanged)
            {
                return;
            }
            foreach(var irq in irqs)
            {
                irq.gpio.Set(irq.interruptMasked);
            }
            var combinedInterruptMasked = irqs.Any(irq => irq.interruptMasked);
            IRQ.Set(combinedInterruptMasked);
            this.NoisyLog("Setting IRQ to {0} {1}", combinedInterruptMasked, Misc.PrettyPrintCollection(irqs));
        }

        private IEnumerable<GPIO> IRQs => new[] { IRQ, ReceiveFifoThresholdIRQ, TransmitFifoThresholdIRQ, ReceiveFifoOverrunIRQ, ReceiveFifoTimeoutIRQ };

        private ulong DataSize => dataSizeSelect.Value + 1;

        private bool ReceiveFifoThresholdInterruptRaw => receiveQueue.Count >= ThresholdSize;

        private bool ReceiveFifoThresholdInterruptMasked => ReceiveFifoThresholdInterruptRaw && receiveFifoThresholdInterruptMask.Value;

        private bool TransmitFifoThresholdInterruptRaw => true; /* Transmit FIFO is always empty because transmission is immediate */

        private bool TransmitFifoThresholdInterruptMasked => TransmitFifoThresholdInterruptRaw && transmitFifoThresholdInterruptMask.Value;

        private bool ReceiveFifoTimeoutInterruptMasked => receiveFifoTimeoutInterrupt.Value && receiveFifoTimeoutInterruptMask.Value;

        private bool ReceiveFifoOverrunInterruptMasked => receiveFifoOverrunInterrupt.Value && receiveFifoOverrunInterruptMask.Value;

        private IFlagRegisterField receiveDmaEnable;
        private IFlagRegisterField receiveFifoTimeoutInterrupt;
        private IFlagRegisterField receiveFifoOverrunInterrupt;
        private IFlagRegisterField transmitFifoThresholdInterruptMask;
        private IFlagRegisterField receiveFifoThresholdInterruptMask;
        private IFlagRegisterField receiveFifoTimeoutInterruptMask;
        private IFlagRegisterField receiveFifoOverrunInterruptMask;

        private CancellationTokenSource receiveTimeoutTokenSource = new CancellationTokenSource();
        private IFlagRegisterField synchronousSerialPortEnable;

        private IFlagRegisterField loopbackMode;
        private IFlagRegisterField transmitDmaEnable;
        private IValueRegisterField frameFormat;

        private IValueRegisterField dataSizeSelect;
        private IFlagRegisterField slaveMode;

        // Approximate the receive timeout with a fixed delay in virtual time.
        private readonly TimeInterval ReceiveTimeoutTimeInterval = TimeInterval.FromMicroseconds(ReceiveTimeoutMicroseconds);

        private readonly Queue<ushort> receiveQueue = new();

        private const ulong MinimalSupportedDataSize = 4;
        private const ulong ReceiveTimeoutMicroseconds = 100;

        private const int ThresholdSize = 4;
        private const int ReceiveFifoSize = 8;

        private enum Registers : long
        {
            Control0 = 0x00, // SSPCR0
            Control1 = 0x04, // SSPCR1
            Data = 0x08, // SSPDR
            Status = 0x0C, // SSPSR
            ClockPrescale = 0x10, // SSPCPSR
            InterruptMask = 0x14, // SSPIMSC
            InterruptStatusRaw = 0x18, // SSPRIS
            InterruptStatusMasked = 0x1C, // SSPMIS
            InterruptClear = 0x20, // SSPICR
            DmaControl = 0x24, // SSPDMACR

            // Peripheral identification
            SSPPeriphID0 = 0xFE0, // SSPPeriphID0
            SSPPeriphID1 = 0xFE4, // SSPPeriphID1
            SSPPeriphID2 = 0xFE8, // SSPPeriphID2
            SSPPeriphID3 = 0xFEC, // SSPPeriphID3

            // PrimeCell identification
            SSPPCellID0 = 0xFF0, // SSPPCellID0
            SSPPCellID1 = 0xFF4, // SSPPCellID1
            SSPPCellID2 = 0xFF8, // SSPPCellID2
            SSPPCellID3 = 0xFFC, // SSPPCellID3
        }
    }
}

