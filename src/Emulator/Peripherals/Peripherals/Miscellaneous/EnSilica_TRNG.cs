//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;

namespace Antmicro.Renode.Peripherals.Miscellaneous;

public class EnSilica_TRNG : BasicDoubleWordPeripheral, IKnownSize
{
    public EnSilica_TRNG(IMachine machine) : base(machine)
    {
        random = EmulationManager.Instance.CurrentEmulation.RandomGenerator;
        IRQ = new GPIO();
        randomBytes = new byte[RandomBytesCount];
        BuildRegisterCollection();
    }

    public override void Reset()
    {
        base.Reset();
        inTestMode = false;
        Array.Clear(randomBytes, 0, randomBytes.Length);
        IRQ.Unset();
    }

    public long Size => 0x100;

    public GPIO IRQ { get; }

    private void BuildRegisterCollection()
    {
        Registers.Control.Define(this)
            .WithFlag(0, out start, FieldMode.Write, name: "S (Start)")
            .WithFlag(1, out interruptEnable, name: "IE (Interrupt enable)")
            .WithTag("PP (Post processing)", 2, 2)
            .WithFlag(4, out testMode, name: "T (Test mode)")
            .WithReservedBits(5, 27)
            // WriteControl uses S and T fields together.
            .WithWriteCallback((_, __) => WriteControl());

        Registers.Delay.Define(this)
            .WithTag("DLY (Startup delay)", 0, 8)
            .WithReservedBits(8, 24);

        Registers.ClockDivider.Define(this)
            .WithTag("DIV (Clock divider)", 0, 8)
            .WithReservedBits(8, 24);

        Registers.Status.Define(this)
            .WithFlag(0, out dataValid, FieldMode.Read | FieldMode.WriteOneToClear,
                name: "IS (Interrupt status)")
            .WithTaggedFlag("REP_ERR (Repetition Error)", 1)
            .WithTaggedFlag("PROPORTION_ERR (Adaptive Proportion Error)", 2)
            .WithTaggedFlag("FAILURE_TIMEOUT", 3)
            .WithTaggedFlag("PP_KAT (Post-processing Known-Answer-Test status)", 4)
            .WithReservedBits(5, 27)
            .WithWriteCallback((_, __) => UpdateIRQ());

        Registers.Data0.DefineMany(this, RandomBytesCount / sizeof(uint), stepInBytes: sizeof(uint),
            setup: (register, index) =>
                register.WithValueField(0, 32, FieldMode.Read,
                    valueProviderCallback: _ => BitConverter.ToUInt32(randomBytes, index * sizeof(uint)),
                    name: $"DATA{index}"));
        Registers.MonitorControl.Define(this)
            .WithTag("REP_CUTOFF (Health monitor Repetition Cutoff)", 0, 8);

        Registers.MonitorFailureTimeout.Define(this)
            .WithTag("MONITOR_FAILURE_TIMEOUT", 0, 32);

        Registers.MonitorAdaptiveProportionControl.Define(this)
            .WithTag("ADAPT_CUTOFF", 0, 16)
            .WithTag("MONITOR_WINDOW", 16, 16);
    }

    private void WriteControl()
    {
        switch((start.Value, testMode.Value))
        {
        case (true, false):
            dataValid.Value = false;
            inTestMode = false;
            SetNewRandomBytes();
            break;
        case (true, true):
            dataValid.Value = false;
            if(inTestMode)
            {
                this.NoisyLog("Reentering test mode");
            }
            inTestMode = true;
            break;
        case (false, false):
            if(inTestMode)
            {
                inTestMode = false;
                SetNewRandomBytes();
            }
            break;
        case (false, true):
            if(!inTestMode)
            {
                this.NoisyLog("Attempted to enter test mode without Start. Test mode entry rejected");
            }
            break;
        }
        UpdateIRQ();
    }

    private void SetNewRandomBytes()
    {
        random.NextBytes(randomBytes);
        dataValid.Value = true;
        this.NoisyLog($"Generated random bytes: {BitConverter.ToString(randomBytes)}");
    }

    private void UpdateIRQ()
    {
        // Health-monitor errors are not simulated. IRQ is based only on data-ready status.
        var active = dataValid.Value && interruptEnable.Value;
        if(IRQ.IsSet != active)
        {
            this.NoisyLog($"TRNG IRQ {(active ? "set" : "cleared")}");
        }
        IRQ.Set(active);
    }

    private IFlagRegisterField start;
    private IFlagRegisterField interruptEnable;
    private IFlagRegisterField dataValid;
    private IFlagRegisterField testMode;
    private bool inTestMode;

    private readonly PseudorandomNumberGenerator random;
    private readonly byte[] randomBytes;

    private const int RandomBytesCount = 32;

    private enum Registers
    {
        Control = 0x00,
        Delay = 0x04,
        ClockDivider = 0x08,
        Status = 0x0C,
        Data0 = 0x10,
        MonitorControl = 0x30,
        MonitorFailureTimeout = 0x34,
        MonitorAdaptiveProportionControl = 0x38,
    }
}
