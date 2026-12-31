//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2026 NXP
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;

namespace Antmicro.Renode.Peripherals.Miscellaneous;

// Caliptra Subsystem lifecycle controller (lc_ctrl), as seen by the MCU.
// Register layout follows caliptra-mcu-sw registers/generated-firmware/src/lc_ctrl.rs,
// behaviour follows caliptra-mcu-sw emulator/periph/src/lc_ctrl.rs.
//
// The lifecycle state uses the OpenTitan state indices (OpenTitan_LifeCycleState).
// LC_STATE reports the 5-bit index replicated six times across 30 bits. The
// default state, TEST_UNLOCKED0 with transition count 1, matches an
// unprovisioned device.
//
// Transitions follow the reference: software claims the CLAIM_TRANSITION_IF
// mutex by writing 0x96 (it reads 0x96 while claimed and 0x69 otherwise),
// programs TRANSITION_TARGET and TRANSITION_TOKEN_0..3, and writes
// TRANSITION_CMD.START. Each attempt that passes the target and counter checks
// increments LC_TRANSITION_CNT, and every attempt moves the state to
// POST_TRANSITION. On success STATUS reports TRANSITION_SUCCESSFUL and the
// target state takes effect on the next reset. On failure READY is dropped and
// one of TRANSITION_ERROR, TRANSITION_COUNT_ERROR or TOKEN_ERROR is set.
//
// The RAW -> TEST_UNLOCKED0 transition checks the raw unlock token against the
// caliptra-ss netlist constant. The other conditional transitions use tokens
// stored hashed and scrambled in the OTP SECRET_LC_TRANSITION partition; that
// is not modeled, so those tokens are accepted with a warning.
//
// The lifecycle state and transition count survive resets, like the OTP
// LIFE_CYCLE partition they come from. The OTP itself is not updated.
public class Caliptra_LC_Controller : BasicDoubleWordPeripheral, IKnownSize
{
    public Caliptra_LC_Controller(IMachine machine, uint lcStateIndex = (uint)OpenTitan_LifeCycleState.TestUnlocked0, uint lcTransitionCount = 1) : base(machine)
    {
        if(lcStateIndex > (uint)OpenTitan_LifeCycleState.Post_transition)
        {
            throw new ConstructionException($"lcStateIndex must be at most 0x{(uint)OpenTitan_LifeCycleState.Post_transition:X}, got 0x{lcStateIndex:X}");
        }
        if(lcTransitionCount > MaxTransitionCount)
        {
            throw new ConstructionException($"lcTransitionCount must be at most {MaxTransitionCount}, got {lcTransitionCount}");
        }
        state = (OpenTitan_LifeCycleState)lcStateIndex;
        transitionCount = lcTransitionCount;
        DefineRegisters();
        Reset();
    }

    public override void Reset()
    {
        base.Reset();
        if(pendingState.HasValue)
        {
            state = pendingState.Value;
            pendingState = null;
        }
        else if(state == OpenTitan_LifeCycleState.Post_transition)
        {
            // A failed transition leaves the stored state untouched.
            state = stateBeforeTransition;
        }
        mutexClaimed = false;
    }

    public OpenTitan_LifeCycleState State => state;

    public uint TransitionCount => transitionCount;

    public long Size => 0x8C;

    private void DefineRegisters()
    {
        Registers.AlertTest.Define(this)
            .WithFlag(0, FieldMode.Write, name: "FATAL_PROG_ERROR")
            .WithFlag(1, FieldMode.Write, name: "FATAL_STATE_ERROR")
            .WithFlag(2, FieldMode.Write, name: "FATAL_BUS_INTEG_ERROR")
            .WithReservedBits(3, 29);

        Registers.Status.Define(this, StatusResetValue)
            .WithFlag(0, FieldMode.Read, name: "INITIALIZED")
            .WithFlag(1, out ready, FieldMode.Read, name: "READY")
            .WithFlag(2, FieldMode.Read, name: "EXT_CLOCK_SWITCHED")
            .WithFlag(3, out transitionSuccessful, FieldMode.Read, name: "TRANSITION_SUCCESSFUL")
            .WithFlag(4, out transitionCountError, FieldMode.Read, name: "TRANSITION_COUNT_ERROR")
            .WithFlag(5, out transitionError, FieldMode.Read, name: "TRANSITION_ERROR")
            .WithFlag(6, out tokenError, FieldMode.Read, name: "TOKEN_ERROR")
            .WithFlag(7, FieldMode.Read, name: "FLASH_RMA_ERROR")
            .WithFlag(8, FieldMode.Read, name: "OTP_ERROR")
            .WithFlag(9, FieldMode.Read, name: "STATE_ERROR")
            .WithFlag(10, FieldMode.Read, name: "BUS_INTEG_ERROR")
            .WithFlag(11, FieldMode.Read, name: "OTP_PARTITION_ERROR")
            .WithReservedBits(12, 20);

        Registers.ClaimTransitionIfRegwen.Define(this, 0x1)
            .WithFlag(0, out claimEnabled, FieldMode.Read | FieldMode.WriteZeroToClear, name: "REGWEN")
            .WithReservedBits(1, 31);

        Registers.ClaimTransitionIf.Define(this)
            .WithValueField(0, 8, valueProviderCallback: _ => mutexClaimed ? MutexTrue : MutexFalse, writeCallback: (_, value) =>
            {
                if(!claimEnabled.Value)
                {
                    this.WarningLog("CLAIM_TRANSITION_IF write ignored, CLAIM_TRANSITION_IF_REGWEN is cleared");
                    return;
                }
                mutexClaimed = value == MutexTrue;
                if(!mutexClaimed)
                {
                    transitionTarget.Value = 0;
                    foreach(var token in tokens)
                    {
                        token.Value = 0;
                    }
                }
            }, name: "MUTEX")
            .WithReservedBits(8, 24);

        Registers.TransitionRegwen.Define(this)
            .WithFlag(0, FieldMode.Read, valueProviderCallback: _ => mutexClaimed, name: "REGWEN")
            .WithReservedBits(1, 31);

        Registers.TransitionCommand.Define(this)
            .WithFlag(0, FieldMode.Write, writeCallback: (_, value) =>
            {
                if(!value)
                {
                    return;
                }
                if(!mutexClaimed)
                {
                    this.WarningLog("TRANSITION_CMD write ignored, the transition interface is not claimed");
                    return;
                }
                ExecuteTransition();
            }, name: "START")
            .WithReservedBits(1, 31);

        Registers.TransitionControl.Define(this)
            .WithFlag(0, name: "EXT_CLOCK_EN")
            .WithFlag(1, name: "VOLATILE_RAW_UNLOCK")
            .WithReservedBits(2, 30);

        Registers.TransitionToken0.DefineMany(this, TokenCount, (register, idx) =>
        {
            register.WithValueField(0, 32, out tokens[idx], writeCallback: (previous, _) => TransitionWriteGuard(tokens[idx], previous), name: "TOKEN");
        }, name: "TRANSITION_TOKEN");

        Registers.TransitionTarget.Define(this)
            .WithValueField(0, 30, out transitionTarget, writeCallback: (previous, _) => TransitionWriteGuard(transitionTarget, previous), name: "STATE")
            .WithReservedBits(30, 2);

        Registers.OtpVendorTestControl.Define(this)
            .WithValueField(0, 32, name: "OTP_VENDOR_TEST_CTRL");

        Registers.OtpVendorTestStatus.Define(this)
            .WithValueField(0, 32, FieldMode.Read, name: "OTP_VENDOR_TEST_STATUS");

        Registers.LifecycleState.Define(this)
            .WithValueField(0, 30, FieldMode.Read, valueProviderCallback: _ => StateMnemonic((uint)state), name: "STATE")
            .WithReservedBits(30, 2);

        Registers.LifecycleTransitionCount.Define(this)
            .WithValueField(0, 5, FieldMode.Read, valueProviderCallback: _ => transitionCount, name: "CNT")
            .WithReservedBits(5, 27);

        Registers.LifecycleIdState.Define(this)
            .WithValueField(0, 32, FieldMode.Read, name: "LC_ID_STATE");

        Registers.HardwareRevision0.Define(this)
            .WithValueField(0, 16, FieldMode.Read, name: "PRODUCT_ID")
            .WithValueField(16, 16, FieldMode.Read, name: "SILICON_CREATOR_ID");

        Registers.HardwareRevision1.Define(this)
            .WithValueField(0, 8, FieldMode.Read, name: "REVISION_ID")
            .WithReservedBits(8, 24);

        Registers.DeviceId0.DefineMany(this, DeviceIdCount, (register, idx) =>
        {
            register.WithValueField(0, 32, FieldMode.Read, name: "DEVICE_ID");
        }, name: "DEVICE_ID");

        Registers.ManufacturingState0.DefineMany(this, ManufacturingStateCount, (register, idx) =>
        {
            register.WithValueField(0, 32, FieldMode.Read, name: "MANUF_STATE");
        }, name: "MANUF_STATE");
    }

    private void TransitionWriteGuard(IValueRegisterField field, ulong previous)
    {
        // As in the reference, the target and the tokens can only be set while the mutex is held.
        if(!mutexClaimed)
        {
            this.WarningLog("Transition register write ignored, the transition interface is not claimed");
            field.Value = previous;
        }
    }

    private void ExecuteTransition()
    {
        var mnemonic = (uint)transitionTarget.Value;
        var target = mnemonic & 0x1F;
        if(StateMnemonic(target) != mnemonic || target > (uint)OpenTitan_LifeCycleState.Post_transition)
        {
            this.WarningLog("Invalid transition target mnemonic 0x{0:X8}", mnemonic);
            TransitionFailed(transitionError);
            return;
        }
        if(transitionCount >= MaxTransitionCount)
        {
            this.WarningLog("Transition counter exhausted ({0} transitions)", transitionCount);
            TransitionFailed(transitionCountError);
            return;
        }
        // The counter is incremented before the checks below, as in hardware.
        transitionCount++;

        var to = (OpenTitan_LifeCycleState)target;
        if(!TryGetTokenRequirement(state, to, out var requirement))
        {
            this.WarningLog("Illegal lifecycle transition {0} -> {1}", state, to);
            TransitionFailed(transitionError);
            return;
        }
        switch(requirement)
        {
        case TokenRequirement.RawUnlock:
            if(!RawUnlockTokenMatches())
            {
                this.WarningLog("Raw unlock token mismatch for {0} -> {1}", state, to);
                TransitionFailed(tokenError);
                return;
            }
            break;
        case TokenRequirement.OtpToken:
            this.WarningLog("Transition {0} -> {1} requires an OTP token, which is not checked", state, to);
            break;
        }

        this.InfoLog("Lifecycle transition {0} -> {1}, effective after reset", state, to);
        stateBeforeTransition = state;
        pendingState = to;
        state = OpenTitan_LifeCycleState.Post_transition;
        transitionSuccessful.Value = true;
    }

    private void TransitionFailed(IFlagRegisterField errorFlag)
    {
        if(state != OpenTitan_LifeCycleState.Post_transition)
        {
            stateBeforeTransition = state;
        }
        state = OpenTitan_LifeCycleState.Post_transition;
        ready.Value = false;
        errorFlag.Value = true;
    }

    private bool RawUnlockTokenMatches()
    {
        for(var i = 0; i < TokenCount; i++)
        {
            if((uint)tokens[i].Value != RawUnlockToken[i])
            {
                return false;
            }
        }
        return true;
    }

    // Legal transitions of the caliptra-ss lifecycle controller.
    private static bool TryGetTokenRequirement(OpenTitan_LifeCycleState from, OpenTitan_LifeCycleState to, out TokenRequirement requirement)
    {
        requirement = TokenRequirement.None;
        if(from == OpenTitan_LifeCycleState.Raw)
        {
            if(to == OpenTitan_LifeCycleState.TestUnlocked0)
            {
                requirement = TokenRequirement.RawUnlock;
                return true;
            }
            return to == OpenTitan_LifeCycleState.Scrap;
        }
        if(IsTestUnlocked(from) && (uint)to == (uint)from + 1 && IsTestLocked(to))
        {
            return true;
        }
        if(IsTestLocked(from) && (uint)to == (uint)from + 1 && IsTestUnlocked(to))
        {
            requirement = TokenRequirement.OtpToken;
            return true;
        }
        if((from == OpenTitan_LifeCycleState.TestUnlocked7 && to == OpenTitan_LifeCycleState.Dev)
            || (from == OpenTitan_LifeCycleState.Dev && (to == OpenTitan_LifeCycleState.Prod || to == OpenTitan_LifeCycleState.Rma))
            || (from == OpenTitan_LifeCycleState.Prod && (to == OpenTitan_LifeCycleState.Prod_end || to == OpenTitan_LifeCycleState.Rma)))
        {
            requirement = TokenRequirement.OtpToken;
            return true;
        }
        if(to == OpenTitan_LifeCycleState.Scrap)
        {
            return IsTestUnlocked(from) || IsTestLocked(from)
                || from == OpenTitan_LifeCycleState.Dev || from == OpenTitan_LifeCycleState.Prod
                || from == OpenTitan_LifeCycleState.Prod_end || from == OpenTitan_LifeCycleState.Rma;
        }
        return false;
    }

    private static bool IsTestUnlocked(OpenTitan_LifeCycleState s)
    {
        return s >= OpenTitan_LifeCycleState.TestUnlocked0 && s <= OpenTitan_LifeCycleState.TestUnlocked7 && (uint)s % 2 == 1;
    }

    private static bool IsTestLocked(OpenTitan_LifeCycleState s)
    {
        return s >= OpenTitan_LifeCycleState.TestLocked0 && s <= OpenTitan_LifeCycleState.TestLocked6 && (uint)s % 2 == 0;
    }

    private static uint StateMnemonic(uint s)
    {
        s &= 0x1F;
        return (s << 25) | (s << 20) | (s << 15) | (s << 10) | (s << 5) | s;
    }

    private IFlagRegisterField ready;
    private IFlagRegisterField transitionSuccessful;
    private IFlagRegisterField transitionCountError;
    private IFlagRegisterField transitionError;
    private IFlagRegisterField tokenError;
    private IFlagRegisterField claimEnabled;
    private IValueRegisterField transitionTarget;
    private readonly IValueRegisterField[] tokens = new IValueRegisterField[TokenCount];

    private bool mutexClaimed;
    private OpenTitan_LifeCycleState state;
    private OpenTitan_LifeCycleState stateBeforeTransition;
    private OpenTitan_LifeCycleState? pendingState;
    private uint transitionCount;

    private const uint MutexTrue = 0x96;
    private const uint MutexFalse = 0x69;
    private const uint MaxTransitionCount = 24;
    private const uint StatusResetValue = 0x3;
    private const int TokenCount = 4;
    private const uint DeviceIdCount = 8;
    private const uint ManufacturingStateCount = 8;

    // RndCnstRawUnlockToken from caliptra-ss lc_ctrl_pkg.sv, as TRANSITION_TOKEN_0..3 values.
    private static readonly uint[] RawUnlockToken = { 0xB532A0CA, 0x74CE9687, 0xA2ECEF9A, 0x6141BE65 };

    private enum TokenRequirement
    {
        None,
        RawUnlock,
        OtpToken,
    }

    private enum Registers
    {
        AlertTest = 0x00,
        Status = 0x04,
        ClaimTransitionIfRegwen = 0x08,
        ClaimTransitionIf = 0x0C,
        TransitionRegwen = 0x10,
        TransitionCommand = 0x14,
        TransitionControl = 0x18,
        TransitionToken0 = 0x1C,
        TransitionTarget = 0x2C,
        OtpVendorTestControl = 0x30,
        OtpVendorTestStatus = 0x34,
        LifecycleState = 0x38,
        LifecycleTransitionCount = 0x3C,
        LifecycleIdState = 0x40,
        HardwareRevision0 = 0x44,
        HardwareRevision1 = 0x48,
        DeviceId0 = 0x4C,
        ManufacturingState0 = 0x6C,
    }
}
