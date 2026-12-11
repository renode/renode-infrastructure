//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Extensions;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Timers;

#nullable enable

namespace Antmicro.Renode.Peripherals.IRQControllers
{
    public class CoreLevelInterruptor : IDoubleWordPeripheral, IQuadWordPeripheral, IKnownSize, INumberedGPIOOutput, IRiscVTimeProvider, IHasFrequency
    {
        public CoreLevelInterruptor(IMachine machine, ulong frequency, int numberOfTargets = 1, ulong divider = 1)
        {
            this.machine = machine;
            this.timerFrequency = frequency;
            if(numberOfTargets < 1)
            {
                throw new ConstructionException("Invalid numberOfTargets: provided {numberOfTargets} but should be greater or equal to 1.");
            }
            for(var i = 0; i < numberOfTargets; i++)
            {
                var hartId = i;
                irqs[2 * hartId] = new GPIO();
                irqs[2 * hartId + 1] = new GPIO();

                var timer = new ComparingTimer(machine.ClockSource, timerFrequency, this, hartId.ToString(), enabled: true, eventEnabled: true, divider: divider);
                timer.CompareReached += () => irqs[2 * hartId + 1].Set(true);

                mTimers.Add(timer);
            }

            var dwRegistersMap = new Dictionary<long, DoubleWordRegister>();
            var qwRegistersMap = new Dictionary<long, QuadWordRegister>
            {
                {
                    (long)Registers.MTime, new QuadWordRegister(this).WithValueField(0, 64,
                        valueProviderCallback: _ => TimerValue,
                        writeCallback: (_, value) =>
                    {
                        foreach(var timer in mTimers)
                        {
                            timer.Value = value;
                        }
                    })
                }
            };

            for(var hart = 0; hart < numberOfTargets; ++hart)
            {
                var hartId = hart;
                dwRegistersMap.Add((long)Registers.MSipHart0 + 4 * hartId, new DoubleWordRegister(this).WithFlag(0, writeCallback: (_, value) => { irqs[2 * hartId].Set(value); }));
                qwRegistersMap.Add((long)Registers.MTimeCmpHart0 + 8 * hartId, new QuadWordRegister(this).WithValueField(0, 64, valueProviderCallback: _ => mTimers[hartId].Compare, writeCallback: (_, value) =>
                {
                    irqs[2 * hartId + 1].Set(false);
                    mTimers[hartId].Compare = value;
                    if(TimerValue >= value)
                    {
                        irqs[2 * hartId + 1].Set(true);
                    }
                }));
            }

            dwRegisters = new DoubleWordRegisterCollection(this, dwRegistersMap);
            qwRegisters = new QuadWordRegisterCollection(this, qwRegistersMap);

            Connections = new ReadOnlyDictionary<int, IGPIO>(irqs);
        }

        public void Reset()
        {
            dwRegisters.Reset();
            qwRegisters.Reset();
            foreach(var irq in irqs.Values)
            {
                irq.Set(false);
            }
            foreach(var timer in mTimers)
            {
                timer.Reset();
                // The input clock is independent of the timer's reset state.
                timer.Frequency = timerFrequency;
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            // mtime and mtimecmp are 64 bit registers and a 32 bit access reaches one of their halves
            var isQuadWordRegisterHalf = qwRegisters.HasRegisterAtOffset(offset) || qwRegisters.HasRegisterAtOffset(offset - 4);
            if(isQuadWordRegisterHalf)
            {
                return this.ReadDoubleWordUsingQuadWord(offset);
            }
            return dwRegisters.Read(offset);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            var isQuadWordRegisterHalf = qwRegisters.HasRegisterAtOffset(offset) || qwRegisters.HasRegisterAtOffset(offset - 4);
            if(isQuadWordRegisterHalf)
            {
                this.WriteDoubleWordUsingQuadWord(offset, value);
                return;
            }
            dwRegisters.Write(offset, value);
        }

        public ulong ReadQuadWord(long offset)
        {
            if(qwRegisters.HasRegisterAtOffset(offset))
            {
                return qwRegisters.Read(offset);
            }
            return this.ReadQuadWordUsingDoubleWord(offset);
        }

        public void WriteQuadWord(long offset, ulong value)
        {
            if(qwRegisters.HasRegisterAtOffset(offset))
            {
                qwRegisters.Write(offset, value);
                return;
            }
            this.WriteQuadWordUsingDoubleWord(offset, value);
        }

        public ulong TimerValue
        {
            get
            {
                if(machine.TryGetCurrentCPU(out var cpu))
                {
                    cpu.SyncTime();
                }

                return mTimers[0].Value;
            }
        }

        public long Size => 0x10000;

        public ulong Frequency
        {
            get => timerFrequency;
            set
            {
                if(value == 0)
                {
                    throw new ArgumentException("Frequency cannot be zero.");
                }
                if(timerFrequency == value)
                {
                    return;
                }

                timerFrequency = value;
                foreach(var timer in mTimers)
                {
                    timer.Frequency = value;
                }
            }
        }

        public IReadOnlyDictionary<int, IGPIO> Connections { get; }

        protected void AddRegister(long offset, DoubleWordRegister register)
        {
            dwRegisters.AddRegister(offset, register);
        }

        private ulong timerFrequency;

        private readonly DoubleWordRegisterCollection dwRegisters;
        private readonly QuadWordRegisterCollection qwRegisters;
        private readonly Dictionary<int, IGPIO> irqs = new Dictionary<int, IGPIO>();
        private readonly List<ComparingTimer> mTimers = new List<ComparingTimer>();
        private readonly IMachine machine;

        private enum Registers : long
        {
            MSipHart0 = 0x0,
            MTimeCmpHart0 = 0x4000,
            MTime = 0xBFF8
        }
    }
}
