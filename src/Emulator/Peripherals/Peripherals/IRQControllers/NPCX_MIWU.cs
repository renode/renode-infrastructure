//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus.Wrappers;

namespace Antmicro.Renode.Peripherals.IRQControllers;

public class NPCX_MIWU : BasicBytePeripheral, IGPIOReceiver, IKnownSize, IHasMappedRegisters
{
    public NPCX_MIWU(IMachine machine) : base(machine)
    {
        groups = Enumerable.Range(0, GroupCount).Select(i => new Group(i, this)).ToArray();
        IRQs = groups.Select(x => x.IRQ).ToArray();
        mapper = new RegisterMapper(typeof(NPCX_MIWU));
        for(var i = 1; i < GroupCount; i++)
        {
            mapper.RegisterEnumMapping(typeof(Registers), i * GroupSize);
        }

        DefineRegisters();
        Reset();
    }

    public void OnGPIO(int number, bool value)
    {
        if(number < 0 || number >= InputSignals)
        {
            this.WarningLog($"Input #{number} is out of range of [0; {InputSignals}), ignoring the change");
            return;
        }

        if(TryGetGroupIndexAndInput(number, out var groupIndex, out var groupInput))
        {
            groups[groupIndex].UpdateInput(groupInput, value);
        }
    }

    public override void Reset()
    {
        base.Reset();
        foreach(var bank in groups)
        {
            bank.Reset();
        }
    }

    public string OffsetToString(long offset) => mapper.ToString(offset);

    public RegisterMapper GetRegisterMapperForRegion(string tag) => mapper;

    public GPIO[] IRQs { get; }

    public long Size => 0x100;

    protected override void DefineRegisters()
    {
        for(var index = 0; index < GroupCount; index++)
        {
            var groupId = index;
            (Registers.EdgeDetection + groupId * GroupSize).Define(this)
                .WithEnumFields(0, 1, 8, out groups[groupId].EdgeDetection, name: $"WKED{groupId}")
                .WithWriteCallback((_, _) => groups[groupId].UpdateInterrupt());

            (Registers.AnyEdgeDetection + groupId * GroupSize).Define(this)
                .WithFlags(0, 8, out groups[groupId].AnyEdgeDetection, name: $"WKED{groupId}");

            (Registers.WakeUpDetectionMode + groupId * GroupSize).Define(this)
                .WithEnumFields(0, 1, 8, out groups[groupId].DetectionMode, name: $"WKMOD${groupId}",
                    changeCallback: (i, _, _) => groups[groupId].UpdateInput(i, groups[groupId].GetValue(i)));

            (Registers.Pending + groupId * GroupSize).Define(this)
                .WithFlags(0, 8, FieldMode.Read | FieldMode.WriteToSet, name: $"WKPD${groupId}",
                    valueProviderCallback: (i, _) => groups[groupId].GetPending(i),
                    writeCallback: (i, _, value) => groups[groupId].SetPending(i, value))
                .WithWriteCallback((_, _) => groups[groupId].UpdateInterrupt());

            (Registers.PendingClear + groupId * GroupSize).Define(this)
                .WithFlags(0, 8, FieldMode.Write, name: $"WKPCL{groupId}",
                    writeCallback: (i, _, value) => groups[groupId].ClearPending(i, value))
                .WithWriteCallback((_, _) => groups[groupId].UpdateInterrupt());

            (Registers.Enabled + groupId * GroupSize).Define(this)
                .WithFlags(0, 8, out groups[groupId].InterruptEnabled, name: $"WKE{groupId}")
                .WithWriteCallback((_, _) => groups[groupId].UpdateInterrupt());

            (Registers.WakeUpStatus + groupId * GroupSize).Define(this)
                .WithFlags(0, 8, FieldMode.Read, name: $"WKST{groupId}",
                    valueProviderCallback: (i, _) => groups[groupId].GetValue(i));

            (Registers.WakeUpInputEnable + groupId * GroupSize).Define(this, 0xFF)
                .WithFlags(0, 8, name: $"WKINE{groupId}")
                .WithWriteCallback((_, _) => groups[groupId].UpdateInterrupt());
        }

        Registers.LowestPendingWakeUp.Define(this, 0xF7)
            .WithValueField(0, 3, out var pendingInput, FieldMode.Read, name: "PND_IN")
            .WithReservedBits(3, 1)
            .WithValueField(4, 3, out var pendingGroup, FieldMode.Read, name: "PND_GRP")
            .WithBeforeReadCallback(_ =>
            {
                pendingGroup.Value = 0xF;
                for(var i = 0; i < groups.Length; i++)
                {
                    if(groups[i].LowestPending is int lowestPending)
                    {
                        pendingGroup.Value = (ulong)lowestPending;
                        break;
                    }
                }
                pendingInput.Value = pendingGroup.Value < (ulong)groups.Length ? (ulong)groups[pendingInput.Value].LowestPending.Value : 0x7;
            });
    }

    private bool TryGetGroupIndexAndInput(int input, out int groupIndex, out int groupInput)
    {
        groupIndex = (input - 10) / 10;
        groupInput = (input - 10) - groupIndex * 10;
        if((groupIndex is >= GroupCount or < 0) || groupInput is >= InputsPerGroup or < 0)
        {
            this.WarningLog($"#{input} is not a valid {nameof(NPCX_MIWU)} input signal number");
            return false;
        }
        return true;
    }

    private readonly Group[] groups;
    private readonly RegisterMapper mapper;

    private const int GroupSize = 0x10;
    private const int GroupCount = 8;
    private const int InputsPerGroup = 8;
    private const int InputSignals = GroupCount * InputsPerGroup;

    private struct Group
    {
        public Group(int index, NPCX_MIWU parent)
        {
            IRQ = new GPIO();
            this.index = index;
            this.parent = parent;
            state = new (bool Pending, bool Preious)[InputsPerGroup];
        }

        public void Reset()
        {
            Array.Clear(state);
            IRQ.Unset();
        }

        public void UpdateInput(int i, bool newValue)
        {
            var detectionMode = DetectionMode[i].Value;
            if(detectionMode == NPCX_MIWU.DetectionMode.Edge && state[i].Value == newValue)
            {
                // No edge has been detected
                return;
            }

            state[i].Pending = (detectionMode, AnyEdgeDetection[i].Value, EdgeDetection[i].Value, newValue) switch
            {
                (NPCX_MIWU.DetectionMode.Level, _, NPCX_MIWU.EdgeDetection.High, true) => true,
                (NPCX_MIWU.DetectionMode.Level, _, NPCX_MIWU.EdgeDetection.Low, false) => true,
                (NPCX_MIWU.DetectionMode.Edge, true, _, _) => true,
                (NPCX_MIWU.DetectionMode.Edge, _, NPCX_MIWU.EdgeDetection.Rising, true) => true,
                (NPCX_MIWU.DetectionMode.Edge, _, NPCX_MIWU.EdgeDetection.Falling, false) => true,
                _ => false,
            };

            LowestPending = CalculateLowestPending();
            UpdateInterrupt();
            state[i].Value = newValue;
        }

        public void UpdateInterrupt()
        {
            var value = false;
            for(var i = 0; i < InputsPerGroup; i++)
            {
                if(state[i].Pending && InterruptEnabled[i].Value)
                {
                    value = true;
                    break;
                }
            }

            IRQ.Set(value);
            parent.DebugLog($"IRQ[{index}] = {value}");
        }

        public bool GetValue(int i) => state[i].Value;

        public bool GetPending(int i) => state[i].Pending;

        public void SetPending(int i, bool value)
        {
            if(value)
            {
                state[i].Pending = true;
                LowestPending = CalculateLowestPending();
            }
        }

        public void ClearPending(int i, bool value)
        {
            if(value)
            {
                if(DetectionMode[i].Value == NPCX_MIWU.DetectionMode.Level)
                {
                    // With level detection a pending signal cannot be cleared
                    return;
                }
                state[i].Pending = false;
                LowestPending = CalculateLowestPending();
            }
        }

        public GPIO IRQ { get; }

        public int? LowestPending { get; private set; }

        public IEnumRegisterField<EdgeDetection>[] EdgeDetection;
        public IFlagRegisterField[] AnyEdgeDetection;
        public IEnumRegisterField<DetectionMode>[] DetectionMode;
        public IFlagRegisterField[] InterruptEnabled;

        private int? CalculateLowestPending()
        {
            return state.Select((x, i) => x.Pending ? (int?)i : null).Where(x => x is not null).FirstOrDefault();
        }

        private readonly int index;
        private readonly NPCX_MIWU parent;
        private readonly (bool Pending, bool Value)[] state;
    }

    private enum EdgeDetection
    {
        High = 0,
        Low = 1,
        Rising = High,
        Falling = Low,
    }

    private enum DetectionMode
    {
        Edge = 0,
        Level = 1,
    }

    private enum Registers
    {
        EdgeDetection       = 0x0, // WKEDGnx
        AnyEdgeDetection    = 0x1, // WKAEDGnx
        WakeUpDetectionMode = 0x2, // WKMODnx
        Pending             = 0x3, // WKPNDnx
        PendingClear        = 0x4, // WKPCLnx
        Enabled             = 0x5, // WKENnx
        WakeUpStatus        = 0x6, // WKSTnx
        WakeUpInputEnable   = 0x7, // WKINENnx
        LowestPendingWakeUp = 0xE, // LOW_PND_WUn
    }
}
