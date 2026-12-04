//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Network;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;

using PacketDotNet;

using IPProtocolType = PacketDotNet.IPProtocolType;

namespace Antmicro.Renode.Peripherals.Network
{
    public partial class SynopsysDWCEthernetQualityOfService
    {
        protected readonly DMAChannel[] dmaChannels;

        public enum BusWidth
        {
            Bits32  = 4,
            Bits64  = 8,
            Bits128 = 16,
        }

        protected class DMAChannel
        {
            public DMAChannel(SynopsysDWCEthernetQualityOfService parent, int channelNumber, ulong systemClockFrequency, bool hasInterrupts)
            {
                this.parent = parent;
                this.channelNumber = channelNumber;
                this.hasInterrupts = hasInterrupts;

                if(hasInterrupts)
                {
                    TxIRQ = new GPIO();
                    RxIRQ = new GPIO();
                }

                incomingFrames = new Queue<EthernetFrame>();
                rxWatchdog = new LimitTimer(parent.Machine.ClockSource, systemClockFrequency, parent, $"DMA Channel {channelNumber}: rx-watchdog", enabled: false, workMode: WorkMode.OneShot, eventEnabled: true, autoUpdate: true, divider: RxWatchdogDivider);
                rxWatchdog.LimitReached += delegate
                {
                    this.Log(LogLevel.Noisy, "Receive: Watchdog reached limit.");
                    rxInterrupt.Value = true;
                    parent.UpdateInterrupts();
                };
            }

            public void Reset()
            {
                rxFinishedRing = true;
                txFinishedRing = true;
                txState = DMAState.Stopped;
                rxState = DMAState.Stopped;
                rxOffset = 0;
                latestTxContext = null;
                rxWatchdog.Reset();
                incomingFrames.Clear();
                rxQueueLength = 0;
                frameAssembler = null;
            }

            public void DefineChannelRegisters(ref Dictionary<long, DoubleWordRegister> map)
            {
                // This is an offset from the start of the DMA block, not from the start of the entire peripheral
                // as the DMA block may be placed in a separate connection region.
                var offset = 0x100 + 0x80 * channelNumber;
                map = map.Concat(new Dictionary<long, DoubleWordRegister>()
                {
                    {(long)RegistersDMAChannel.Control + offset, new DoubleWordRegister(parent)
                        .WithValueField(0, 14, out maximumSegmentSize, name: "DMACCR.MSS (Maximum Segment Size)")
                        .WithReservedBits(14, 2)
                        .WithFlag(16, out programmableBurstLengthTimes8, name: "DMACCR.PBLX8 (8xPBL mode)")
                        .WithReservedBits(17, 1)
                        .WithValueField(18, 3, out descriptorSkipLength, name: "DMACCR.DSL (Descriptor Skip Length)")
                        .WithReservedBits(21, 11)
                    },
                    {(long)RegistersDMAChannel.TransmitControl + offset, new DoubleWordRegister(parent)
                        .WithFlag(0, out startTx, changeCallback: (_, __) =>
                        {
                            if(startTx.Value)
                            {
                                txFinishedRing = txDescriptorRingCurrent.Value == txDescriptorRingTail.Value;
                                StartTx();
                            }
                        },
                        name: "DMACTxCR.ST (Start or Stop Transmission Command)")
                        .WithReservedBits(1, 3)
                        .WithFlag(4, out operateOnSecondPacket, name: "DMACTxCR.OSF (Operate on Second Packet)")
                        .WithReservedBits(5, 7)
                        .WithFlag(12, out tcpSegmentationEnable, name: "DMACTxCR.TSE (TCP Segmentation Enabled)")
                        .WithReservedBits(13, 3)
                        .WithValueField(16, 6, out txProgrammableBurstLength, name: "DMACTxCR.TXPBL (Transmit Programmable Burst Length)")
                        .WithReservedBits(22, 10)
                    },
                    {(long)RegistersDMAChannel.ReceiveControl + offset, new DoubleWordRegister(parent)
                        .WithFlag(0, out startRx, changeCallback: (_, __) =>
                        {
                            if(startRx.Value)
                            {
                                rxFinishedRing = rxDescriptorRingCurrent.Value == rxDescriptorRingTail.Value;
                                StartRx();
                            }
                        },
                        name: "DMACRxCR.SR (Start or Stop Receive Command)")
                        .WithValueField(1, 14, out rxBufferSize, writeCallback: (_, __) =>
                        {
                            if(rxBufferSize.Value % 4 != 0)
                            {
                                this.Log(LogLevel.Warning, "Receive buffer size must be a multiple of 4. Ignoring LSBs, but this behavior is undefined.");
                                rxBufferSize.Value &= ~0x3UL;
                            }
                        },
                        name: "DMACRxCR.RBSZ (Receive Buffer size)")
                        .WithReservedBits(15, 1)
                        .WithValueField(16, 6, out rxProgrammableBurstLength, name: "DMACRxCR.RXPBL (RXPBL)")
                        .WithReservedBits(22, 9)
                        .WithTaggedFlag("DMACRxCR.RPF (DMA Rx Channel Packet Flush)", 31)
                    },
                    {(long)RegistersDMAChannel.TxDescriptorListAddress  + offset, new DoubleWordRegister(parent)
                        .WithValueField(0, 32, out txDescriptorRingStart, writeCallback: (_, __) =>
                        {
                            txDescriptorRingStart.Value &= DMAAddressMask;
                            txDescriptorRingCurrent.Value = txDescriptorRingStart.Value;
                        },
                        name: "DMACTxDLAR.TDESLA (Start of Transmit List)")
                    },
                    {(long)RegistersDMAChannel.RxDescriptorListAddress + offset, new DoubleWordRegister(parent)
                        .WithValueField(0, 32, out rxDescriptorRingStart, writeCallback: (_, __) =>
                        {
                            rxDescriptorRingStart.Value &= DMAAddressMask;
                            rxDescriptorRingCurrent.Value = rxDescriptorRingStart.Value;
                        },
                        name: "DMACRxDLAR.RDESLA (Start of Receive List)")
                    },
                    {(long)RegistersDMAChannel.TxDescriptorTailPointer + offset, new DoubleWordRegister(parent)
                        .WithValueField(0, 32, out txDescriptorRingTail, writeCallback: (previousValue, _) =>
                        {
                            txDescriptorRingTail.Value &= DMAAddressMask;
                            var clearTxFinishedRing = txDescriptorRingTail.Value != txDescriptorRingCurrent.Value;
                            if((txState & DMAState.Suspended) != 0 || clearTxFinishedRing)
                            {
                                txFinishedRing &= !clearTxFinishedRing;
                                StartTx();
                            }
                            this.Log(LogLevel.Debug, $"Transmit Tail register (DMACTxDTPR.TDT) set to: 0x{txDescriptorRingTail.Value:X}");
                        }, name: "DMACTxDTPR.TDT (Transmit Descriptor Tail Pointer)")
                    },
                    {(long)RegistersDMAChannel.RxDescriptorTailPointer + offset, new DoubleWordRegister(parent)
                        .WithValueField(0, 32, out rxDescriptorRingTail, writeCallback: (previousValue, _) =>
                        {
                            rxDescriptorRingTail.Value &= DMAAddressMask;
                            var clearRxFinishedRing = rxDescriptorRingTail.Value != rxDescriptorRingCurrent.Value;
                            if((rxState & DMAState.Suspended) != 0 || clearRxFinishedRing)
                            {
                                rxFinishedRing &= !clearRxFinishedRing;
                                StartRx();
                            }
                            this.Log(LogLevel.Debug, $"Receive Tail register (DMACRxDTPR.RDT) set to: 0x{rxDescriptorRingTail.Value:X}");
                        }, name: "DMACRxDTPR.RDT (Receive Descriptor Tail Pointer)")
                    },
                    {(long)RegistersDMAChannel.TxDescriptorRingLength + offset, new DoubleWordRegister(parent)
                        .WithValueField(0, 10, out txDescriptorRingLength, name: "DMACTxRLR.TDRL (Transmit Descriptor Ring Length)")
                        .WithReservedBits(10, 22)
                    },
                    {(long)RegistersDMAChannel.RxDescriptorRingLength + offset, new DoubleWordRegister(parent)
                        .WithValueField(0, 10, out rxDescriptorRingLength, name: "DMACRxRLR.RDRL (Receive Descriptor Ring Length)")
                        .WithReservedBits(10, 6)
                        .WithValueField(16, 8, out alternateRxBufferSize, name: "DMACRxRLR.ARBS (Alternate Receive Buffer Size)")
                        .WithReservedBits(24, 8)
                    },
                    {(long)RegistersDMAChannel.InterruptEnable + offset, new DoubleWordRegister(parent)
                        .WithFlag(0, out txInterruptEnable, name: "DMACIER.TIE (Transmit Interrupt Enable)")
                        .WithFlag(1, out txProcessStoppedEnable, name: "DMACIER.TXSE (Transmit Stopped Enable)")
                        .WithFlag(2, out txBufferUnavailableEnable, name: "DMACIER.TBUE (Transmit Buffer Unavailable Enable)")
                        .WithReservedBits(3, 3)
                        .WithFlag(6, out rxInterruptEnable, name: "DMACIER.RIE (Receive Interrupt Enable)")
                        .WithFlag(7, out rxBufferUnavailableEnable, name: "DMACIER.RBUE (Receive Buffer Unavailable Enable)")
                        .WithFlag(8, out rxProcessStoppedEnable, name: "DMACIER.RSE (Receive Stopped Enable)")
                        .WithFlag(9, out rxWatchdogTimeoutEnable, name: "DMACIER.RWTE (Receive Watchdog Timeout Enable)")
                        .WithFlag(10, out earlyTxInterruptEnable, name: "DMACIER.ETIE (Early Transmit Interrupt Enable)")
                        .WithFlag(11, out earlyRxInterruptEnable, name: "DMACIER.ERIE (Early Receive Interrupt Enable)")
                        .WithFlag(12, out fatalBusErrorEnable, name: "DMACIER.FBEE (Fatal Bus Error Enable)")
                        .WithFlag(13, out contextDescriptorErrorEnable, name: "DMACIER.CDEE (Context Descriptor Error Enable)")
                        .WithFlag(14, out abnormalInterruptSummaryEnable, name: "DMACIER.AIE (Abnormal Interrupt Summary Enable)")
                        .WithFlag(15, out normalInterruptSummaryEnable, name: "DMACIER.NIE (Normal Interrupt Summary Enable)")
                        .WithReservedBits(16, 16)
                        .WithChangeCallback((_, __) => parent.UpdateInterrupts())
                    },
                    {(long)RegistersDMAChannel.RxInterruptWatchdogTimer + offset, new DoubleWordRegister(parent)
                        .WithValueField(0, 8, out rxWatchdogCounter, changeCallback: (_, __) =>
                        {
                            rxWatchdog.Limit = rxWatchdogCounter.Value;
                        },
                        name: "DMACRxIWTR.RWT (Receive Interrupt Watchdog Timer Count)")
                        .WithReservedBits(8, 8)
                        .WithValueField(16, 2, out rxWatchdogCounterUnit, changeCallback: (_, __) =>
                        {
                            rxWatchdog.Divider = RxWatchdogDivider << (byte)rxWatchdogCounterUnit.Value;
                        },
                        name: "DMACRxIWTR.RWTU (Receive Interrupt Watchdog Timer Count Units)")
                        .WithReservedBits(18, 14)
                    },
                    {(long)RegistersDMAChannel.CurrentApplicationTransmitDescriptor + offset, new DoubleWordRegister(parent)
                        .WithValueField(0, 32, out txDescriptorRingCurrent, FieldMode.Read, name: "DMACCATxDR.CURTDESAPTR (Application Transmit Descriptor Address Pointer)")
                    },
                    {(long)RegistersDMAChannel.CurrentApplicationReceiveDescriptor + offset, new DoubleWordRegister(parent)
                        .WithValueField(0, 32, out rxDescriptorRingCurrent, FieldMode.Read, name: "DMACCARxDR.CURRDESAPTR (Application Receive Descriptor Address Pointer)")
                    },
                    {(long)RegistersDMAChannel.CurrentApplicationTransmitBuffer + offset, new DoubleWordRegister(parent)
                        .WithValueField(0, 32, out txCurrentBuffer, FieldMode.Read, name: "DMACCATxBR.CURTBUFAPTR (Application Transmit Buffer Address Pointer)")
                    },
                    {(long)RegistersDMAChannel.CurrentApplicationReceiveBuffer + offset, new DoubleWordRegister(parent)
                        .WithValueField(0, 32, out rxCurrentBuffer, FieldMode.Read, name: "DMACCARxBR.CURRBUFAPTR (Application Receive Buffer Address Pointer)")
                    },
                    {(long)RegistersDMAChannel.Status + offset, new DoubleWordRegister(parent)
                        .WithFlag(0, out txInterrupt, FieldMode.Read | FieldMode.WriteOneToClear, name: "DMACSR.TI (Transmit Interrupt)")
                        .WithFlag(1, out txProcessStopped, FieldMode.Read | FieldMode.WriteOneToClear, name: "DMACSR.TPS (Transmit Process Stopped)")
                        .WithFlag(2, out txBufferUnavailable, FieldMode.Read | FieldMode.WriteOneToClear, name: "DMACSR.TBU (Transmit Buffer Unavailable)")
                        .WithReservedBits(3, 3)
                        .WithFlag(6, out rxInterrupt, FieldMode.Read | FieldMode.WriteOneToClear, name: "DMACSR.RI (Receive Interrupt)")
                        .WithFlag(7, out rxBufferUnavailable, FieldMode.Read | FieldMode.WriteOneToClear, name: "DMACSR.RBU (Receive Buffer Unavailable)")
                        .WithFlag(8, out rxProcessStopped, FieldMode.Read | FieldMode.WriteOneToClear, name: "DMACSR.RPS (Receive Process Stopped)")
                        .WithFlag(9, out rxWatchdogTimeout, FieldMode.Read | FieldMode.WriteOneToClear, name: "DMACSR.RWT (Receive Watchdog Timeout)")
                        .WithFlag(10, out earlyTxInterrupt, FieldMode.Read | FieldMode.WriteOneToClear, name: "DMACSR.ET (Early Transmit Interrupt)")
                        .WithFlag(11, out earlyRxInterrupt, FieldMode.Read | FieldMode.WriteOneToClear, name: "DMACSR.ER (Early Receive Interrupt)")
                        .WithFlag(12, out fatalBusError, FieldMode.Read | FieldMode.WriteOneToClear, name: "DMACSR.FBE (Fatal Bus Error)")
                        .WithFlag(13, out contextDescriptorError, FieldMode.Read | FieldMode.WriteOneToClear, name: "DMACSR.CDE (Context Descriptor Error)")
                        .WithFlag(14, out abnormalInterruptSummary, FieldMode.Read | FieldMode.WriteOneToClear, name: "DMACSR.AIS (Abnormal Interrupt Summary)")
                        .WithFlag(15, out normalInterruptSummary, FieldMode.Read | FieldMode.WriteOneToClear, name: "DMACSR.NIS (Normal Interrupt Summary)")
                        .WithTag("DMACSR.TEB (Tx DMA Error Bits)", 16, 3)
                        .WithTag("DMACSR.REB (Rx DMA Error Bits)", 19, 3)
                        .WithReservedBits(22, 10)
                        .WithChangeCallback((_, __) => parent.UpdateInterrupts())
                    },
                    {(long)RegistersDMAChannel.MissedFrameCount + offset, new DoubleWordRegister(parent)
                        .WithTag("DMACMFCR.MFC (Dropped Packet Counters)", 0, 11)
                        .WithReservedBits(11, 4)
                        .WithTaggedFlag("DMACMFCR.MFCO (Overflow status of the MFC Counter)", 15)
                        .WithReservedBits(16, 16)
                    }
                }).ToDictionary(x => x.Key, x => x.Value);
            }

            public void ReceiveFrame(EthernetFrame frame)
            {
                if(rxQueueLength + frame.Length > parent.RxQueueSize)
                {
                    parent.IncrementPacketCounter(parent.rxFifoPacketCounter, parent.rxFifoPacketCounterInterrupt);
                    this.Log(LogLevel.Debug, $"Receive: Dropping overflow frame {frame}");
                    parent.UpdateInterrupts();
                    return;
                }

                this.Log(LogLevel.Debug, $"Receive: Incoming frame {frame}");
                incomingFrames.Enqueue(frame);
                rxQueueLength += frame.Bytes.Length;
                StartRx();
            }

            public bool UpdateInterrupts()
            {
                // Depending on the DMA interrupt mode transmit/receive completed condition may not
                // contribute to the common interrupt. Those masks are used to block those conditions from
                // influencing the common interrupt state.
                var txMask = true;
                var rxMask = true;

                if(hasInterrupts)
                {
                    switch(parent.dmaInterruptMode.Value)
                    {
                    case DMAChannelInterruptMode.Pulse:
                        if(txInterrupt.Value)
                        {
                            TxIRQ.Blink();
                            this.Log(LogLevel.Debug, "Blinking TxIRQ");
                        }
                        if(rxInterrupt.Value)
                        {
                            RxIRQ.Blink();
                            this.Log(LogLevel.Debug, "Blinking RxIRQ");
                        }
                        break;
                    case DMAChannelInterruptMode.Level:
                    case DMAChannelInterruptMode.LevelAndReassert:
                    {
                        var txState = txInterrupt.Value && txInterruptEnable.Value && normalInterruptSummaryEnable.Value;
                        var rxState = rxInterrupt.Value && rxInterruptEnable.Value && normalInterruptSummaryEnable.Value;
                        TxIRQ.Set(txState);
                        RxIRQ.Set(rxState);
                        this.Log(LogLevel.Debug, $"TxIRQ: {(txState ? "setting" : "unsetting")}, RxIRQ: {(rxState ? "setting" : "unsetting")}");
                        // In both Level and LevelAndReassert transmit/receive completed conditions are only used for channel specific interrupts
                        // and don't contribute to the common interrupt. Mask their influence
                        txMask = false;
                        rxMask = false;
                        break;
                    }
                    default:
                        this.Log(LogLevel.Warning, $"Invalid interrupt mode value {parent.dmaInterruptMode.Value}");
                        break;
                    }
                }

                normalInterruptSummary.Value |= GetNormalInterruptSummary();
                abnormalInterruptSummary.Value |= (txProcessStopped.Value && txProcessStoppedEnable.Value) ||
                                                  (rxBufferUnavailable.Value && rxBufferUnavailableEnable.Value) ||
                                                  (rxProcessStopped.Value && rxProcessStoppedEnable.Value) ||
                                                  (earlyTxInterrupt.Value && earlyTxInterruptEnable.Value) ||
                                                  (fatalBusError.Value && fatalBusErrorEnable.Value) ||
                                                  (contextDescriptorError.Value && contextDescriptorErrorEnable.Value);

                return (rxWatchdogTimeout.Value && rxWatchdogTimeoutEnable.Value) ||
                       (abnormalInterruptSummary.Value && abnormalInterruptSummaryEnable.Value) ||
                       (GetNormalInterruptSummary(txMask, rxMask) && normalInterruptSummaryEnable.Value);
            }

            public IBusController BusController => parent.BusController;

            public DMATxProcessState DmaTxState => (txState == DMAState.Stopped) ? DMATxProcessState.Stopped : DMATxProcessState.Suspended;

            public DMARxProcessState DmaRxState => (rxState == DMAState.Stopped) ? DMARxProcessState.Stopped :
                                            ((incomingFrames.Count == 0) ? DMARxProcessState.WaitingForPacket : DMARxProcessState.Suspended);

            public bool Interrupts =>
                txInterrupt.Value ||
                txProcessStopped.Value ||
                txBufferUnavailable.Value ||
                rxInterrupt.Value ||
                rxBufferUnavailable.Value ||
                rxProcessStopped.Value ||
                rxWatchdogTimeout.Value ||
                earlyTxInterrupt.Value ||
                earlyRxInterrupt.Value ||
                fatalBusError.Value ||
                abnormalInterruptSummary.Value ||
                normalInterruptSummary.Value;

            public GPIO TxIRQ { get; }

            public GPIO RxIRQ { get; }

            private TxDescriptor GetTxDescriptor()
            {
                var descriptor = new TxDescriptor(this, txDescriptorRingCurrent.Value, parent.BusContext);
                descriptor.Fetch();
                return descriptor;
            }

            private RxDescriptor GetRxDescriptor()
            {
                var descriptor = new RxDescriptor(this, rxDescriptorRingCurrent.Value, parent.BusContext);
                descriptor.Fetch();
                return descriptor;
            }

            private void IncreaseTxDescriptorPointer()
            {
                IncreaseDescriptorPointer(txDescriptorRingCurrent, txDescriptorRingStart, txDescriptorRingLength, "TX");
                txFinishedRing = txDescriptorRingCurrent.Value == txDescriptorRingTail.Value;
            }

            private void IncreaseRxDescriptorPointer()
            {
                IncreaseDescriptorPointer(rxDescriptorRingCurrent, rxDescriptorRingStart, rxDescriptorRingLength, "RX");
                rxFinishedRing = rxDescriptorRingCurrent.Value == rxDescriptorRingTail.Value;
            }

            private void IncreaseDescriptorPointer(IValueRegisterField current, IValueRegisterField start, IValueRegisterField length, string name)
            {
                var size = descriptorSkipLength.Value * (ulong)parent.DMABusWidth + Descriptor.Size;
                var offset = current.Value - start.Value;
                offset += size;
                // The docs state that: "If you want to have 10 descriptors, program it to a value of 0x9" - so it always should be +1 descriptor than obtained from the register
                offset %= (length.Value + 1) * size;
                this.Log(LogLevel.Noisy, $"{name} Descriptor pointer was 0x{current.Value:X}, now is 0x{start.Value + offset:X}, size 0x{size:X}, ring length 0x{length.Value:x}");
                current.Value = start.Value + offset;
            }

            private void TriggerRxWatchdog()
            {
                rxWatchdog.Value = rxWatchdogCounter.Value;
                rxWatchdog.Enabled = rxWatchdogCounter.Value != 0 || rxWatchdogCounterUnit.Value != 0;
            }

            private void StartRx()
            {
                if(!parent.rxEnable.Value)
                {
                    rxState = DMAState.Stopped;
                    this.Log(LogLevel.Noisy, "Receive: Rx DMA is not enabled.");
                    return;
                }
                if(!startRx.Value)
                {
                    rxState = DMAState.Stopped;
                    this.Log(LogLevel.Noisy, "Receive: Rx DMA is not started.");
                    return;
                }
                if(rxState == DMAState.Stopped)
                {
                    rxState = DMAState.Running;
                    rxDescriptorRingCurrent.Value = rxDescriptorRingStart.Value;
                    this.Log(LogLevel.Debug, $"Receive: Starting DMA at 0x{rxDescriptorRingCurrent.Value:X}.");
                }
                else
                {
                    this.Log(LogLevel.Debug, $"Receive: Resuming DMA at 0x{rxDescriptorRingCurrent.Value:X}.");
                }

                if(incomingFrames.Count == 0)
                {
                    this.Log(LogLevel.Noisy, "Receive: No frames to process.");
                    rxState |= DMAState.Suspended;
                    return;
                }
                var frame = incomingFrames.Peek();
                var bytes = frame.Bytes;
                var isFirst = true;
                PTPInfo? ptpInfo = null;
                var insertTimestamp = false;
                while(!rxFinishedRing && parent.rxEnable.Value && startRx.Value)
                {
                    var descriptor = GetRxDescriptor();

                    if(!descriptor.IsOwnedByDMA.Value)
                    {
                        this.Log(LogLevel.Debug, "Receive: Loaded descriptor is not owned by DMA.");
                        rxBufferUnavailable.Value = true;
                        rxState |= DMAState.Suspended;
                        break;
                    }
                    rxState &= ~DMAState.Suspended;
                    var structure = descriptor.GetNormalReadDescriptor();
#if DEBUG
                    this.Log(LogLevel.Noisy, $"Receive: Loaded {structure} from 0x{descriptor.Address:X}.");
#endif

                    var bufferAddress = 0UL;
                    var bufferSize = 0UL;
                    var invalidDescriptor = structure.Buffer1Address == UInt32.MaxValue || structure.Buffer2Address == UInt32.MaxValue;
                    if(!invalidDescriptor && structure.Buffer1Address != 0 && structure.Buffer1AddressValid)
                    {
                        bufferAddress = structure.Buffer1Address;
                        bufferSize = RxBuffer1Size;
                    }
                    else if(!invalidDescriptor && structure.Buffer2Address != 0 && structure.Buffer2AddressValid)
                    {
                        bufferAddress = structure.Buffer2Address;
                        bufferSize = RxBuffer2Size;
                    }
                    else
                    {
                        contextDescriptorError.Value |= invalidDescriptor;
                        this.Log(LogLevel.Debug, "Receive: Loaded descriptor doesn't provide a valid buffer.");
                        structure.OwnerField = DescriptorOwner.Application;
#if DEBUG
                        this.Log(LogLevel.Noisy, $"Receive: Writing {structure} to 0x{descriptor.Address:X}.");
#endif
                        descriptor.SetDescriptor(structure);
                        descriptor.Write();
                        IncreaseRxDescriptorPointer();
                        continue;
                    }
                    rxCurrentBuffer.Value = bufferAddress;

                    if(isFirst)
                    {
                        earlyRxInterrupt.Value = true;
                        parent.UpdateInterrupts();
                    }

                    if(rxOffset >= (ulong)bytes.Length)
                    {
                        if(insertTimestamp)
                        {
                            var contextStructure = descriptor.GetAsContextDescriptor();
                            contextStructure.ContextTypeField = true;
                            contextStructure.OwnerField = DescriptorOwner.Application;
                            parent.GetTimestamp(out var seconds, out var nanoseconds);
                            contextStructure.ReceivePacketTimestamp = (seconds << 32) | nanoseconds;
#if DEBUG
                            this.Log(LogLevel.Noisy, $"Receive: Writing {contextStructure} to 0x{descriptor.Address:X}.");
#endif
                            descriptor.SetDescriptor(contextStructure);
                            descriptor.Write();
                            IncreaseRxDescriptorPointer();
                        }
                        ptpInfo = null;
                        insertTimestamp = false;

                        rxOffset = 0;
                        incomingFrames.Dequeue();
                        rxQueueLength -= bytes.Length;

                        if(incomingFrames.Count == 0)
                        {
                            this.Log(LogLevel.Noisy, "Receive: Finished handling frame, no more frames to process.");
                            break;
                        }
                        this.Log(LogLevel.Noisy, "Receive: Finished handling frame, processing next frame.");
                        frame = incomingFrames.Peek();
                        isFirst = true;
                        bytes = frame.Bytes;
                        continue;
                    }

                    var bytesWritten = Math.Min((ulong)bytes.Length - rxOffset, bufferSize);
                    parent.Bus.WriteBytes(bytes, bufferAddress, (int)rxOffset, (long)bytesWritten, true, parent.BusContext);
                    this.Log(LogLevel.Noisy, $"Receive: Writing frame[0x{rxOffset:X}, 0x{rxOffset + bytesWritten:X}) at 0x{bufferAddress:X}.");
                    rxOffset += bytesWritten;

                    var writeBackStructure = descriptor.GetAsNormalWriteBackDescriptor();
                    writeBackStructure.OwnerField = DescriptorOwner.Application;
                    writeBackStructure.FirstDescriptor = isFirst;
                    writeBackStructure.LastDescriptor = rxOffset == (ulong)bytes.Length;
                    writeBackStructure.ContextTypeField = false; ;
                    writeBackStructure.ReceiveStatusSegment0Valid = true;
                    writeBackStructure.ReceiveStatusSegment1Valid = true;
                    writeBackStructure.ReceiveStatusSegment2Valid = true;
                    isFirst = false;

                    writeBackStructure.PacketLength = (uint)bytes.Length;
                    writeBackStructure.OuterVlanTag = 0x0;
                    writeBackStructure.InnerVlanTag = 0x0;
                    writeBackStructure.OamSubtypeCodeOrMACControlPacketOpcode = (uint)frame.UnderlyingPacket.Type;
                    writeBackStructure.Ipv4HeaderPresent = frame.UnderlyingPacket.Type == EthernetPacketType.IpV4;
                    writeBackStructure.Ipv6HeaderPresent = frame.UnderlyingPacket.Type == EthernetPacketType.IpV6;

                    // Validate IP header checksum if checksum offload is enabled
                    writeBackStructure.IpHeaderError = false;
                    writeBackStructure.IpChecksumBypassed = !parent.checksumOffloadEnable.Value;
                    if(parent.checksumOffloadEnable.Value && writeBackStructure.Ipv4HeaderPresent)
                    {
                        var ipv4Packet = (IPv4Packet)frame.UnderlyingPacket.PayloadPacket;
                        writeBackStructure.IpHeaderError = !ipv4Packet.ValidChecksum;
                    }

                    if(writeBackStructure.Ipv4HeaderPresent || writeBackStructure.Ipv6HeaderPresent)
                    {
                        switch(((IpPacket)frame.UnderlyingPacket.PayloadPacket).NextHeader)
                        {
                        case IPProtocolType.UDP:
                            writeBackStructure.PayloadType = PayloadType.UDP;
                            break;
                        case IPProtocolType.TCP:
                            writeBackStructure.PayloadType = PayloadType.TCP;
                            break;
                        case IPProtocolType.ICMP:
                        case IPProtocolType.ICMPV6:
                            writeBackStructure.PayloadType = PayloadType.ICMP;
                            break;
                        case IPProtocolType.IGMP:
                            if(!writeBackStructure.Ipv4HeaderPresent)
                            {
                                goto default;
                            }
                            writeBackStructure.PayloadType = PayloadType.IGMPIPV4;
                            break;
                        default:
                            writeBackStructure.PayloadType = PayloadType.Unknown;
                            break;
                        }
                    }

                    // NOTE: VLAN tagging is not supported by PacketDotNet, the `Type` may contain a VLAN tag
                    switch(frame.UnderlyingPacket.Type)
                    {
                    case EthernetPacketType.Arp:
                        writeBackStructure.LengthTypeField = PacketKind.ARPRequest;
                        break;
                    case EthernetPacketType.MacControl:
                        writeBackStructure.LengthTypeField = PacketKind.MACControlPacket;
                        break;
                    case EthernetPacketType.VLanTaggedFrame:
                        writeBackStructure.LengthTypeField = PacketKind.TypePacketWithVLANTag;
                        break;
                    case EthernetPacketType.ProviderBridging:
                        writeBackStructure.LengthTypeField = PacketKind.TypePacketWithDoubleVLANTag;
                        break;
                    case EthernetPacketType.ConnectivityFaultManagementOrOperationsAdministrationManagement:
                        writeBackStructure.LengthTypeField = PacketKind.OAMPacket;
                        break;
                    default:
                        writeBackStructure.LengthTypeField = (uint)frame.UnderlyingPacket.Type < EtherTypeMinimalValue ? PacketKind.LengthPacket : PacketKind.TypePacket;
                        break;
                    }

                    if(writeBackStructure.LastDescriptor)
                    {
                        if(parent.enableTimestamp.Value)
                        {
                            var parsePtp = false;
                            switch(frame.UnderlyingPacket.Type)
                            {
                            case EthernetPacketType.PrecisionTimeProtocol:
                                parsePtp = parent.processPtpOverEthernet.Value;
                                break;
                            case EthernetPacketType.IpV4:
                                parsePtp = parent.processPtpOverIpv4.Value;
                                break;
                            case EthernetPacketType.IpV6:
                                parsePtp = parent.processPtpOverIpv6.Value;
                                break;
                            }
                            ptpInfo = parsePtp ? PTPInfo.FromFrame(frame, parent.usedPtpVersion.Value) : null;
                            insertTimestamp = parent.enableTimestamp.Value && (ptpInfo != null || parent.enableTimestampForAll.Value);
                        }
                        else
                        {
                            ptpInfo = null;
                            insertTimestamp = false;
                        }
                    }

                    writeBackStructure.TimestampAvailable = insertTimestamp;
                    writeBackStructure.PtpMessageType = ptpInfo?.MessageType ?? PTPMessageType.NoPTPMessageReceived;
                    writeBackStructure.PtpPacketType = (ptpInfo?.Transport ?? PTPInfo.TransportType.IpV4) == PTPInfo.TransportType.Ethernet;
                    writeBackStructure.PtpVersion = ptpInfo?.Version ?? PTPVersion.IEEE1588version1;
                    writeBackStructure.TimestampDropped = false;
                    writeBackStructure.DribbleBitError = false;
                    writeBackStructure.ReceiveError = false;
                    writeBackStructure.OverflowError = false;
                    writeBackStructure.ReceiveWatchdogTimeout = false;
                    writeBackStructure.GiantPacket = false;
                    writeBackStructure.CrcError = parent.crcCheckDisable.Value ? false : !EthernetFrame.CheckCRC(bytes);

                    // Validate payload checksum if checksum offload is enabled
                    writeBackStructure.IpPayloadError = false;
                    if(parent.checksumOffloadEnable.Value && (writeBackStructure.Ipv4HeaderPresent || writeBackStructure.Ipv6HeaderPresent))
                    {
                        var ipPacket = (IpPacket)frame.UnderlyingPacket.PayloadPacket;
                        if(ipPacket.PayloadPacket is TcpPacket tcpPacket)
                        {
                            writeBackStructure.IpPayloadError = !tcpPacket.ValidChecksum;
                        }
                        else if(ipPacket.PayloadPacket is UdpPacket udpPacket)
                        {
                            // UDP checksum is optional in IPv4, mandatory in IPv6
                            if(udpPacket.Checksum != 0 || writeBackStructure.Ipv6HeaderPresent)
                            {
                                writeBackStructure.IpPayloadError = !udpPacket.ValidChecksum;
                            }
                        }
                        // Note: ICMP checksum validation could be added here if PacketDotNet supports it
                    }

                    writeBackStructure.ErrorSummary = new bool[]
                    {
                        writeBackStructure.DribbleBitError,
                        writeBackStructure.ReceiveError,
                        writeBackStructure.OverflowError,
                        writeBackStructure.ReceiveWatchdogTimeout,
                        writeBackStructure.GiantPacket,
                        writeBackStructure.CrcError,
                    }.Any(x => x);
#if DEBUG
                    this.Log(LogLevel.Noisy, $"Receive: Writing {writeBackStructure} to 0x{descriptor.Address:X}.");
#endif
                    descriptor.SetDescriptor(writeBackStructure);
                    descriptor.Write();
                    IncreaseRxDescriptorPointer();

                    if(!writeBackStructure.LastDescriptor)
                    {
                        continue;
                    }

                    if(structure.InterruptOnCompletion)
                    {
                        rxInterrupt.Value = true;
                        rxWatchdog.Enabled = false;
                    }
                    else
                    {
                        TriggerRxWatchdog();
                    }
                    earlyRxInterrupt.Value = false;
                    parent.UpdateRxCounters(frame, writeBackStructure);
                    this.Log(LogLevel.Noisy, "Receive: Frame fully processed.");
                }
                if(!parent.rxEnable.Value || !startRx.Value)
                {
                    rxProcessStopped.Value = true;
                    rxState = DMAState.Stopped;
                    this.Log(LogLevel.Debug, $"Receive: Stopping Rx DMA at 0x{rxDescriptorRingCurrent.Value:X}.");
                }
                else
                {
                    if(rxFinishedRing)
                    {
                        this.Log(LogLevel.Noisy, "Receive: Descriptor ring is empty.");
                    }
                    rxBufferUnavailable.Value |= rxFinishedRing || incomingFrames.Count != 0;
                    rxState |= DMAState.Suspended;
                    this.Log(LogLevel.Debug, $"Receive: Suspending Rx DMA at 0x{rxDescriptorRingCurrent.Value:X}.");
                }
                parent.UpdateInterrupts();
            }

            private void StartTx()
            {
                if(!parent.txEnable.Value)
                {
                    txState = DMAState.Stopped;
                    this.Log(LogLevel.Noisy, "Transmission: Tx DMA is not enabled.");
                    return;
                }
                if(!startTx.Value)
                {
                    txState = DMAState.Stopped;
                    this.Log(LogLevel.Noisy, "Transmission: Tx DMA is not started.");
                    return;
                }
                if(txState == DMAState.Stopped)
                {
                    txState |= DMAState.Running;
                    txDescriptorRingCurrent.Value = txDescriptorRingStart.Value;
                    this.Log(LogLevel.Debug, $"Transmission: Starting Tx DMA at 0x{txDescriptorRingCurrent.Value:X}.");
                }
                else
                {
                    this.Log(LogLevel.Debug, $"Transmission: Resuming Tx DMA at 0x{txDescriptorRingCurrent.Value:X}.");
                }

                while(!txFinishedRing && parent.txEnable.Value && startTx.Value)
                {
                    var descriptor = GetTxDescriptor();

                    if(!descriptor.IsOwnedByDMA.Value)
                    {
                        this.Log(LogLevel.Debug, "Transmission: Loaded descriptor is not owned by DMA.");
                        txProcessStopped.Value = true;
                        txBufferUnavailable.Value = true;
                        txState |= DMAState.Suspended;
                        this.Log(LogLevel.Debug, $"Transmission: Suspending Tx DMA at 0x{txDescriptorRingCurrent.Value:X}.");
                        break;
                    }
                    txState &= ~DMAState.Suspended;
                    if(descriptor.Type.Is<TxDescriptor.NormalReadDescriptor>())
                    {
                        var structure = descriptor.GetNormalReadDescriptor();
#if DEBUG
                        this.Log(LogLevel.Noisy, $"Transmission: Loaded {structure} from 0x{descriptor.Address:X}.");
#endif
                        if(frameAssembler == null && !structure.FirstDescriptor)
                        {
                            this.Log(LogLevel.Warning, "Transmission: Building frame without first descriptor.");
                            break;
                        }
                        else if(frameAssembler != null && structure.FirstDescriptor)
                        {
                            this.Log(LogLevel.Warning, "Transmission: Building new frame without clearing last frame.");
                        }

                        var buffer = structure.FetchBuffer1OrHeader(parent.Bus, parent.BusContext);
                        txCurrentBuffer.Value = structure.Buffer1OrHeaderAddress;
                        var tsoEnabled = structure.TcpSegmentationEnable && tcpSegmentationEnable.Value;

                        MACAddress? sourceAddress = null;
                        switch(structure.SourceAddressControl)
                        {
                        case DescriptorSourceAddressOperation.MACAddressRegister0Insert:
                        case DescriptorSourceAddressOperation.MACAddressRegister0Replace:
                            sourceAddress = parent.MAC0;
                            break;
                        case DescriptorSourceAddressOperation.MACAddressRegister1Insert:
                        case DescriptorSourceAddressOperation.MACAddressRegister1Replace:
                            sourceAddress = parent.MAC1;
                            break;
                        default:
                            sourceAddress = null;
                            break;
                        }

                        if(!sourceAddress.HasValue)
                        {
                            switch(parent.sourceAddressOperation.Value)
                            {
                            case RegisterSourceAddressOperation.MACAddressRegister0Insert:
                            case RegisterSourceAddressOperation.MACAddressRegister0Replace:
                                sourceAddress = parent.MAC0;
                                break;
                            case RegisterSourceAddressOperation.MACAddressRegister1Insert:
                            case RegisterSourceAddressOperation.MACAddressRegister1Replace:
                                sourceAddress = parent.MAC1;
                                break;
                            case RegisterSourceAddressOperation.MACAddressFromInputSignals:
                                if(!parent.externalMacAddress.HasValue)
                                {
                                    this.Log(LogLevel.Warning, "Attempted to use external MAC address, but no address was provided");
                                }
                                else
                                {
                                    sourceAddress = parent.externalMacAddress;
                                }
                                break;
                            default:
                                this.Log(LogLevel.Error, "Using a reserved value in ETH_MACCR.SARC register.");
                                break;
                            }
                        }

                        if(structure.FirstDescriptor)
                        {
                            if(tsoEnabled)
                            {
                                frameAssembler = new FrameAssembler(
                                    parent,
                                    buffer,
                                    (uint)maximumSegmentSize.Value,
                                    latestTxContext,
                                    true, // TSO always requires checksum offload
                                    parent.SendFrame,
                                    sourceAddress
                                );
                                buffer = structure.FetchBuffer2OrBuffer1(parent.Bus, parent.BusContext);
                                txCurrentBuffer.Value = structure.Buffer2orBuffer1Address;
                            }
                            else
                            {
                                frameAssembler = new FrameAssembler(
                                    parent,
                                    structure.CrcPadControl,
                                    structure.ChecksumControl, // TX checksum insertion is controlled by descriptor CIC field, not MACCR.IPC (RX-only)
                                    parent.SendFrame
                                );
                            }
                        }
                        if(structure.Buffer2Length != 0 && !tsoEnabled)
                        {
                            // Though it's not clearly stated in the documentation, the STM driver
                            // expects buffer2 to be valid even with TSO disabled. In this case,
                            // concatenate two buffers when assembling frame to be sent.
                            frameAssembler.PushPayload(buffer);
                            buffer = structure.FetchBuffer2OrBuffer1(parent.Bus, parent.BusContext);
                            txCurrentBuffer.Value = structure.Buffer2orBuffer1Address;
                        }
                        frameAssembler.PushPayload(buffer);
                        earlyTxInterrupt.Value = true;

                        if(!structure.LastDescriptor)
                        {
                            txState |= DMAState.ProcessingIntermediate;
                            var writeBackIntermediateStructure = new TxDescriptor.NormalWriteBackDescriptor();
                            writeBackIntermediateStructure.OwnerField = DescriptorOwner.Application;
#if DEBUG
                            this.Log(LogLevel.Noisy, $"Transmission: Writing intermediate {writeBackIntermediateStructure} to 0x{descriptor.Address:X}.");
#endif
                            descriptor.SetDescriptor(writeBackIntermediateStructure);
                            descriptor.Write();
                            IncreaseTxDescriptorPointer();
                            continue;
                        }

                        frameAssembler.FinalizeAssembly();
                        frameAssembler = null;

                        if((txState & DMAState.ProcessingSecond) == 0 && operateOnSecondPacket.Value)
                        {
                            txState |= DMAState.ProcessingSecond;
                            // Even with OSP mode we do nothing more here!
                            // In OSP mode the DMA is expected to:
                            // * fetch the second frame without needing to wait for the status of first descriptor
                            // * wait for the status of the first frame before writing it back
                            // * and repeat
                            // We can immediately close the first descriptor as at this point that frame
                            // has already been transmitted, so we can write back the status and fetch the second descriptor
                            // in the next loop iteration if it is available. So for this model OSP mode is a no-op due
                            // to instant frame transmission.
                        }

                        var writeBackStructure = new TxDescriptor.NormalWriteBackDescriptor();
                        writeBackStructure.IpHeaderError = false;
                        writeBackStructure.DeferredBit = false;
                        writeBackStructure.UnderflowError = structure.Buffer1OrHeaderAddress == 0x0 || structure.HeaderOrBuffer1Length == 0x0;
                        writeBackStructure.ExcessiveDeferral = false;
                        writeBackStructure.CollisionCount = false;
                        writeBackStructure.ExcessiveCollision = false;
                        writeBackStructure.LateCollision = false;
                        writeBackStructure.NoCarrier = false;
                        writeBackStructure.LossOfCarrier = false;
                        // Payload checksum errors are reported on RX path, but TX path report is not implemented yet by this model
                        writeBackStructure.PayloadChecksumError = false;
                        writeBackStructure.PacketFlushed = false;
                        writeBackStructure.JabberTimeout = false;
                        writeBackStructure.ErrorSummary = new bool[]
                        {
                            writeBackStructure.IpHeaderError,
                            writeBackStructure.JabberTimeout,
                            writeBackStructure.PacketFlushed,
                            writeBackStructure.PayloadChecksumError,
                            writeBackStructure.LossOfCarrier,
                            writeBackStructure.NoCarrier,
                            writeBackStructure.LateCollision,
                            writeBackStructure.ExcessiveCollision,
                            writeBackStructure.ExcessiveDeferral,
                            writeBackStructure.UnderflowError,
                        }.Any(x => x);
                        writeBackStructure.TxTimestampCaptured = false;
                        writeBackStructure.OwnerField = DescriptorOwner.Application;
                        writeBackStructure.FirstDescriptor = structure.FirstDescriptor;
                        writeBackStructure.LastDescriptor = structure.LastDescriptor;

                        if(structure.TransmitTimestampEnable && parent.enableTimestamp.Value)
                        {
                            writeBackStructure.TxTimestampCaptured = true;
                            parent.GetTimestamp(out var seconds, out var nanoseconds);
                            writeBackStructure.TxPacketTimestamp = (seconds << 32) | nanoseconds;
                        }
#if DEBUG
                        this.Log(LogLevel.Noisy, $"Transmission: Writing {writeBackStructure} to 0x{descriptor.Address:X}.");
#endif
                        descriptor.SetDescriptor(writeBackStructure);

                        if(structure.InterruptOnCompletion)
                        {
                            txInterrupt.Value = true;
                        }
                    }
                    else if(descriptor.Type.Is<TxDescriptor.ContextDescriptor>())
                    {
                        var structure = descriptor.GetContextDescriptor();
                        latestTxContext = structure;
#if DEBUG
                        this.Log(LogLevel.Noisy, $"Transmission: Loaded {structure} from 0x{descriptor.Address:X}.");
#endif
                        if(structure.OneStepTimestampCorrectionEnable && structure.OneStepTimestampCorrectionInputOrMaximumSegmentSizeValid)
                        {
                            this.Log(LogLevel.Error, "Transmission: Timestamping is not supported. One Step Timestamp Correction failed.");
                        }
                        structure.OwnerField = DescriptorOwner.Application;
#if DEBUG
                        this.Log(LogLevel.Noisy, $"Transmission: Writing {structure} to 0x{descriptor.Address:X}.");
#endif
                        descriptor.SetDescriptor(structure);
                    }
                    else
                    {
                        throw new UnreachableException();
                    }
                    descriptor.Write();
                    IncreaseTxDescriptorPointer();
                }

                if(txFinishedRing)
                {
                    txBufferUnavailable.Value = true;
                    txState |= DMAState.Suspended;
                    this.Log(LogLevel.Debug, "Transmission: Descriptor ring is empty.");
                }
                if(!parent.txEnable.Value || !startTx.Value)
                {
                    txState = DMAState.Stopped;
                    txProcessStopped.Value = true;
                    this.Log(LogLevel.Debug, $"Transmission: Stopping Tx DMA at 0x{txDescriptorRingCurrent.Value:X}.");
                }
                parent.UpdateInterrupts();
            }

            private void Log(LogLevel level, [InterpolatedStringHandlerArgument(nameof(level))] Logger.LogInterpolatedStringHandler handler)
            {
                handler.AddPrefix(level, $"DMA Channel {channelNumber}: ");
                parent.Log(level, handler);
            }

            private bool GetNormalInterruptSummary(bool txMask = true, bool rxMask = true)
            {
                return (txMask && txInterrupt.Value && txInterruptEnable.Value) ||
                       (txBufferUnavailable.Value && txBufferUnavailableEnable.Value) ||
                       (rxMask && rxInterrupt.Value && rxInterruptEnable.Value) ||
                       (earlyRxInterrupt.Value && earlyRxInterruptEnable.Value);
            }

            private ulong RxBuffer1Size => alternateRxBufferSize.Value == 0 ? rxBufferSize.Value : alternateRxBufferSize.Value;

            private ulong RxBuffer2Size => rxBufferSize.Value;

            // TODO: Maybe remove those:
            private ulong ProgrammableBurstLengthMultiplier => programmableBurstLengthTimes8.Value ? 8UL : 1UL;

            private ulong TxProgrammableBurstLength => txProgrammableBurstLength.Value * ProgrammableBurstLengthMultiplier;

            private ulong RxProgrammableBurstLength => rxProgrammableBurstLength.Value * ProgrammableBurstLengthMultiplier;

            private ulong DMAAddressMask => parent.DMABusWidth switch
            {
                BusWidth.Bits32 => ~(ulong)0b111,
                BusWidth.Bits64 => ~(ulong)0b1111,
                BusWidth.Bits128 => ~(ulong)0b11111,
                _ => throw new NotImplementedException()
            };

            private IValueRegisterField maximumSegmentSize;
            private IFlagRegisterField programmableBurstLengthTimes8;
            private IValueRegisterField descriptorSkipLength;
            private IFlagRegisterField startTx;
            private IFlagRegisterField operateOnSecondPacket;
            private IFlagRegisterField tcpSegmentationEnable;
            private IValueRegisterField txProgrammableBurstLength;
            private IFlagRegisterField startRx;
            private IValueRegisterField rxBufferSize;
            private IValueRegisterField rxProgrammableBurstLength;
            private IValueRegisterField txDescriptorRingStart;
            private IValueRegisterField rxDescriptorRingStart;
            private IValueRegisterField txDescriptorRingTail;
            private IValueRegisterField rxDescriptorRingTail;
            private IValueRegisterField txDescriptorRingLength;
            private IValueRegisterField rxDescriptorRingLength;
            private IValueRegisterField alternateRxBufferSize;
            private IValueRegisterField txDescriptorRingCurrent;
            private IValueRegisterField rxDescriptorRingCurrent;
            private IValueRegisterField txCurrentBuffer;
            private IValueRegisterField rxCurrentBuffer;

            private IFlagRegisterField txInterruptEnable;
            private IFlagRegisterField txProcessStoppedEnable;
            private IFlagRegisterField txBufferUnavailableEnable;
            private IFlagRegisterField rxInterruptEnable;
            private IFlagRegisterField rxBufferUnavailableEnable;
            private IFlagRegisterField rxProcessStoppedEnable;
            private IFlagRegisterField rxWatchdogTimeoutEnable;
            private IFlagRegisterField earlyTxInterruptEnable;
            private IFlagRegisterField earlyRxInterruptEnable;
            private IFlagRegisterField fatalBusErrorEnable;
            private IFlagRegisterField contextDescriptorErrorEnable;
            private IFlagRegisterField abnormalInterruptSummaryEnable;
            private IValueRegisterField rxWatchdogCounter;
            private IValueRegisterField rxWatchdogCounterUnit;
            private IFlagRegisterField normalInterruptSummaryEnable;
            private IFlagRegisterField txInterrupt;
            private IFlagRegisterField txProcessStopped;
            private IFlagRegisterField txBufferUnavailable;
            private IFlagRegisterField rxInterrupt;
            private IFlagRegisterField rxBufferUnavailable;
            private IFlagRegisterField rxProcessStopped;
            private IFlagRegisterField rxWatchdogTimeout;
            private IFlagRegisterField earlyTxInterrupt;
            private IFlagRegisterField earlyRxInterrupt;
            private IFlagRegisterField fatalBusError;
            private IFlagRegisterField contextDescriptorError;
            private IFlagRegisterField abnormalInterruptSummary;
            private IFlagRegisterField normalInterruptSummary;

            private FrameAssembler frameAssembler;

            private bool rxFinishedRing = true;
            private bool txFinishedRing = true;
            private DMAState txState = DMAState.Stopped;
            private DMAState rxState = DMAState.Stopped;
            private ulong rxOffset;
            private TxDescriptor.ContextDescriptor? latestTxContext;
            private int rxQueueLength;

            private readonly Queue<EthernetFrame> incomingFrames;
            private readonly LimitTimer rxWatchdog;

            private readonly SynopsysDWCEthernetQualityOfService parent;
            private readonly int channelNumber;
            private readonly bool hasInterrupts;
        }

        protected enum DMAChannelInterruptMode
        {
            Pulse            = 0b00,
            Level            = 0b01,
            LevelAndReassert = 0b10,
            Reserved         = 0b11,
        }

        private enum DMAState
        {
            Stopped = 0,
            Running = 1,
            ProcessingIntermediate = 2,
            ProcessingSecond = 4,
            Suspended = 8,
        }
    }
}
