//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System.Collections.Generic;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

#nullable enable

namespace Antmicro.Renode.Peripherals.Timers
{
    [AllowedTranslations(AllowedTranslation.DoubleWordToQuadWord)]
    public class RiscVMachineTimer : IQuadWordPeripheral, IKnownSize, IHasFrequency, IRiscVTimeProvider, INumberedGPIOOutput
    {
        public RiscVMachineTimer(IMachine machine, ulong frequency, int numberOfTargets = 1)
        {
            if(numberOfTargets < 1)
            {
                throw new ConstructionException($"Invalid numberOfTargets: provided {numberOfTargets} but should be greater or equal to 1.");
            }

            this.machine = machine;
            Connections = Enumerable.Range(0, numberOfTargets).ToDictionary(i => i, _ => (IGPIO)new GPIO());

            for(var i = 0; i < numberOfTargets; i++)
            {
                var target = i;
                var timer = new ComparingTimer(machine.ClockSource, frequency, this, $"mTimer{target}", direction: Time.Direction.Ascending, workMode: Time.WorkMode.Periodic, eventEnabled: true, enabled: true);
                timer.CompareReached += () =>
                {
                    UpdateInterrupt(target);
                };

                mTimers.Add(timer);
            }

            var registersMap = new Dictionary<long, QuadWordRegister>();

            registersMap.Add((long)Registers.Time, new QuadWordRegister(this)
                .WithValueField(0, 64, name: "TIME",
                    valueProviderCallback: _ => TimerValue,
                    writeCallback: (_, value) =>
                    {
                        foreach(var timer in mTimers)
                        {
                            timer.Value = value;
                        }
                    })
                .WithWriteCallback((_, __) => UpdateInterrupts()));

            for(var i = 0; i < numberOfTargets; i++)
            {
                var target = i;
                registersMap.Add((long)Registers.Compare + 8 * target, new QuadWordRegister(this)
                    .WithValueField(0, 64, name: $"COMPARE{target}",
                        valueProviderCallback: _ => mTimers[target].Compare,
                        writeCallback: (_, value) => mTimers[target].Compare = value)
                    .WithWriteCallback((_, __) => UpdateInterrupt(target)));
            }

            RegistersCollection = new QuadWordRegisterCollection(this, registersMap);
        }

        public void Reset()
        {
            foreach(var timer in mTimers)
            {
                timer.Reset();
            }
            UpdateInterrupts();
        }

        public ulong ReadQuadWord(long offset)
        {
            return RegistersCollection.Read(offset);
        }

        public void WriteQuadWord(long offset, ulong val)
        {
            RegistersCollection.Write(offset, val);
        }

        public QuadWordRegisterCollection RegistersCollection { get; }

        public GPIO IRQ => (GPIO)Connections[0];

        public IReadOnlyDictionary<int, IGPIO> Connections { get; }

        public long Size => 8 + 8 * mTimers.Count;

        public ulong Frequency
        {
            get => mTimers[0].Frequency;
            set
            {
                foreach(var timer in mTimers)
                {
                    timer.Frequency = value;
                }
            }
        }

        public ulong TimerValue
        {
            get
            {
                if(machine.GetSystemBus(this).TryGetCurrentCPU(out var cpu))
                {
                    cpu.SyncTime();
                }
                return mTimers[0].Value;
            }
        }

        private void UpdateInterrupts()
        {
            for(var i = 0; i < mTimers.Count; i++)
            {
                UpdateInterrupt(i);
            }
        }

        private void UpdateInterrupt(int target)
        {
            bool shouldInterrupt = mTimers[target].Value >= mTimers[target].Compare;
            this.Log(LogLevel.Noisy, "Setting IRQ for target {0}: {1}", target, shouldInterrupt);
            Connections[target].Set(shouldInterrupt);
        }

        private readonly IMachine machine;

        private readonly List<ComparingTimer> mTimers = new List<ComparingTimer>();

        enum Registers
        {
            Time = 0x00,
            Compare = 0x08,
        }
    }
}
