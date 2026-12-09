//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

#nullable enable

using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Analog;
using Antmicro.Renode.Utilities;
using Antmicro.Renode.Utilities.Packets;

namespace Antmicro.Renode.Peripherals.Miscellaneous;

public class S32K3XX_BCTU : BasicDoubleWordPeripheral, IKnownSize, IGPIOReceiver
{
    public S32K3XX_BCTU(IMachine machine, S32K3XX_ADC[] adcs, int fifo1Size = 16, int fifo2Size = 8) : base(machine)
    {
        if(adcs.Length != NumberOfADCs)
        {
            throw new ConstructionException($"The BCTU needs to be connected to exactly 3 ADCs, {adcs.Length} provided");
        }
        this.adcs = new ADCWithState[NumberOfADCs];
        for(var i = 0; i < NumberOfADCs; i++)
        {
            this.adcs[i] = new ADCWithState(adcs[i]);
        }
        fifoSizes = [fifo1Size, fifo2Size];
        for(var i = 0; i < NumberOfFIFOs; i++)
        {
            fifos[i] = new Queue<TriggerResult>();
        }

        for(var i = 0; i < NumberOfTriggers; i++)
        {
            triggers[i] = new Trigger(i, this);
        }

        // Register definitions
        Registers.ModuleConfiguration.Define(this)
            .WithFlag(31, mode: FieldMode.Write, writeCallback: (_, value) =>
            {
                if(value)
                {
                    this.Reset();
                }
            }, name: "Software_Reset")
            .WithTaggedFlag("MDIS", 30) // Low-power state not modeled
            .WithFlag(29, out freezeHardwareTriggers, name: "FRZ")
            .WithReservedBits(27, 2)
            .WithFlag(26, out globalTriggerEnable, name: "GTRGEN")
            .WithReservedBits(19, 7)
            .WithFlags(16, NumberOfADCs, out dmaEnables, name: "DMAn")
            .WithReservedBits(8, 8)
            .WithFlag(7, out triggerInterruptEnable, name: "TRGEN")
            .WithReservedBits(6, 1)
            .WithFlag(5, out conversionListInterruptEnable, name: "LIST_IEN")
            .WithReservedBits(3, 2)
            .WithFlags(0, NumberOfADCs, out adcInterruptEnables, name: "IENn")
            .WithChangeCallback((_, _) =>
            {
                UpdateInterrupts();
                DispatchAll();
            })
        ;
        Registers.ModuleStatus.Define(this)
            // This register is split in two parts, the high bits have w1c bits that clear the lower ones. To keep the null checker happy, do the lower block first
            .WithFlag(15, out triggerFlag, mode: FieldMode.Read, name: "TRGF")
            .WithReservedBits(11, 4)
            .WithFlags(8, NumberOfADCs, out conversionListLastConversionFlags, mode: FieldMode.Read, name: "LISTn_LAST")
            .WithReservedBits(7, 1)
            .WithFlags(4, NumberOfADCs, out dataOverrunFlags, mode: FieldMode.Read, name: "DATAOVRn")
            .WithReservedBits(3, 1)
            .WithFlags(0, NumberOfADCs, out newDataFlags, mode: FieldMode.Read, name: "NDATAn")
            // High block
            .WithFlag(31, FieldMode.Write, writeCallback: (_, value) =>
            {
                if(value)
                {
                    triggerFlag.Value = false;
                }
            }, name: "TRGF_CLR")
            .WithReservedBits(27, 4)
            .WithFlags(24, NumberOfADCs, mode: FieldMode.Write, writeCallback: (index, _, value) =>
            {
                if(value)
                {
                    conversionListLastConversionFlags[index].Value = false;
                }
            }, name: "LISTn_Last_CLR")
            .WithReservedBits(23, 1)
            .WithFlags(20, NumberOfADCs, mode: FieldMode.Write, writeCallback: (index, _, value) =>
            {
                if(value)
                {
                    dataOverrunFlags[index].Value = false;
                }
            }, name: "DATAOVRn_CLR")
            .WithReservedBits(19, 1)
            .WithFlags(16, NumberOfADCs, mode: FieldMode.Write, writeCallback: (index, _, value) =>
            {
                if(value)
                {
                    newDataFlags[index].Value = false;
                }
            }, name: "NDATAn_CLR")
            .WithWriteCallback((_, _) => UpdateInterrupts())
        ;
        Registers.TriggerConfiguration0.Define32Many(this, NumberOfTriggers, (reg, i) =>
        {
            reg
                .WithFlag(31, out triggerLoop[i], name: "LOOP", changeCallback: (old_value, new_value) =>
                {
                    // The driver stops a looping trigger by clearing and then setting this flag again
                    // So a negative edge clears the ShouldLoop field in the trigger
                    // This is not mentioned in the TRM, but we follow what the driver expects
                    if(old_value && !new_value)
                    {
                        triggers[i].ShouldLoop = false;
                    }
                })
                .WithEnumField(28, 3, out triggerDataDestination[i], name: "DATA_DEST")
                .WithReservedBits(16, 12)
                .WithFlag(15, out triggerEnables[i], name: "TRIGEN")
                .WithTaggedFlag("TRG_FLAG", 14)
                .WithFlag(13, out triggerResolutions[i], name: "TRS")
                .WithReservedBits(11, 2)
                .WithFlags(8, NumberOfADCs, out triggerADCSelect[i], name: "ADC_SELn")
                .WithReservedBits(7, 1)
                .WithValueField(0, 7, out triggerChannelOrLadder[i], name: "CHANNEL_VALUE_OR_LADDER")
                .WithChangeCallback((_, value) =>
                {
                    // Model does not support multiple simultaneous conversions, so log a warning if more than one is set
                    if(BitHelper.GetValue(value, 8, NumberOfADCs) != 0 && !BitHelper.IsOneHot(BitHelper.GetValue(value, 8, NumberOfADCs)))
                    {
                        this.WarningLog($"Attempted to configure trigger {i} for multiple simultaneous conversions. This is not supported in the model, only the lowest numbered ADC will trigger");
                    }
                })
            ;
        }, name: "TRGCFG_n");
        Registers.SoftwareTrigger1.Define32Many(this, 2, (reg, regNumber) =>
        {
            for(var i = 0; i < 32; i++)
            {
                var i_local = i; // Local for lambda capture
                reg.WithFlag(i, out softwareTriggers[i + (regNumber * 32)], mode: FieldMode.Read | FieldMode.Set, name: $"SFTRGR{i + (regNumber * 32)}",
                changeCallback: (_, new_value) =>
                {
                    // To match the behavior the driver expects, we latch LOOP when a trigger is started
                    // See the LOOP field for more info
                    if(new_value)
                    {
                        triggers[i_local].ShouldLoop = triggerLoop[i_local].Value;
                    }
                });
            }
            reg.WithChangeCallback((_, _) => DispatchAll());
        });
        var softwareTrigger3Reg = Registers.SoftwareTrigger3.Define(this)
            .WithReservedBits(8, 24);
        for(var i = 0; i < 8; i++)
        {
            softwareTrigger3Reg.WithFlag(i, out softwareTriggers[i + 64], mode: FieldMode.Read | FieldMode.Set, name: $"SFTRGR{i + 64}");
        }
        softwareTrigger3Reg.WithChangeCallback((_, _) => DispatchAll());
        Registers.ADC0ResultData.Define32Many(this, NumberOfADCs, (reg, i) =>
        {
            reg
                .WithValueField(25, 7, out resultTriggerSource[i], mode: FieldMode.Read, name: "TRG_SRC")
                .WithValueField(18, 7, out resultChannel[i], mode: FieldMode.Read, name: "CH")
                .WithFlag(17, out resultListFlag[i], mode: FieldMode.Read, name: "LIST")
                .WithFlag(16, out resultLastFlag[i], mode: FieldMode.Read, name: "LAST")
                .WithReservedBits(15, 1)
                .WithValueField(0, 15, out resultADCData[i], mode: FieldMode.Read, name: "ADC_DATA")
            ;
        }, name: "ADCnDR");

        Registers.CLSizeStatus.Define(this)
            .WithReservedBits(8, 24)
            .WithValueField(0, 8, mode: FieldMode.Read, valueProviderCallback: (_) => NumberOfConversionListEntries, name: "LISTSZ")
        ;
        Registers.CLChannelAddress0.Define32Many(this, NumberOfConversionListEntries / 2, (reg, i) =>
        {
            reg
                .WithFlag(31, out clLastChannelFlags[2 * i], name: $"LAST_{2 * i}")
                .WithFlag(30, out clWaitOnTriggerFlag[2 * i], name: $"NEXT_CH_WAIT_ON_TRIG_{2 * i}")
                .WithReservedBits(23, 7)
                .WithValueField(16, 7, out clADCChannelSelection[2 * i], name: $"ADC_CH_{2 * i}")
                .WithFlag(15, out clLastChannelFlags[(2 * i) + 1], name: $"LAST_{(2 * i) + 1}")
                .WithFlag(14, out clWaitOnTriggerFlag[(2 * i) + 1], name: $"NEXT_CH_WAIT_ON_TRIG_{(2 * i) + 1}")
                .WithReservedBits(7, 7)
                .WithValueField(0, 7, out clADCChannelSelection[(2 * i) + 1], name: $"ADC_CH_{(2 * i) + 1}")
            ;
        }, name: "LISTCHR_m");

        // Interrupt error register is defined out of order to keep null checker happy
        Registers.FIFOError.Define(this)
            .WithReservedBits(28, 4)
            .WithFlag(27, out fifoUnderrunError[1], mode: FieldMode.Read | FieldMode.WriteOneToClear, name: "UNDR_ERR_FIFO2")
            .WithFlag(26, out fifoOverrunError[1], mode: FieldMode.Read | FieldMode.WriteOneToClear, name: "OVR_ERR_FIFO2")
            .WithFlag(25, out fifoUnderrunError[0], mode: FieldMode.Read | FieldMode.WriteOneToClear, name: "UNDR_ERR_FIFO1")
            .WithFlag(24, out fifoOverrunError[0], mode: FieldMode.Read | FieldMode.WriteOneToClear, name: "OVR_ERR_FIFO1")
            .WithReservedBits(18, 6)
            .WithFlags(16, 2, out fifoWatermarkInterruptStatus, mode: FieldMode.Read | FieldMode.WriteOneToClear, name: "WM_INT_FIFOn")
            .WithReservedBits(0, 16)
            .WithChangeCallback((_, _) => UpdateInterrupts())
        ;
        Registers.FIFOResultData1.DefineMany(this, NumberOfFIFOs, (reg, i) =>
        {
            reg.WithPacketField<DoubleWordRegister, TriggerResult>(0, 32, mode: FieldMode.Read, valueProviderCallback: _ =>
            {
                if(fifos[i].TryDequeue(out var result))
                {
                    this.NoisyLog($"Read result from register: value 0x{result.ADCData:X}");
                    UpdateInterrupts();
                    return result;
                }
                else
                {
                    this.WarningLog($"Read from empty FIFO{i + 1}, returning 0");
                    fifoUnderrunError[i].Value = true;
                    UpdateInterrupts();
                    return new TriggerResult();
                }
            });
        });
        Registers.FIFOControl.Define(this)
            .WithReservedBits(26, 6)
            .WithFlags(24, 2, out fifoDmaEnables, name: "DMA_EN_FIFOn")
            .WithReservedBits(18, 6)
            .WithFlags(16, 2, out fifoInterruptEnables, name: "IEN_FIFOn")
            .WithReservedBits(0, 16)
            .WithChangeCallback((_, _) => UpdateInterrupts())
        ;
        Registers.FIFOWatermarkConfiguration.Define(this)
            .WithReservedBits(11, 19)
            .WithValueField(8, 3, out fifoWatermarks[1], name: "WM_FIFO2")
            .WithReservedBits(4, 4)
            .WithValueField(0, 4, out fifoWatermarks[0], name: "WM_FIFO1")
            .WithChangeCallback((_, _) => UpdateInterrupts())
        ;
        Registers.FIFOStatus.Define(this)
            .WithReservedBits(2, 30)
            .WithFlags(0, NumberOfFIFOs, mode: FieldMode.Read, valueProviderCallback: (index, _) =>
            {
                return fifos[index].Count >= fifoSizes[index];
            }, name: "FULL_FIFOn")
        ;
        Registers.FIFOCounter.Define(this)
            .WithReservedBits(12, 20)
            .WithValueField(8, 4, mode: FieldMode.Read, valueProviderCallback: _ =>
            {
                return (ulong)fifos[1].Count;
            }, name: "CNTR_FIFO2")
            .WithReservedBits(5, 3)
            .WithValueField(0, 5, mode: FieldMode.Read, valueProviderCallback: _ =>
            {
                return (ulong)fifos[0].Count;
            }, name: "CNTR_FIFO1")
        ;
    }

    public override void Reset()
    {
        base.Reset();
        IRQ.Unset();
        foreach(var dma in DMA)
        {
            dma.Unset();
        }
        foreach(var dma in DMA_FIFO)
        {
            dma.Unset();
        }
        foreach(var fifo in fifos)
        {
            fifo.Clear();
        }
        foreach(var trigger in triggers)
        {
            trigger.Reset();
        }
        foreach(var adc in adcs)
        {
            adc.InFlightTrigger = null;
            adc.OwningTrigger = null;
        }
    }

    public void OnGPIO(int number, bool value)
    {
        if(!value)
        {
            // Only rising edges do anything in the BCTU
            return;
        }
        // The hardware triggers are modeled as incoming GPIOs
        if(number < 0 || number >= NumberOfTriggers)
        {
            this.ErrorLog($"Incoming hardware trigger {number} is out of range. Valid range 0-{NumberOfTriggers - 1}");
            return;
        }
        if(freezeHardwareTriggers.Value)
        {
            this.WarningLog($"Incoming hardware trigger {number}, but the hardware triggers are frozen via MCR[FRZ], ignoring");
            return;
        }
        triggers[number].HwLatch = true;
        // To match the behavior the driver expects, we latch LOOP when a trigger is started
        // See the LOOP field for more info
        triggers[number].ShouldLoop = triggerLoop[number].Value;
        DispatchAll();
    }

    public long Size => 0x474;

    public GPIO IRQ { get; } = new GPIO();

    public GPIO[] DMA_FIFO { get; } = [new GPIO(), new GPIO()];

    public GPIO[] DMA { get; } = [new GPIO(), new GPIO(), new GPIO()];

    private void UpdateInterrupts()
    {
        var pendingIrq = false;

        pendingIrq |= triggerFlag.Value && triggerInterruptEnable.Value;

        for(var i = 0; i < NumberOfADCs; i++)
        {
            pendingIrq |= dataOverrunFlags[i].Value && adcInterruptEnables[i].Value;
            pendingIrq |= conversionListLastConversionFlags[i].Value && conversionListInterruptEnable.Value;
            // If the DMA is enabled for an ADC, the new data interrupt is inhibited
            if(!dmaEnables[i].Value)
            {
                pendingIrq |= newDataFlags[i].Value && adcInterruptEnables[i].Value;
            }
        }

        // FIFO Watermarks and errors
        for(var i = 0; i < NumberOfFIFOs; i++)
        {
            // FIFO watermark status is a level, so we need to update fifoWatermarkInterrupt status first
            fifoWatermarkInterruptStatus[i].Value = (ulong)fifos[i].Count > fifoWatermarks[i].Value;
            if(fifoDmaEnables[i].Value)
            {
                DMA_FIFO[i].Set(fifoWatermarkInterruptStatus[i].Value);
                if(fifoInterruptEnables[i].Value)
                {
                    pendingIrq |= fifoUnderrunError[i].Value || fifoOverrunError[i].Value;
                }
            }
            else if(fifoInterruptEnables[i].Value)
            {
                pendingIrq |= fifoWatermarkInterruptStatus[i].Value || fifoUnderrunError[i].Value || fifoOverrunError[i].Value;
            }
            // If both enables are clear, no IRQs or DMAs are generated
        }
        if(IRQ.IsSet != pendingIrq)
        {
            this.NoisyLog("{0} IRQ", IRQ.IsSet ? "Clearing" : "Setting");
        }
        IRQ.Set(pendingIrq);
    }

    private ListElement NextElement(int triggerIndex)
    {
        if(!triggerResolutions[triggerIndex].Value)
        {
            // Single channel mode (no CL)
            return new ListElement { Channel = (uint)triggerChannelOrLadder[triggerIndex].Value, Last = true };
        }
        var trigger = triggers[triggerIndex];
        if(!trigger.InSequence)
        {
            // Starting a new sequence, so we need to initialize the pointer
            if(triggerChannelOrLadder[triggerIndex].Value >= NumberOfConversionListEntries)
            {
                // Invalid values are interpreted as 0
                trigger.ListPointer = 0;
            }
            else
            {
                trigger.ListPointer = (int)triggerChannelOrLadder[triggerIndex].Value;
            }
        }

        return new ListElement
        {
            Channel = (uint)clADCChannelSelection[trigger.ListPointer].Value,
            Last = clLastChannelFlags[trigger.ListPointer].Value,
            WaitOnTrigger = clWaitOnTriggerFlag[trigger.ListPointer].Value
        };
    }

    private void DispatchAll()
    {
        for(var i = 0; i < NumberOfADCs; i++)
        {
            DispatchIfAble(i);
        }
    }

    private void DispatchIfAble(int adcIndex)
    {
        var adc = adcs[adcIndex];
        // This function starts the highest priority pending trigger for a given ADC.
        // Does nothing if no trigger can be dispatched, so it is always safe to call
        if(adc.InFlightTrigger is not null || !globalTriggerEnable.Value)
        {
            return;
        }
        if(adc.OwningTrigger is not null)
        {
            // Target ADC is currently claimed by a trigger, so it is the only one that could dispatch on this ADC
            if(triggers[(int)adc.OwningTrigger].IsEligible)
            {
                Start((int)adc.OwningTrigger, adcIndex);
            }
        }
        else
        {
            // Triggers are prioritized lowest to highest index
            for(var i = 0; i < NumberOfTriggers; i++)
            {
                var trigger = triggers[i];
                if(trigger.TargetADC == adcIndex && trigger.IsEligible)
                {
                    Start(i, adcIndex);
                    return;
                }
            }
        }
    }

    private void Start(int triggerIndex, int adcIndex)
    {
        var trigger = triggers[triggerIndex];
        var adc = adcs[adcIndex];

        adc.InFlightTrigger = triggerIndex;

        var nextElement = NextElement(triggerIndex);
        adc.OwningTrigger = triggerIndex;
        trigger.InSequence = !nextElement.Last;
        trigger.ListPointer = (trigger.ListPointer + 1) % NumberOfConversionListEntries;

        if(nextElement.WaitOnTrigger || (nextElement.Last && !trigger.ShouldLoop))
        {
            softwareTriggers[triggerIndex].Value = false; // Gets cleared when the CL stops
            trigger.HwLatch = false;
        }
        triggerFlag.Value = true;
        this.NoisyLog($"Trigger {triggerIndex} starting conversion of {nextElement.Channel}");
        adc.ADC.TriggerBCTUConversion(nextElement.Channel, data => Complete(triggerIndex, adcIndex, nextElement, data));
        UpdateInterrupts();
    }

    private void Complete(int triggerIndex, int adc, ListElement element, ushort data)
    {
        this.NoisyLog($"Trigger {triggerIndex} finished conversion on ADC {adc}. Read data 0x{data:X}");
        var trigger = triggers[triggerIndex];
        adcs[adc].InFlightTrigger = null;
        if(element.Last)
        {
            // Release the ADC
            adcs[adc].OwningTrigger = null;
            if(trigger.IsConversionList)
            {
                conversionListLastConversionFlags[adc].Value = true;
            }
        }

        switch(trigger.Destination)
        {
        case DataDestinations.ADCDataRegister:
            resultTriggerSource[adc].Value = (ulong)triggerIndex;
            resultChannel[adc].Value = element.Channel;
            resultListFlag[adc].Value = trigger.IsConversionList;
            resultLastFlag[adc].Value = trigger.IsConversionList ? element.Last : false;
            resultADCData[adc].Value = data;

            if(newDataFlags[adc].Value)
            {
                dataOverrunFlags[adc].Value = true;
            }
            if(dmaEnables[adc].Value)
            {
                // We don't update the new data flag when the DMA is enabled, as the DMA controller is supposed to clear it in real HW
                // Just not setting it simplifies the DMA, and since it is instant in Renode it will grab the data before anything else can observe the state
                // This does mean that the state will not be correct in the case when the BCTU is configured to use DMA, but the DMA is not set up
                DMA[adc].Set(true);
                DMA[adc].Set(false);
            }
            else
            {
                newDataFlags[adc].Value = true;
            }
            break;
        case DataDestinations.FIFO1:
        case DataDestinations.FIFO2:
            var fifoIndex = trigger.Destination == DataDestinations.FIFO1 ? 0 : 1;
            var fifo = fifos[fifoIndex];
            if(fifo.Count >= fifoSizes[fifoIndex])
            {
                // FIFO is full, set overrun interrupt
                fifoOverrunError[fifoIndex].Value = true;
                this.WarningLog($"Attempted to push data to full FIFO {fifoIndex}");
                break;
            }
            var result = new TriggerResult
            {
                TriggerSource = (byte)triggerIndex,
                Channel = (byte)element.Channel,
                ADCNumber = (byte)adc,
                ADCData = data
            };
            fifo.Enqueue(result);
            break;
        default:
            // Not a throw, as SW can set reserved values, it is just not well defined what happens in that case
            this.ErrorLog($"Trigger {triggerIndex} has invalid data destination {trigger.Destination} set, no data written");
            break;
        }

        UpdateInterrupts();

        // Start the next conversion for this ADC, if any
        DispatchIfAble(adc);
    }

    private readonly ADCWithState[] adcs;
    private readonly Queue<TriggerResult>[] fifos = new Queue<TriggerResult>[NumberOfFIFOs];
    private readonly Trigger[] triggers = new Trigger[NumberOfTriggers];
    private readonly int[] fifoSizes;
    private readonly IFlagRegisterField freezeHardwareTriggers;
    private readonly IFlagRegisterField globalTriggerEnable;
    private readonly IFlagRegisterField[] dmaEnables;
    private readonly IFlagRegisterField triggerInterruptEnable;
    private readonly IFlagRegisterField conversionListInterruptEnable;
    private readonly IFlagRegisterField[] adcInterruptEnables;
    private readonly IFlagRegisterField triggerFlag;
    private readonly IFlagRegisterField[] conversionListLastConversionFlags;
    private readonly IFlagRegisterField[] dataOverrunFlags;
    private readonly IFlagRegisterField[] newDataFlags;
    private readonly IFlagRegisterField[] triggerLoop = new IFlagRegisterField[NumberOfTriggers];
    private readonly IEnumRegisterField<DataDestinations>[] triggerDataDestination = new IEnumRegisterField<DataDestinations>[NumberOfTriggers];
    private readonly IFlagRegisterField[] triggerEnables = new IFlagRegisterField[NumberOfTriggers];
    private readonly IFlagRegisterField[] triggerResolutions = new IFlagRegisterField[NumberOfTriggers];
    private readonly IFlagRegisterField[][] triggerADCSelect = new IFlagRegisterField[NumberOfTriggers][];
    private readonly IValueRegisterField[] triggerChannelOrLadder = new IValueRegisterField[NumberOfTriggers];
    private readonly IValueRegisterField[] resultTriggerSource = new IValueRegisterField[NumberOfADCs];
    private readonly IValueRegisterField[] resultChannel = new IValueRegisterField[NumberOfADCs];
    private readonly IFlagRegisterField[] resultListFlag = new IFlagRegisterField[NumberOfADCs];
    private readonly IFlagRegisterField[] resultLastFlag = new IFlagRegisterField[NumberOfADCs];
    private readonly IValueRegisterField[] resultADCData = new IValueRegisterField[NumberOfADCs];
    private readonly IValueRegisterField[] fifoWatermarks = new IValueRegisterField[NumberOfFIFOs];
    private readonly IFlagRegisterField[] fifoUnderrunError = new IFlagRegisterField[NumberOfFIFOs];
    private readonly IFlagRegisterField[] fifoOverrunError = new IFlagRegisterField[NumberOfFIFOs];
    private readonly IFlagRegisterField[] fifoWatermarkInterruptStatus = new IFlagRegisterField[NumberOfFIFOs];
    private readonly IFlagRegisterField[] clLastChannelFlags = new IFlagRegisterField[NumberOfConversionListEntries];
    private readonly IFlagRegisterField[] clWaitOnTriggerFlag = new IFlagRegisterField[NumberOfConversionListEntries];
    private readonly IValueRegisterField[] clADCChannelSelection = new IValueRegisterField[NumberOfConversionListEntries];
    private readonly IFlagRegisterField[] softwareTriggers = new IFlagRegisterField[NumberOfTriggers];
    private readonly IFlagRegisterField[] fifoDmaEnables;
    private readonly IFlagRegisterField[] fifoInterruptEnables;
    private const int NumberOfADCs = 3;
    private const int NumberOfTriggers = 72;
    private const int NumberOfFIFOs = 2;
    private const int NumberOfConversionListEntries = 32;

    private class ADCWithState
    {
        public ADCWithState(S32K3XX_ADC adc)
        {
            ADC = adc;
        }

        // Set to a trigger index if there is a conversion in flight (started but not yet finished), null otherwise
        public int? InFlightTrigger;
        // A CL in progress (even waiting on a breakpoint trigger) blocks access for other CLs.
        // We model this by having this field point to a CL index if it is claimed, null otherwise
        public int? OwningTrigger;
        public readonly S32K3XX_ADC ADC;
    }

    private class Trigger
    {
        public Trigger(int index, S32K3XX_BCTU parent)
        {
            this.index = index;
            this.parent = parent;
        }

        public void Reset()
        {
            HwLatch = false;
            InSequence = false;
            ListPointer = 0;
        }

        public bool Latched => HwLatch || parent.softwareTriggers[index].Value;

        public bool IsEligible
        {
            get
            {
                if(Latched)
                {
                    return parent.softwareTriggers[index].Value || parent.triggerEnables[index].Value && !parent.freezeHardwareTriggers.Value;
                }
                return false;
            }
        }

        public int TargetADC
        {
            get
            {
                // No multiple simultaneous conversion support, only one ADC bit should be set
                for(var i = 0; i < 3; i++)
                {
                    if(parent.triggerADCSelect[index][i].Value)
                    {
                        return i;
                    }
                }
                // No configured ADC, trigger is not valid
                return -1;
            }
        }

        public DataDestinations Destination => parent.triggerDataDestination[index].Value;

        public bool IsConversionList => parent.triggerResolutions[index].Value;

        public bool HwLatch;
        public bool InSequence; // Indicates if the trigger is currently active. Either converting or waiting at a breakpoint
        public int ListPointer;
        public bool ShouldLoop;
        private readonly int index;
        private readonly S32K3XX_BCTU parent;
    }

    [LeastSignificantByteFirst]
    private struct TriggerResult
    {
        [PacketField, Offset(bits: 25), Width(bits: 7)]
        public byte TriggerSource;
        [PacketField, Offset(bits: 18), Width(bits: 7)]
        public byte Channel;
        [PacketField, Offset(bits: 16), Width(bits: 2)]
        public byte ADCNumber;
        // One bit gap
        [PacketField, Offset(bits: 0), Width(bits: 15)]
        public uint ADCData;
    }

    private struct ListElement
    {
        public uint Channel;
        public bool Last;
        public bool WaitOnTrigger;
    }

    private enum DataDestinations : byte
    {
        ADCDataRegister = 0b000,
        FIFO1 = 0b001,
        FIFO2 = 0b010,
        // All other values are reserved
    }

    private enum Registers
    {
        ModuleConfiguration = 0x0,
        ModuleStatus = 0x8,
        TriggerConfiguration0 = 0x18,
        // ...
        TriggerConfiguration71 = 0x134,
        WriteProtection = 0x228,
        SoftwareTrigger1 = 0x22C,
        SoftwareTrigger2 = 0x230,
        SoftwareTrigger3 = 0x234,
        ADC0ResultData = 0x23C,
        // ...
        ADC2ResultData = 0x244,
        CLSizeStatus = 0x24C,
        CLChannelAddress0 = 0x250,
        CLChannelAddress15 = 0x28C,
        FIFOResultData1 = 0x450,
        FIFOResultData2 = 0x454,
        FIFOControl = 0x460,
        FIFOWatermarkConfiguration = 0x464,
        FIFOError = 0x468,
        FIFOStatus = 0x46C,
        FIFOCounter = 0x470,
    }
}