//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Debugging;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Sensor;
using Antmicro.Renode.Utilities;
using Antmicro.Renode.Utilities.RESD;

namespace Antmicro.Renode.Peripherals.Analog;

public class S32K3XX_ADC : BasicDoubleWordPeripheral, IADC, IHasFrequency, IKnownSize
{
    public S32K3XX_ADC(IMachine machine, decimal vrefH, decimal vrefL = 0.0m) : base(machine)
    {
        ADCContainer = new SimpleContainerHelper<IRESDSampleSource<VoltageSample>>(machine, this);

        VrefHigh = vrefH;
        VrefLow = vrefL;

        // Use a custom version to register default children, so we can add the internal channels
        Action<IMachine, PeripheralsChangedEventArgs>? defaultChildrenHook = null;
        defaultChildrenHook = (machine, ev) =>
        {
            /* We need to create default children as soon as this ADC peripheral exists.
             * However, the channel name must be unique at the machine level so the ADC name is
             * prefixed. The creation driver first register the ADC device and then sets its
             * local name. So the default children are created on the
             * PeripheralChangeType.NameChanged event instead of PeripheralChangeType.Addition.
             */
            if(ev.Peripheral == this && ev.Operation == PeripheralsChangedEventArgs.PeripheralChangeType.NameChanged)
            {
                DoRegisterDefaultChildren(machine);
                machine.PeripheralsChanged -= defaultChildrenHook;
            }
        };
        machine.PeripheralsChanged += defaultChildrenHook;

        // The actual intervals are adjusted dynamically by the model before starting the thread, so this is just a placeholder
        conversionThread = machine.ObtainManagedThread(ConvertNextChannel, 1, name: "ADC conversion thread", owner: this);

        // Define registers
        Registers.MainConfiguration.Define(this, 0x0000_0001, name: "MCR")
            .WithFlag(31, out overwriteEnable, name: "OWREN")
            .WithFlag(30, out writeLeftAligned, name: "WLSIDE")
            .WithFlag(29, out normalConversionMode, name: "MODE")
            .WithReservedBits(28, 1)
            .WithTaggedFlag("TRGEN", 27)
            .WithTaggedFlag("EDGE", 26)
            .WithTaggedFlag("XSTRTEN", 25)
            .WithFlag(24, out normalConversionStart, name: "NSTART", changeCallback: (_, value) =>
            {
                if(value)
                {
                    TriggerNormalConversion();
                }
            })
            .WithReservedBits(23, 1)
            .WithTaggedFlag("JTRGEN", 22)
            .WithTaggedFlag("JEDGE", 21)
            .WithFlag(20, out injectedConversionStart, mode: FieldMode.Set, name: "JSTART", changeCallback: (_, value) =>
            {
                if(value)
                {
                    TriggerInjectedConversion();
                }
            })
            .WithReservedBits(18, 2)
            .WithFlag(17, out bctuEnable, name: "BCTUEN")
            .WithFlag(16, out bctuMode, name: "BCTU_MODE")
            .WithTaggedFlag("STCL", 15)
            .WithReservedBits(12, 3)
            .WithFlag(11, out averagingEnable, name: "AVGEN")
            .WithValueField(9, 2, out averagingSelect, name: "AVGS")
            .WithReservedBits(8, 1)
            .WithFlag(7, mode: FieldMode.Write, name: "ABORTCHAIN", writeCallback: (_, value) =>
            {
                if(value)
                {
                    AbortChain();
                }
            })
            .WithFlag(6, mode: FieldMode.Write, name: "ABORT", writeCallback: (_, value) =>
            {
                if(value)
                {
                    AbortConversion();
                }
            })
            .WithTaggedFlag("ACKO", 5)
            .WithReservedBits(3, 2)
            .WithValueField(1, 2, out conversionClockFrequencySelection, name: "ADCLKSEL")
            .WithFlag(0, out powerDown, name: "PWDN", changeCallback: (_, value) =>
            {
                if(value)
                {
                    // Simplification, writing 1 actually queues a shutoff and lets the current conversion finish
                    adcState!.Value = ADCState.PowerDown;
                    conversionThread.Stop();
                    injectedChain.Clear();
                    normalChain.Clear();
                    currentChannel = null;
                }
                else
                {
                    adcState!.Value = ADCState.Idle;
                }
            })
            .WithChangeCallback((old_value, new_value) =>
            {
                // BCTU_MODE and ADCLKSEL can only be written while the ADC is in power down, but it is valid to change them in the same write that clears PWDN
                // So we have to check what the old value for PWDN was, and restore those bits based on that value as write/change callbacks only run after all fields have been assigned
                if(!BitHelper.IsBitSet(old_value, 0))
                {
                    // ADC was not in power down, so revert ADCLKSEL and BCTU_MODE in case they were modified in the same write
                    conversionClockFrequencySelection.Value = BitHelper.GetValue(old_value, 1, 2);
                    bctuMode.Value = BitHelper.IsBitSet(old_value, 16);
                }
            })
        ;
        Registers.MainStatus.Define(this, 0x0000_0001)
            .WithFlag(31, mode: FieldMode.Read, valueProviderCallback: (_) => true, name: "CALIBRTD") // Always indicate valid calibration
            .WithReservedBits(25, 6)
            .WithFlag(24, out normalConversionStarted, mode: FieldMode.Read, name: "NSTART")
            .WithFlag(23, out injectedConversionAborted, mode: FieldMode.Read, name: "JABORT")
            .WithReservedBits(21, 2)
            .WithFlag(20, out injectedConversionStarted, mode: FieldMode.Read, name: "JSTART")
            .WithReservedBits(19, 1)
            .WithTaggedFlag("SELF_TEST_S", 18)
            .WithReservedBits(17, 1)
            .WithFlag(16, out bctuConversionStarted, mode: FieldMode.Read, name: "BCTUSTART")
            .WithValueField(9, 7, mode: FieldMode.Read, name: "CHADDR", valueProviderCallback: (_) =>
            {
                if(currentChannel is (var type, var index, _, _))
                {
                    return (ulong)TypeAndIndexToChannel(type, index);
                }
                else
                {
                    // If there is no ongoing conversion this value is not meaningful
                    return 0;
                }
            })
            .WithReservedBits(6, 3)
            .WithTaggedFlag("ACKO", 5)
            .WithReservedBits(3, 2)
            .WithEnumField(0, 3, out adcState, mode: FieldMode.Read, name: "ADCSTATUS")
        ;
        Registers.InterruptStatus.Define(this)
            .WithReservedBits(5, 27)
            .WithFlag(4, out endOfBCTUConversionInterrupt, mode: FieldMode.Read | FieldMode.WriteOneToClear, name: "EOBCTU")
            .WithFlag(3, out endOfInjectedConversionInterrupt, mode: FieldMode.Read | FieldMode.WriteOneToClear, name: "JEOC")
            .WithFlag(2, out endOfInjectedChainConversionInterrupt, mode: FieldMode.Read | FieldMode.WriteOneToClear, name: "JECH")
            .WithFlag(1, out endOfConversionInterrupt, mode: FieldMode.Read | FieldMode.WriteOneToClear, name: "EOC")
            .WithFlag(0, out endOfChainInterrupt, mode: FieldMode.Read | FieldMode.WriteOneToClear, name: "ECH")
            .WithChangeCallback((_, _) => UpdateInterrupts())
        ;
        Registers.ChannelEndOfConversionPrecisionInput.Define(this)
            .WithReservedBits(8, 24)
            .WithFlags(0, NumberOfPrecisionChannels, out endOfConversionInterrupts[(int)ChannelType.Precision], mode: FieldMode.Read | FieldMode.WriteOneToClear, name: "PIEOCF")
            .WithChangeCallback((_, _) => UpdateInterrupts())
        ;
        Registers.ChannelEndOfConversionStandardInput.Define(this)
            .WithReservedBits(24, 8)
            .WithFlags(0, NumberOfStandardChannels, out endOfConversionInterrupts[(int)ChannelType.Standard], mode: FieldMode.Read | FieldMode.WriteOneToClear, name: "SIEOCF")
            .WithChangeCallback((_, _) => UpdateInterrupts())
        ;
        Registers.ChannelEndOfConversionExternalInput.Define(this)
            .WithFlags(0, NumberOfExternalChannels, out endOfConversionInterrupts[(int)ChannelType.External], mode: FieldMode.Read | FieldMode.WriteOneToClear, name: "EIEOCF")
            .WithChangeCallback((_, _) => UpdateInterrupts())
        ;
        Registers.InterruptMask.Define(this)
            .WithReservedBits(5, 27)
            .WithFlag(4, out endOfBCTUConversionInterruptEnable, name: "MSKEOBCTU")
            .WithFlag(3, out endOfInjectedConversionInterruptEnable, name: "MSKJEOC")
            .WithFlag(2, out endOfInjectedChainConversionInterruptEnable, name: "MSKJECH")
            .WithFlag(1, out endOfConversionInterruptEnable, name: "MSKEOC")
            .WithFlag(0, out endOfChainInterruptEnable, name: "MSKECH")
            .WithChangeCallback((_, _) => UpdateInterrupts())
        ;
        Registers.EndOfConversionInterruptEnablePrecisionInput.Define(this)
            .WithReservedBits(8, 24)
            .WithFlags(0, NumberOfPrecisionChannels, out endOfConversionInterruptEnables[(int)ChannelType.Precision], name: "PIEOCIEN")
            .WithChangeCallback((_, _) => UpdateInterrupts())
        ;
        Registers.EndOfConversionInterruptEnableStandardInput.Define(this)
            .WithReservedBits(24, 8)
            .WithFlags(0, NumberOfStandardChannels, out endOfConversionInterruptEnables[(int)ChannelType.Standard], name: "SIEOCIEN")
            .WithChangeCallback((_, _) => UpdateInterrupts())
        ;
        Registers.EndOfConversionInterruptEnableExternalInput.Define(this)
            .WithFlags(0, NumberOfExternalChannels, out endOfConversionInterruptEnables[(int)ChannelType.External], name: "EIEOCIEN")
            .WithChangeCallback((_, _) => UpdateInterrupts())
        ;
        {
            var watchdogFlags = Registers.AnalogWatchdogInterruptStatus.Define(this).WithChangeCallback((_, _) => UpdateInterrupts());
            for(var i = 0; i < NumberOfWatchdogs; i++)
            {
                watchdogFlags.WithFlag(i * 2, out lowAnalogWatchdogInterrupts[i], mode: FieldMode.Read | FieldMode.WriteOneToClear, name: $"LAWIF{i + 1}");
                watchdogFlags.WithFlag(1 + (i * 2), out highAnalogWatchdogInterrupts[i], mode: FieldMode.Read | FieldMode.WriteOneToClear, name: $"HAWIF{i + 1}");
            }
            watchdogFlags.WithReservedBits((NumberOfWatchdogs * 2), 32 - (NumberOfWatchdogs * 2));
        }
        {
            var watchdogEnable = Registers.AnalogWatchdogInterruptEnable.Define(this).WithChangeCallback((_, _) => UpdateInterrupts());
            for(var i = 0; i < NumberOfWatchdogs; i++)
            {
                watchdogEnable.WithFlag(i * 2, out lowAnalogWatchdogInterruptEnables[i], name: $"LAWIFEN{i + 1}");
                watchdogEnable.WithFlag(1 + (i * 2), out highAnalogWatchdogInterruptEnables[i], name: $"HAWIFEN{i + 1}");
            }
            watchdogEnable.WithReservedBits((NumberOfWatchdogs * 2), 32 - (NumberOfWatchdogs * 2));
        }

        Registers.DMAAccessConfiguration.Define(this)
            .WithReservedBits(2, 30)
            .WithFlag(1, out dmaClearRequest, name: "DCLR")
            .WithFlag(0, out dmaEnable, name: "DMAEN")
        ;
        Registers.DMARequestEnablePrecisionInput.Define(this)
            .WithReservedBits(8, 24)
            .WithFlags(0, NumberOfPrecisionChannels, out dmaRequestEnables[(int)ChannelType.Precision], name: "DMAR0")
        ;
        Registers.DMARequestEnableStandardInput.Define(this)
            .WithReservedBits(24, 8)
            .WithFlags(0, NumberOfStandardChannels, out dmaRequestEnables[(int)ChannelType.Standard], name: "DMAR1")
        ;
        Registers.DMARequestEnableExternalInput.Define(this)
            .WithFlags(0, NumberOfExternalChannels, out dmaRequestEnables[(int)ChannelType.External], name: "DMAR2")
        ;
        Registers.AnalogWatchdogThreshold0.DefineMany(this, NumberOfWatchdogs, (reg, i) =>
        {
            reg
                .WithReservedBits(31, 1)
                .WithValueField(16, 15, out analogWatchdogHighThresholds[i], name: "THRH")
                .WithReservedBits(15, 1)
                .WithValueField(0, 15, out analogWatchdogLowThresholds[i], name: "THRL")
            ;
        }, name: "THRHLR", resetValue: 0x7FFF_0000);
        Registers.ConversionTimingPrecisionInput.Define(this, name: "CTR0", resetValue: 0x0000_0016)
            .WithReservedBits(8, 24)
            .WithValueField(0, 8, out precisionSampleCycles, name: "INPSAMP")
        ;
        Registers.ConversionTimingStandardInput.Define(this, name: "CTR1", resetValue: 0x0000_0016)
            .WithReservedBits(8, 24)
            .WithValueField(0, 8, out standardSampleCycles, name: "INPSAMP")
        // Bit zero here has a dual function, it controls the internal temp sensor, but since that is not modeled it is not included here
        ;
        Registers.ConversionTimingExternalInput.Define(this, name: "CTR2", resetValue: 0x0000_0016)
            .WithReservedBits(8, 24)
            .WithValueField(0, 8, out externalSampleCycles, name: "INPSAMP")
        ;
        Registers.NormalConversionEnablePrecisionInput.Define(this, name: "NCMR0")
            .WithReservedBits(8, 24)
            .WithFlags(0, NumberOfPrecisionChannels, out normalChannelsToBeConverted[(int)ChannelType.Precision], name: "CH")
        ;
        Registers.NormalConversionEnableStandardInput.Define(this, name: "NCMR1")
            .WithReservedBits(24, 8)
            .WithFlags(0, NumberOfStandardChannels, out normalChannelsToBeConverted[(int)ChannelType.Standard], name: "CH")
        ;
        Registers.NormalConversionEnableExternalInput.Define(this, name: "NCMR2")
            .WithFlags(0, NumberOfExternalChannels, out normalChannelsToBeConverted[(int)ChannelType.External], name: "CH")
        ;
        Registers.InjectedConversionEnablePrecisionInput.Define(this, name: "JCMR0")
            .WithReservedBits(8, 24)
            .WithFlags(0, NumberOfPrecisionChannels, out injectedChannelsToBeConverted[(int)ChannelType.Precision], name: "CH")
        ;
        Registers.InjectedConversionEnableStandardInput.Define(this, name: "JCMR1")
            .WithReservedBits(24, 8)
            .WithFlags(0, NumberOfStandardChannels, out injectedChannelsToBeConverted[(int)ChannelType.Standard], name: "CH")
        ;
        Registers.InjectedConversionEnableExternalInput.Define(this, name: "JCMR2")
            .WithFlags(0, NumberOfExternalChannels, out injectedChannelsToBeConverted[(int)ChannelType.External], name: "CH")
        ;
        foreach(var channelType in ChannelTypes)
        {
            var numberOfChannels = NumberOfChannelsOfType(channelType);
            var conversionDataRegister = channelType switch
            {
                ChannelType.Precision => Registers.PrecisionInputConversionData0,
                ChannelType.Standard => Registers.StandardInputConversionData0,
                ChannelType.External => Registers.ExternalInputConversionData0,
                _ => throw new UnreachableException($"Unexpected {nameof(ChannelType)} variant {channelType}")
            };
            conversionDataAvailableFlags[(int)channelType] = new IFlagRegisterField[numberOfChannels];
            overwriteStatusFlags[(int)channelType] = new IFlagRegisterField[numberOfChannels];
            conversionDataTypes[(int)channelType] = new IEnumRegisterField<ConversionDataType>[numberOfChannels];
            conversionData[(int)channelType] = new IValueRegisterField[numberOfChannels];
            conversionDataRegister.DefineMany(this, (uint)numberOfChannels, (reg, i) =>
            {
                reg
                    .WithReservedBits(20, 12)
                    .WithFlag(19, out conversionDataAvailableFlags[(int)channelType][i], mode: FieldMode.ReadToClear, name: "VALID")
                    .WithFlag(18, out overwriteStatusFlags[(int)channelType][i], mode: FieldMode.Read, name: "OVERW")
                    .WithEnumField(16, 2, out conversionDataTypes[(int)channelType][i], mode: FieldMode.Read, name: "RESULT")
                    .WithValueField(0, 16, out conversionData[(int)channelType][i], mode: FieldMode.Read, name: "CDATA")
                    .WithReadCallback((_, _) =>
                    {
                        // With DCLR set, the DMA line gets set low when a conversion data register is read from
                        if(dmaClearRequest.Value)
                        {
                            DMA.Set(false);
                        }
                    })
                ;
            });
        }
        foreach(var channelType in ChannelTypes)
        {
            var numberOfChannels = NumberOfChannelsOfType(channelType);
            var analogWatchdogSelectBaseRegister = channelType switch
            {
                ChannelType.Precision => Registers.ChannelAnalogWatchdogSelectPrecisionInput0,
                ChannelType.Standard => Registers.ChannelAnalogWatchdogSelectStandardInput0,
                ChannelType.External => Registers.ChannelAnalogWatchdogSelectExternalInput0,
                _ => throw new UnreachableException($"Unexpected {nameof(ChannelType)} variant {channelType}")
            };
            analogWatchdogSelect[(int)channelType] = new IValueRegisterField[numberOfChannels];
            analogWatchdogSelectBaseRegister.DefineMany(this, (uint)numberOfChannels / WatchdogSelectFieldsPerRegister, (reg, index) =>
            {
                for(var j = 0; j < WatchdogSelectFieldsPerRegister; j++)
                {
                    // Every register selects the watchdog for WatchdogSelectFieldsPerRegister consecutive channels,
                    // so the field name is keyed on the channel index, not on the position within this register.
                    var channelIndex = (index * WatchdogSelectFieldsPerRegister) + j;
                    reg.WithValueField(j * 4, 2, out analogWatchdogSelect[(int)channelType][channelIndex], name: $"WSEL_SI{channelIndex}");
                    reg.WithReservedBits((j * 4) + 2, 2);
                }
            });
        }
        Registers.ChannelWatchdogEnablePrecisionInput.Define(this)
            .WithReservedBits(8, 24)
            .WithFlags(0, 8, out analogWatchdogEnable[(int)ChannelType.Precision])
        ;
        Registers.ChannelWatchdogEnableStandardInput.Define(this)
            .WithReservedBits(24, 8)
            .WithFlags(0, 24, out analogWatchdogEnable[(int)ChannelType.Standard])
        ;
        Registers.ChannelWatchdogEnableExternalInput.Define(this)
            .WithFlags(0, 32, out analogWatchdogEnable[(int)ChannelType.External])
        ;
        Registers.AnalogWatchdogOutofRangePrecisionInput.Define(this)
            .WithReservedBits(8, 24)
            .WithFlags(0, 8, out analogWatchdogOutOfRange[(int)ChannelType.Precision], mode: FieldMode.Read | FieldMode.WriteOneToClear)
            .WithChangeCallback((_, _) => UpdateInterrupts())
        ;
        Registers.AnalogWatchdogOutofRangeStandardInput.Define(this)
            .WithReservedBits(24, 8)
            .WithFlags(0, 24, out analogWatchdogOutOfRange[(int)ChannelType.Standard], mode: FieldMode.Read | FieldMode.WriteOneToClear)
            .WithChangeCallback((_, _) => UpdateInterrupts())
        ;
        Registers.AnalogWatchdogOutofRangeExternalInput.Define(this)
            .WithFlags(0, 32, out analogWatchdogOutOfRange[(int)ChannelType.External], mode: FieldMode.Read | FieldMode.WriteOneToClear)
            .WithChangeCallback((_, _) => UpdateInterrupts())
        ;
        // This is not all of the self-test registers, only the ones with fields that do anything in the current limited implementation
        // Define the status register before the configuration to avoid having to use null forcing
        Registers.SelfTestStatus1.Define(this)
            .WithReservedBits(28, 4)
            .WithFlag(27, out selfTestWatchdogSequenceStatus, mode: FieldMode.Read | FieldMode.WriteOneToClear, name: "WDSERR")
            .WithReservedBits(26, 1)
            .WithTaggedFlag("WDTERR", 25)
            .WithFlag(24, out selfTestStatusOverwrite, mode: FieldMode.Read | FieldMode.WriteOneToClear, name: "OVERWR")
            .WithTaggedFlag("ST_EOC", 23)
            .WithReservedBits(19, 4)
            .WithTaggedFlag("WDG_EOA_C", 18)
            .WithReservedBits(17, 1)
            .WithTaggedFlag("WDG_EOA_S", 16)
            .WithFlag(15, out errorInterruptAlgorithmCStatus, mode: FieldMode.Read | FieldMode.WriteOneToClear, name: "ERR_C")
            .WithReservedBits(14, 1)
            .WithFlag(13, out errorInterruptAlgorithmS2Status, mode: FieldMode.Read | FieldMode.WriteOneToClear, name: "ERR_S2")
            .WithFlag(12, out errorInterruptAlgorithmS1Status, mode: FieldMode.Read | FieldMode.WriteOneToClear, name: "ERR_S1")
            .WithFlag(11, out errorInterruptAlgorithmS0Status, mode: FieldMode.Read | FieldMode.WriteOneToClear, name: "ERR_S0")
            .WithReservedBits(10, 1)
            .WithTag("STEP_C", 5, 5)
            .WithReservedBits(0, 5)
            .WithChangeCallback((_, _) => UpdateInterrupts())
        ;
        Registers.SelfTestConfiguration2.Define(this)
            .WithReservedBits(28, 4)
            .WithFlag(27, out maskInterruptSelfTestWatchdogSequence, name: "MSKWDSERR")
            .WithFlag(26, name: "SERR", writeCallback: (_, value) =>
            {
                // This field when written, injects errors by setting STSR1[ERR_C], STSR1[ERR_S0], STSR1[ERR_S1], and STSR1[ERR_S2]
                if(value)
                {
                    if(errorInterruptAlgorithmCStatus.Value || errorInterruptAlgorithmS0Status.Value || errorInterruptAlgorithmS1Status.Value || errorInterruptAlgorithmS2Status.Value)
                    {
                        selfTestStatusOverwrite.Value = true;
                    }
                    errorInterruptAlgorithmCStatus.Value = true;
                    errorInterruptAlgorithmS0Status.Value = true;
                    errorInterruptAlgorithmS1Status.Value = true;
                    errorInterruptAlgorithmS2Status.Value = true;
                    UpdateInterrupts();
                }
            }, valueProviderCallback: (_) => false)
            .WithTaggedFlag("MSKWDTERR", 25)
            .WithReservedBits(24, 1)
            .WithTaggedFlag(name: "MSKST_EOC", 23)
            .WithReservedBits(19, 4)
            .WithTaggedFlag("MSKWDG_EOA_C", 18)
            .WithReservedBits(17, 1)
            .WithTaggedFlag("MSKWDG_EOA_S", 16)
            .WithFlag(15, out maskErrorInterruptAlgorithmC, name: "MSKERR_C")
            .WithReservedBits(14, 1)
            .WithFlag(13, out maskErrorInterruptAlgorithmS2, name: "MSKERR_S2")
            .WithFlag(12, out maskErrorInterruptAlgorithmS1, name: "MSKERR_S1")
            .WithFlag(11, out maskErrorInterruptAlgorithmS0, name: "MSKERR_S0")
            .WithReservedBits(8, 3)
            .WithTaggedFlag("Self-Test Enable", 7)
            .WithReservedBits(5, 2)
            .WithTaggedFlag("FMA_WDSERR", 4)
            .WithTaggedFlag("FMA_WDTERR", 3)
            .WithFlag(2, out faultMappingAlgorithmC, name: "FMA_C")
            .WithReservedBits(1, 1)
            .WithFlag(0, out faultMappingAlgorithmS, name: "FMA_S")
            .WithChangeCallback((_, _) => UpdateInterrupts())
        ;

        Registers.ControlAndCalibrationStatus.Define(this, 0x20000070)
            // Per the TRM RESN is actually 3 bits, but only the lower two bits can be set for valid values. So reserve the top bit to make the other code easier
            .WithReservedBits(31, 1)
            .WithValueField(29, 2, out conversionResolution, name: "RESN")
            .WithTag("TSAMP", 27, 2)
            .WithReservedBits(16, 11)
            .WithTaggedFlag("C_T_BUSY", 15)
            .WithTaggedFlag("CALSTFUL", 14)
            .WithReservedBits(7, 7)
            .WithTag("NR_SMPL", 5, 2)
            .WithTaggedFlag("AVG_EN", 4)
            .WithTaggedFlag("TEST_FAIL", 3)
            .WithReservedBits(1, 2)
            .WithTaggedFlag("TEST_EN", 0)
        ;
        Reset();
    }

    public override void Reset()
    {
        base.Reset();
        EndOfConversionIRQ.Set(false);
        WatchdogIRQ.Set(false);
        ErrorIRQ.Set(false);
        DMA.Set(false);
        injectedChain.Clear();
        normalChain.Clear();
        isSingleItemInjectedChain = false;
        isSingleItemNormalChain = false;
        currentChannel = null;
        pendingBCTUTrigger = null;
        conversionThread.Stop();
        adcState.Value = ADCState.PowerDown;
    }

    public void TriggerBCTUConversion(uint channel, Action<ushort> doneCallback)
    {
        if(!bctuEnable.Value)
        {
            this.ErrorLog($"Attempted to trigger a BCTU conversion for channel {channel} while BCTU triggers are disabled. Trigger was ignored, and the BCTU will have to be reset");
            return;
        }
        if(pendingBCTUTrigger is not null)
        {
            // This should not happen, the BCTU tracks ADCs in use, so this means a desync between the BCTU and the ADC
            // Not a hard throw, as a bad enough driver resetting the BCTU mid run and then immediately queueing another conversion could trigger it
            this.ErrorLog($"Attempted to trigger a BCTU conversion for channel {channel} while another one is still pending, ignoring");
        }
        else
        {
            if(ChannelToTypeAndIndex((int)channel) is (var type, var index))
            {
                this.NoisyLog($"Queueing BCTU trigger for channel {channel}");
                pendingBCTUTrigger = (type, index, doneCallback);
                if(adcState.Value == ADCState.Idle)
                {
                    // If the ADC was idle, we need to also start the conversion thread and set the correct starting frequency
                    SetupBCTUConversion(type, index, doneCallback);
                    var newFrequency = ConversionClockFrequency / ConversionCyclesForType(type);
                    conversionThread.Frequency = newFrequency;
                    conversionThread.Start();
                }
            }
            else
            {
                this.ErrorLog($"BCTU attempted to start conversion on an invalid channel (channel: {channel}), ignoring");
            }
        }
    }

    public ulong Frequency { get; set; }

    public long Size => 0x3B8;

    public int ADCChannelCount => 96; // There are fewer usable channels in reality, but the highest numbered channel is 95

    public SimpleContainerHelper<IRESDSampleSource<VoltageSample>> ADCContainer { get; }

    public GPIO EndOfConversionIRQ { get; } = new GPIO(); // For EOC, ECH, EOBCTU, JEOC, JECH, and end of self-test

    public GPIO WatchdogIRQ { get; } = new GPIO(); // For watchdog high and low

    public GPIO ErrorIRQ { get; } = new GPIO(); // For self test errors

    public GPIO DMA { get; } = new GPIO();

    public bool SelfTestSequenceError
    {
        get => selfTestWatchdogSequenceStatus.Value;
        set
        {
            if(selfTestWatchdogSequenceStatus.Value && value)
            {
                selfTestStatusOverwrite.Value = true;
            }
            selfTestWatchdogSequenceStatus.Value = value;
            UpdateInterrupts();
        }
    }

    public bool SelfTestAlgorithmCError
    {
        get => errorInterruptAlgorithmCStatus.Value;
        set
        {
            if(errorInterruptAlgorithmCStatus.Value && value)
            {
                selfTestStatusOverwrite.Value = true;
            }
            errorInterruptAlgorithmCStatus.Value = value;
            UpdateInterrupts();
        }
    }

    public bool SelfTestAlgorithmS0Error
    {
        get => errorInterruptAlgorithmS0Status.Value;
        set
        {
            if(errorInterruptAlgorithmS0Status.Value && value)
            {
                selfTestStatusOverwrite.Value = true;
            }
            errorInterruptAlgorithmS0Status.Value = value;
            UpdateInterrupts();
        }
    }

    public bool SelfTestAlgorithmS1Error
    {
        get => errorInterruptAlgorithmS1Status.Value;
        set
        {
            if(errorInterruptAlgorithmS1Status.Value && value)
            {
                selfTestStatusOverwrite.Value = true;
            }
            errorInterruptAlgorithmS1Status.Value = value;
            UpdateInterrupts();
        }
    }

    public bool SelfTestAlgorithmS2Error
    {
        get => errorInterruptAlgorithmS2Status.Value;
        set
        {
            if(errorInterruptAlgorithmS2Status.Value && value)
            {
                selfTestStatusOverwrite.Value = true;
            }
            errorInterruptAlgorithmS2Status.Value = value;
            UpdateInterrupts();
        }
    }

    private static (ChannelType, int)? ChannelToTypeAndIndex(int channel)
    {
        switch(channel)
        {
        case >= 0 and <= 7:
            return (ChannelType.Precision, channel);
        case >= 32 and <= 55:
            return (ChannelType.Standard, channel - 32);
        case >= 64 and <= 95:
            return (ChannelType.External, channel - 64);
        default:
            return null;
        }
    }

    private static int TypeAndIndexToChannel(ChannelType type, int index)
    {
        switch(type)
        {
        case ChannelType.Precision:
            return index;
        case ChannelType.Standard:
            return index + 32;
        case ChannelType.External:
            return index + 64;
        default:
            throw new UnreachableException($"Unexpected {nameof(ChannelType)} variant {type}");
        }
    }

    private static int NumberOfChannelsOfType(ChannelType type)
    {
        switch(type)
        {
        case ChannelType.Precision:
            return NumberOfPrecisionChannels;
        case ChannelType.Standard:
            return NumberOfStandardChannels;
        case ChannelType.External:
            return NumberOfExternalChannels;
        default:
            throw new UnreachableException($"Unexpected {nameof(ChannelType)} variant {type}");
        }
    }

    private static void FillChainFromRegisters(IFlagRegisterField[][] registers, Queue<(ChannelType, int)> queue)
    {
        foreach(var type in ChannelTypes)
        {
            for(var i = 0; i < NumberOfChannelsOfType(type); i++)
            {
                if(registers[(int)type][i].Value)
                {
                    queue.Enqueue((type, i));
                }
            }
        }
    }

    private static string GetDefaultChannelName(int channel)
    {
        if(ChannelToTypeAndIndex(channel) is (var type, var index))
        {
            switch(type)
            {
            // Skipping brackets in names, as that breaks monitor
            case ChannelType.Precision:
                return $"P{index}";
            case ChannelType.Standard:
                return $"S{index + 8}"; // Channel 32-47 are named S[8]-S[23]
            case ChannelType.External:
                return $"X{index}";
            }
        }
        return $"channel{channel}";
    }

    private static int DecodeResolution(ulong rawResolution)
    {
        switch(rawResolution)
        {
        case 0b00:
            return 14;
        case 0b01:
            return 12;
        case 0b10:
            return 10;
        case 0b11:
            return 8;
        default:
            throw new UnreachableException($"Raw resolution was somehow {rawResolution}, despite being a two-bit value");
        }
    }

    private void DoRegisterDefaultChildren(IMachine machine)
    {
        machine.TryGetLocalName(this, out var adcName);
        for(var channelNumber = 0; channelNumber < ADCChannelCount; channelNumber++)
        {
            // Only register channels that can actually be addressed
            if(ChannelToTypeAndIndex(channelNumber) is null)
            {
                continue;
            }
            IRESDSampleSource<VoltageSample> channelSource;
            string channelName;
            switch(channelNumber)
            {
            case 48: // Bandgap, always is 1.2V
                channelSource = new ADCChannelSource(new VoltageSample(1.2m));
                channelName = "Bandgap";
                break;
            case 54: // VREFL
                channelSource = new ADCChannelSource(new VoltageSample(VrefLow));
                channelName = "VREFL";
                break;
            case 55: // VREFH
                channelSource = new ADCChannelSource(new VoltageSample(VrefHigh));
                channelName = "VREFH";
                break;
            default:
                channelSource = new ADCDefaultChannelSource();
                channelName = GetDefaultChannelName(channelNumber);
                break;
            }
            ((IADC)this).Register(channelSource, new NumberRegistrationPoint<int>(channelNumber));
            machine.SetLocalName(channelSource, $"{adcName}-{channelName}");
        }
    }

    private void UpdateInterrupts()
    {
        // The peripheral has 3 separate IRQ lines
        // First is end of conversion and chain interrupts

        // The end of conversion/chain interrupt logic is complex. Steps are spelled out, and ordered like Figure 257 (Interrupt structure of ADC) from the TRM
        // One exception: End of self-test conversion interrupt not implemented, as the self-test is not simulated
        var anyEndOfConversion = false;
        foreach(var channelType in ChannelTypes)
        {
            for(var i = 0; i < NumberOfChannelsOfType(channelType); i++)
            {
                anyEndOfConversion |= endOfConversionInterrupts[(int)channelType][i].Value && endOfConversionInterruptEnables[(int)channelType][i].Value;
            }
        }

        var endOfConversionInjected = anyEndOfConversion && endOfInjectedConversionInterrupt.Value && endOfInjectedConversionInterruptEnable.Value;

        var endOfConversionNormal = anyEndOfConversion && endOfConversionInterrupt.Value && endOfConversionInterruptEnable.Value;

        var endOfInjectedChain = endOfInjectedChainConversionInterrupt.Value && endOfInjectedChainConversionInterruptEnable.Value;
        var endOfNormalChain = endOfChainInterrupt.Value && endOfChainInterruptEnable.Value;
        var endOfBCTUConversion = endOfBCTUConversionInterrupt.Value && endOfBCTUConversionInterruptEnable.Value;

        var pendingEndOfConversionIRQ =
            endOfConversionInjected ||
            endOfConversionNormal ||
            endOfInjectedChain ||
            endOfNormalChain ||
            endOfBCTUConversion;

        if(pendingEndOfConversionIRQ && !EndOfConversionIRQ.IsSet)
        {
            this.NoisyLog("Raising EndOfConversionIRQ");
        }
        EndOfConversionIRQ.Set(pendingEndOfConversionIRQ);

        // Second IRQ is for watchdog high and low interrupts
        var pendingWatchdogIRQ = false;
        for(var i = 0; i < NumberOfWatchdogs; i++)
        {
            pendingWatchdogIRQ |= (lowAnalogWatchdogInterrupts[i].Value && lowAnalogWatchdogInterruptEnables[i].Value) ||
                              (highAnalogWatchdogInterrupts[i].Value && highAnalogWatchdogInterruptEnables[i].Value);
        }

        if(pendingWatchdogIRQ && !WatchdogIRQ.IsSet)
        {
            this.NoisyLog("Raising WatchdogIRQ");
        }
        WatchdogIRQ.Set(pendingWatchdogIRQ);

        // Third IRQ is for self test errors. Each error flag is combined with its matching mask bit.
        // WDTERR is not modelled, so it is not part of this combination.
        // This version of the IP does not have the non-critical fault line, so marking something non-critical is effectivly a mask
        var pendingErrorIRQ =
            (selfTestWatchdogSequenceStatus.Value && maskInterruptSelfTestWatchdogSequence.Value) ||
            (errorInterruptAlgorithmCStatus.Value && maskErrorInterruptAlgorithmC.Value && faultMappingAlgorithmC.Value) ||
            (errorInterruptAlgorithmS0Status.Value && maskErrorInterruptAlgorithmS0.Value && faultMappingAlgorithmS.Value) ||
            (errorInterruptAlgorithmS1Status.Value && maskErrorInterruptAlgorithmS1.Value && faultMappingAlgorithmS.Value) ||
            (errorInterruptAlgorithmS2Status.Value && maskErrorInterruptAlgorithmS2.Value && faultMappingAlgorithmS.Value);

        if(pendingErrorIRQ && !ErrorIRQ.IsSet)
        {
            this.NoisyLog("Raising ErrorIRQ");
        }
        ErrorIRQ.Set(pendingErrorIRQ);
    }

    private void TriggerNormalConversion()
    {
        if(adcState.Value == ADCState.PowerDown)
        {
            this.WarningLog("Attempted to start a normal conversion while the ADC is powered down");
            normalConversionStart.Value = false;
            return;
        }
        if(BCTUOnlyMode && bctuEnable.Value)
        {
            this.WarningLog("Attempted to start a normal conversion while the ADC is in BCTU only mode");
            normalConversionStart.Value = false;
            return;
        }
        if(adcState.Value != ADCState.Idle)
        {
            this.WarningLog("Attempted to start a normal conversion when ADC is busy, ignoring");
            normalConversionStart.Value = false;
            return;
        }
        DebugHelper.Assert(normalChain.Count == 0); // We should only reach idle with the normal chain empty
        FillChainFromRegisters(normalChannelsToBeConverted, normalChain);
        if(normalChain.Count == 0)
        {
            this.WarningLog("Attempted to start a normal chain with no channels");
            // Clear NSTART and stop the thread, otherwise continuous mode would keep re-arming an
            // empty chain and the conversion thread would spin without ever doing work.
            normalConversionStart.Value = false;
            endOfChainInterrupt.Value = true;
            UpdateInterrupts();
            conversionThread.Stop();
            return;
        }
        this.DebugLog($"Starting normal chain with {normalChain.Count} channels to be converted");
        isSingleItemNormalChain = normalChain.Count == 1;
        // Setup the first channel, so we don't wait an extra conversion cycle
        var firstChannel = normalChain.Dequeue();
        SetupNormalConversion(firstChannel);
        var (firstChannelType, _) = firstChannel;
        var newFrequency = ConversionClockFrequency / ConversionCyclesForType(firstChannelType);
        conversionThread.Frequency = newFrequency;
        conversionThread.Start();
    }

    private void TriggerInjectedConversion()
    {
        if(adcState.Value == ADCState.PowerDown)
        {
            this.WarningLog("Attempted to start an injected conversion while the ADC is powered down");
            injectedConversionStart.Value = false;
            return;
        }
        if(BCTUOnlyMode && bctuEnable.Value)
        {
            this.WarningLog("Attempted to start an injected conversion while the ADC is in BCTU only mode");
            injectedConversionStart.Value = false;
            return;
        }
        if(injectedChain.Count != 0 || currentChannel?.Item3 == ConversionDataType.Injected)
        {
            // Another injected chain is already running,
            // so we just keep the injectedConversionStart set and wait for the end of chain logic to pick up the new one
            this.DebugLog("New injected chain start requested while injected chain already running, queueing the injected chain after this one");
            endOfInjectedChainConversionInterrupt.Value = true;
            UpdateInterrupts();
            return;
        }
        injectedConversionStart.Value = false;
        injectedConversionAborted.Value = false;
        FillChainFromRegisters(injectedChannelsToBeConverted, injectedChain);
        if(injectedChain.Count == 0)
        {
            this.WarningLog("Attempted to start a injected chain with no channels");
            return;
        }
        this.DebugLog($"Starting injected chain with {injectedChain.Count} channels to be converted");
        isSingleItemInjectedChain = injectedChain.Count == 1;
        if(adcState.Value == ADCState.Idle)
        {
            // If the ADC was idle, we need to also start the conversion thread and set the correct starting frequency
            // Setup the first channel for conversion so we don't wait for an extra iteration
            var firstChannel = injectedChain.Dequeue();
            SetupInjectedConversion(firstChannel);
            var (firstChannelType, _) = firstChannel;
            var newFrequency = ConversionClockFrequency / ConversionCyclesForType(firstChannelType);
            conversionThread.Frequency = newFrequency;
            conversionThread.Start();
        }
        else if(currentChannel?.Item3 == ConversionDataType.Normal)
        {
            // If we are interrupting a normal chain, we stop the current conversion, and it is later resumed when the injected chain finishes
            // We need to put the current item back on top the of the queue. Queue<T> does not support this so we have to re-create the queue
            (var type, var index, var _, var _) = currentChannel.Value;
            normalChain = new Queue<(ChannelType, int)>(normalChain.Prepend((type, index)));
            currentChannel = null;
            // Immediatly start the injected conversion
            var firstChannel = injectedChain.Dequeue();
            SetupInjectedConversion(firstChannel);
        }
    }

    private void AbortChain()
    {
        // Lets the current conversion finish, and then aborts the chain
        if(injectedChain.Count != 0)
        {
            injectedConversionAborted.Value = true;
            // When an injected chain running over a normal chain is aborted, NSTART is cleared and the scan stopped
            normalConversionStart.Value = false;
        }
        injectedChain.Clear();
        normalChain.Clear();
        UpdateInterrupts();
    }

    private void AbortConversion()
    {
        // Aborts the current conversion, but continues the chain
        // Has no effect on a BCTU triggered conversion
        if(currentChannel is (var type, var index, var source, var _))
        {
            if(source == ConversionDataType.BCTU)
            {
                return;
            }
            // One special case: If this is the last conversion in a chain, we signal the chain as completed, unless the chain only has a single channel
            if(source == ConversionDataType.Injected && injectedChain.Count == 0)
            {
                if(!isSingleItemInjectedChain)
                {
                    endOfInjectedChainConversionInterrupt.Value = true;
                    UpdateInterrupts();
                }
            }
            if(source == ConversionDataType.Normal && normalChain.Count == 0)
            {
                if(!isSingleItemNormalChain)
                {
                    endOfChainInterrupt.Value = true;
                    UpdateInterrupts();
                }
            }
            // The ConvertNextChannel thread will continue the chain, but skip the current channel
            currentChannel = null;
        }
        // No effect if there is no current conversion
    }

    private void ConvertNextChannel()
    {
        if(currentChannel is (var currentType, var currentIndex, var currentSource, var callback))
        {
            SampleChannel(currentType, currentIndex, currentSource, callback);
            if(currentSource == ConversionDataType.Injected && injectedChain.Count == 0)
            {
                // End of injected chain
                endOfInjectedChainConversionInterrupt.Value = true;
                if(injectedConversionStart.Value)
                {
                    // JSTART gets cleared when the injected chain is triggered, so if it is set here,
                    // we should start a new injected chain as a new one was requested while the old one was running
                    UpdateInterrupts();
                    TriggerInjectedConversion();
                    return;
                }
            }
            if(currentSource == ConversionDataType.Normal && normalChain.Count == 0)
            {
                // End of normal chain
                endOfChainInterrupt.Value = true;
            }
        }
        // If current channel is null, that means the last conversion got aborted via a write to ABORT, or this is the first conversion since we started
        // In both cases we just skip the conversion step and move into the next channel in the chain

        // Current conversion handled, now we figure out what to do next
        if(pendingBCTUTrigger is (var bctuType, var bctuIndex, var doneCallback))
        {
            // BCTU triggers have highest priority, and preempts both types of chains
            SetupBCTUConversion(bctuType, bctuIndex, doneCallback);
        }
        else if(injectedChain.TryDequeue(out var injectedChannel))
        {
            // Injected chain preempts normal chain
            SetupInjectedConversion(injectedChannel);
        }
        else if(normalChain.TryDequeue(out var normalChannel))
        {
            SetupNormalConversion(normalChannel);
        }
        else
        {
            // No next channel means we are done with all current chains
            currentChannel = null;
            adcState.Value = ADCState.Idle;
            // If we are in continuous mode, trigger the normal chain again if NSTART is set, otherwise clear NSTART and stop the thread
            if(normalConversionMode.Value && normalConversionStart.Value)
            {
                TriggerNormalConversion();
            }
            else
            {
                normalConversionStart.Value = false;
                conversionThread.Stop();
            }
            UpdateInterrupts();
            return;
        }
        // Since the different types of channels have different sample times, we need to adjust the frequency of the thread
        // currentChannel is always non-null if we reach here
        if(currentChannel is (var nextType, _, _, _))
        {
            var newFrequency = ConversionClockFrequency / ConversionCyclesForType(nextType);
            conversionThread.Frequency = newFrequency;
        }
        UpdateInterrupts();
    }

    private void SetupBCTUConversion(ChannelType bctuType, int bctuIndex, Action<ushort> doneCallback)
    {
        currentChannel = (bctuType, bctuIndex, ConversionDataType.BCTU, doneCallback);
        pendingBCTUTrigger = null;
        bctuConversionStarted.Value = true;
        injectedConversionStarted.Value = false;
        normalConversionStarted.Value = false;
        adcState.Value = ADCState.Convert;
    }

    private void SetupNormalConversion((ChannelType, int) normalChannel)
    {
        (var type, var index) = normalChannel;
        currentChannel = (type, index, ConversionDataType.Normal, null);
        bctuConversionStarted.Value = false;
        injectedConversionStarted.Value = false;
        normalConversionStarted.Value = true;
        adcState.Value = ADCState.Convert;
    }

    private void SetupInjectedConversion((ChannelType, int) injectedChannel)
    {
        (var type, var index) = injectedChannel;
        currentChannel = (type, index, ConversionDataType.Injected, null);
        bctuConversionStarted.Value = false;
        injectedConversionStarted.Value = true;
        normalConversionStarted.Value = false;
        adcState.Value = ADCState.Convert;
    }

    private void SampleChannel(ChannelType type, int index, ConversionDataType conversionSource, Action<ushort>? callback)
    {
        // Get the sample and calculate the result
        var channel = TypeAndIndexToChannel(type, index);
        var volts = 0.0m;
        if(ADCContainer.TryGetByAddress(channel, out var source))
        {
            volts = source.Sample.Voltage / 1e6m;
        }
        var ratio = (volts - VrefLow) / (VrefHigh - VrefLow);
        ratio = Math.Clamp(ratio, 0, 1);
        var resolution = DecodeResolution(conversionResolution.Value);
        // A ratio of exactly 1 would give 2^resolution, one past the highest code. Clamp to the full-scale code,
        // otherwise the left aligned encoding below overflows and reads back as zero.
        var rawValue = (ushort)Math.Min(ratio * (1 << resolution), (1 << resolution) - 1);
        // The sample on the 15 bit right aligned scale. The analog watchdog thresholds are always expressed on
        // this scale, independent of resolution and WLSIDE, so the watchdog compares against this value.
        var scaledValue = (ulong)(rawValue << (15 - resolution));
        // Per the TRM, the conversion data is always 15 bits wide, and if WLSIDE is set the data is is bits [15:1], else [14:0]
        var encoded = (ushort)scaledValue;
        if(writeLeftAligned.Value)
        {
            encoded = (ushort)(encoded << 1);
        }
        // If the old data has not been read yet (conversionDataAvailable is true)
        // then we only overwrite if overwriteEnable is set, otherwise we do nothing
        if(conversionDataAvailableFlags[(int)type][index].Value && !overwriteEnable.Value)
        {
            this.DebugLog($"Sampled {type} channel {index} ({TypeAndIndexToChannel(type, index)}). No data written, as the register has not been read, and overwriteEnable is not set");
        }
        else
        {
            // Set the overwrite flag if there is unread data, otherwise clear it
            overwriteStatusFlags[(int)type][index].Value = conversionDataAvailableFlags[(int)type][index].Value;
            conversionDataTypes[(int)type][index].Value = conversionSource;
            conversionDataAvailableFlags[(int)type][index].Value = true;
            conversionData[(int)type][index].Value = encoded;
            this.NoisyLog($"Sampled {type} channel {index} ({TypeAndIndexToChannel(type, index)}). Source voltage {volts}V, encoded 0x{encoded:X}");
        }
        // Finally set the end of conversion interrupt status and DMA request (if enabled)
        endOfConversionInterrupts[(int)type][index].Value = true;
        switch(conversionSource)
        {
        case ConversionDataType.Normal:
            endOfConversionInterrupt.Value = true;
            break;
        case ConversionDataType.Injected:
            endOfInjectedConversionInterrupt.Value = true;
            break;
        case ConversionDataType.BCTU:
            endOfBCTUConversionInterrupt.Value = true;
            // If the ADC is not in BCTU only mode, BCTUSTART gets reset here, otherwise it remains set
            if(!BCTUOnlyMode)
            {
                bctuConversionStarted.Value = false;
            }
            break;
        }
        if(analogWatchdogEnable[(int)type][index].Value)
        {
            // Watchdog is enabled, so we need to check if the value is in range
            var selectedWatchdog = analogWatchdogSelect[(int)type][index].Value;
            var highThreshold = analogWatchdogHighThresholds[selectedWatchdog].Value;
            var lowThreshold = analogWatchdogLowThresholds[selectedWatchdog].Value;
            if(scaledValue > highThreshold)
            {
                analogWatchdogOutOfRange[(int)type][index].Value = true;
                highAnalogWatchdogInterrupts[selectedWatchdog].Value = true;
            }
            if(scaledValue < lowThreshold)
            {
                analogWatchdogOutOfRange[(int)type][index].Value = true;
                lowAnalogWatchdogInterrupts[selectedWatchdog].Value = true;
            }
        }
        if(dmaRequestEnables[(int)type][index].Value && dmaEnable.Value)
        {
            DMA.Set(true);
            // In Renode, the DMA triggers instantly when the line is set
            // With DCLR is 0, the DMA line should be set low after the controller has ACKd the request
            // Since this happens instantly, we just set the DMA low immediatly
            if(!dmaClearRequest.Value)
            {
                DMA.Set(false);
            }
        }
        // Fire any post conversion callback (Used for the BCTU)
        callback?.Invoke((ushort)scaledValue);
        // Intentionally no call to UpdateInterrupts() here, as we don't want to trigger interrupt handling until at the end of the calling function
    }

    private ulong ConversionCyclesForType(ChannelType type)
    {
        // This will not match hardware exactly, as it ignores the calibration settings. But should be accurate as a lower bound
        var sampleCycles = type switch
        {
            ChannelType.Precision => precisionSampleCycles.Value,
            ChannelType.Standard => standardSampleCycles.Value,
            ChannelType.External => externalSampleCycles.Value,
            _ => throw new UnreachableException($"Unexpected {nameof(ChannelType)} variant {type}")
        };
        sampleCycles = Math.Max(sampleCycles, 8); // Any value lower than 8 is still interpreted as 8
        // Conversion step time, 4 cycles per bit of resolution
        sampleCycles += 4 * (ulong)DecodeResolution(conversionResolution.Value);
        // 2 cycles for static data processing overhead
        sampleCycles += 2;
        if(averagingEnable.Value)
        {
            // We don't simulate the averaging step, but we do delay the conversion time to match
            sampleCycles = sampleCycles * (1ul << (int)(2 + averagingSelect.Value));
        }
        return sampleCycles;
    }

    private bool BCTUOnlyMode => !bctuMode.Value; // 0 Means BCTU only as trigger source, 1 means other sources are allowed

    private ulong ConversionClockFrequency => Math.Max(Frequency, 1) / (ulong)(1 << (int)conversionClockFrequencySelection.Value); // Guard against a crash if Frequency is 0. Can happen if the MC_CGM is misconfigured

    private decimal VrefHigh { get; }

    private decimal VrefLow { get; }

    private bool isSingleItemInjectedChain = false;
    private bool isSingleItemNormalChain = false;

    private (ChannelType, int, Action<ushort>)? pendingBCTUTrigger = null;
    private (ChannelType, int, ConversionDataType, Action<ushort>?)? currentChannel = null;

    private Queue<(ChannelType, int)> normalChain = new Queue<(ChannelType, int)>(); // Can't be readonly due to the need to recreate the normal chain when it gets preempted
    private readonly Queue<(ChannelType, int)> injectedChain = new Queue<(ChannelType, int)>();
    private readonly IManagedThread conversionThread;

    private readonly IFlagRegisterField overwriteEnable;
    private readonly IFlagRegisterField writeLeftAligned;
    private readonly IFlagRegisterField normalConversionMode;
    private readonly IFlagRegisterField normalConversionStart;
    private readonly IFlagRegisterField bctuEnable;
    private readonly IFlagRegisterField bctuMode;
    private readonly IEnumRegisterField<ADCState> adcState;
    private readonly IFlagRegisterField endOfBCTUConversionInterrupt;
    private readonly IFlagRegisterField endOfInjectedConversionInterrupt;
    private readonly IFlagRegisterField endOfInjectedChainConversionInterrupt;
    private readonly IFlagRegisterField endOfConversionInterrupt;
    private readonly IFlagRegisterField endOfChainInterrupt;
    private readonly IFlagRegisterField injectedConversionStart;
    private readonly IValueRegisterField conversionClockFrequencySelection;
    private readonly IFlagRegisterField powerDown;
    private readonly IFlagRegisterField injectedConversionAborted;
    private readonly IFlagRegisterField injectedConversionStarted;
    private readonly IFlagRegisterField[][] endOfConversionInterrupts = new IFlagRegisterField[ChannelTypes.Count][];
    private readonly IFlagRegisterField endOfBCTUConversionInterruptEnable;
    private readonly IFlagRegisterField endOfInjectedConversionInterruptEnable;
    private readonly IFlagRegisterField endOfInjectedChainConversionInterruptEnable;
    private readonly IFlagRegisterField endOfConversionInterruptEnable;
    private readonly IFlagRegisterField endOfChainInterruptEnable;
    private readonly IFlagRegisterField[][] endOfConversionInterruptEnables = new IFlagRegisterField[ChannelTypes.Count][];
    private readonly IFlagRegisterField[] highAnalogWatchdogInterrupts = new IFlagRegisterField[NumberOfWatchdogs];
    private readonly IFlagRegisterField[] lowAnalogWatchdogInterrupts = new IFlagRegisterField[NumberOfWatchdogs];
    private readonly IFlagRegisterField[] highAnalogWatchdogInterruptEnables = new IFlagRegisterField[NumberOfWatchdogs];
    private readonly IFlagRegisterField[] lowAnalogWatchdogInterruptEnables = new IFlagRegisterField[NumberOfWatchdogs];
    private readonly IFlagRegisterField dmaClearRequest;
    private readonly IFlagRegisterField dmaEnable;
    private readonly IFlagRegisterField[][] dmaRequestEnables = new IFlagRegisterField[ChannelTypes.Count][];
    private readonly IValueRegisterField[] analogWatchdogHighThresholds = new IValueRegisterField[NumberOfWatchdogs];
    private readonly IValueRegisterField[] analogWatchdogLowThresholds = new IValueRegisterField[NumberOfWatchdogs];
    private readonly IValueRegisterField precisionSampleCycles;
    private readonly IValueRegisterField standardSampleCycles;
    private readonly IValueRegisterField externalSampleCycles;
    private readonly IFlagRegisterField[][] normalChannelsToBeConverted = new IFlagRegisterField[ChannelTypes.Count][];
    private readonly IFlagRegisterField[][] injectedChannelsToBeConverted = new IFlagRegisterField[ChannelTypes.Count][];
    private readonly IFlagRegisterField[][] conversionDataAvailableFlags = new IFlagRegisterField[ChannelTypes.Count][];
    private readonly IFlagRegisterField[][] overwriteStatusFlags = new IFlagRegisterField[ChannelTypes.Count][];
    private readonly IEnumRegisterField<ConversionDataType>[][] conversionDataTypes = new IEnumRegisterField<ConversionDataType>[ChannelTypes.Count][];
    private readonly IValueRegisterField[][] conversionData = new IValueRegisterField[ChannelTypes.Count][];
    private readonly IValueRegisterField conversionResolution;
    private readonly IFlagRegisterField bctuConversionStarted;
    private readonly IFlagRegisterField normalConversionStarted;
    private readonly IFlagRegisterField averagingEnable;
    private readonly IValueRegisterField averagingSelect;
    private readonly IValueRegisterField[][] analogWatchdogSelect = new IValueRegisterField[ChannelTypes.Count][];
    private readonly IFlagRegisterField[][] analogWatchdogEnable = new IFlagRegisterField[ChannelTypes.Count][];
    private readonly IFlagRegisterField[][] analogWatchdogOutOfRange = new IFlagRegisterField[ChannelTypes.Count][];
    private static readonly IReadOnlyList<ChannelType> ChannelTypes = Enum.GetValues<ChannelType>();
    private readonly IFlagRegisterField selfTestWatchdogSequenceStatus;
    private readonly IFlagRegisterField selfTestStatusOverwrite;
    private readonly IFlagRegisterField errorInterruptAlgorithmCStatus;
    private readonly IFlagRegisterField errorInterruptAlgorithmS2Status;
    private readonly IFlagRegisterField errorInterruptAlgorithmS1Status;
    private readonly IFlagRegisterField errorInterruptAlgorithmS0Status;
    private readonly IFlagRegisterField maskInterruptSelfTestWatchdogSequence;
    private readonly IFlagRegisterField maskErrorInterruptAlgorithmC;
    private readonly IFlagRegisterField maskErrorInterruptAlgorithmS2;
    private readonly IFlagRegisterField maskErrorInterruptAlgorithmS1;
    private readonly IFlagRegisterField maskErrorInterruptAlgorithmS0;
    private readonly IFlagRegisterField faultMappingAlgorithmC;
    private readonly IFlagRegisterField faultMappingAlgorithmS;
    private const int NumberOfWatchdogs = 4;
    private const int NumberOfPrecisionChannels = 8;
    private const int NumberOfStandardChannels = 24;
    private const int NumberOfExternalChannels = 32;
    private const int WatchdogSelectFieldsPerRegister = 8;

    private enum ChannelType
    {
        Precision,
        Standard,
        External,
    }

    private enum ADCState : byte
    {
        // Commented out states are not simulated, values here in comments for ease of adding them should they be needed
        Idle = 0b000,
        PowerDown = 0b001,
        // Wait = 0b010,
        // Calibrate = 0b011,
        Convert = 0b100,
        // Done = 0b110,
    }

    private enum ConversionDataType : byte
    {
        Normal = 0b00,
        Injected = 0b01,
        BCTU = 0b10,
    }

    private enum Registers
    {
        MainConfiguration = 0x0,
        MainStatus = 0x4,
        InterruptStatus = 0x10,
        ChannelEndOfConversionPrecisionInput = 0x14,
        ChannelEndOfConversionStandardInput = 0x18,
        ChannelEndOfConversionExternalInput = 0x1C,
        InterruptMask = 0x20,
        EndOfConversionInterruptEnablePrecisionInput = 0x24,
        EndOfConversionInterruptEnableStandardInput = 0x28,
        EndOfConversionInterruptEnableExternalInput = 0x2C,
        AnalogWatchdogInterruptStatus = 0x30,
        AnalogWatchdogInterruptEnable = 0x34,
        DMAAccessConfiguration = 0x40,
        DMARequestEnablePrecisionInput = 0x44,
        DMARequestEnableStandardInput = 0x48,
        DMARequestEnableExternalInput = 0x4C,
        AnalogWatchdogThreshold0 = 0x60,
        AnalogWatchdogThreshold1 = 0x64,
        AnalogWatchdogThreshold2 = 0x68,
        AnalogWatchdogThreshold3 = 0x6C,
        PresamplingControl = 0x80,
        PresamplingEnablePrecisionInput = 0x84,
        PresamplingEnableStandardInput = 0x88,
        PresamplingEnableExternalInput = 0x8C,
        ConversionTimingPrecisionInput = 0x94,
        ConversionTimingStandardInput = 0x98,
        ConversionTimingExternalInput = 0x9C,
        NormalConversionEnablePrecisionInput = 0xA4,
        NormalConversionEnableStandardInput = 0xA8,
        NormalConversionEnableExternalInput = 0xAC,
        InjectedConversionEnablePrecisionInput = 0xB4,
        InjectedConversionEnableStandardInput = 0xB8,
        InjectedConversionEnableExternalInput = 0xBC,
        DelayStartOfDataConversion = 0xC4,
        PowerDownExitDelay = 0xC8,
        PrecisionInputConversionData0 = 0x100,
        // 8 registers total
        PrecisionInputConversionData7 = 0x11C,
        StandardInputConversionData0 = 0x180,
        // 8 registers total
        StandardInputConversionData7 = 0x1DC,
        ExternalInputConversionData0 = 0x200,
        ExternalInputConversionData7 = 0x27C,
        ChannelAnalogWatchdogSelectPrecisionInput0 = 0x2B0,
        ChannelAnalogWatchdogSelectStandardInput0 = 0x2C0,
        ChannelAnalogWatchdogSelectStandardInput1 = 0x2C4,
        ChannelAnalogWatchdogSelectStandardInput2 = 0x2C8,
        ChannelAnalogWatchdogSelectExternalInput0 = 0x2D0,
        ChannelAnalogWatchdogSelectExternalInput1 = 0x2D4,
        ChannelAnalogWatchdogSelectExternalInput2 = 0x2D8,
        ChannelAnalogWatchdogSelectExternalInput3 = 0x2DC,
        ChannelWatchdogEnablePrecisionInput = 0x2E0,
        ChannelWatchdogEnableStandardInput = 0x2E4,
        ChannelWatchdogEnableExternalInput = 0x2E8,
        AnalogWatchdogOutofRangePrecisionInput = 0x2F0,
        AnalogWatchdogOutofRangeStandardInput = 0x2F4,
        AnalogWatchdogOutofRangeExternalInput = 0x2F8,
        SelfTestConfiguration1 = 0x340, // The self test registers are generally 1 indexed instead of 0 indexed
        SelfTestConfiguration2 = 0x344,
        SelfTestConfiguration3 = 0x348,
        SelfTestBaudRate = 0x34C,
        SelfTestStatus1 = 0x350,
        SelfTestStatus2 = 0x354,
        SelfTestStatus3 = 0x358,
        SelfTestStatus4 = 0x35C,
        SelfTestConversionData1 = 0x370,
        // These registers are now back to being 0 indexed
        SelfTestAnalogWatchdogS0 = 0x380,
        SelfTestAnalogWatchdogS1 = 0x388,
        SelfTestAnalogWatchdogS2 = 0x38C,
        SelfTestAnalogWatchdogC0 = 0x394,
        SelfTestAnalogWatchdogC = 0x398,
        AnalogMiscellaneousInOut = 0x39C,
        ControlAndCalibrationStatus = 0x3A0,
        OffsetAndGainUser = 0x3A8,
        CalibrationValue2 = 0x3B4,
    }
}