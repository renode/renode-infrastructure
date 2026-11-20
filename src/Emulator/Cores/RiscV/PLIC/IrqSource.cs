//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using Antmicro.Renode.Logging;

#nullable enable

namespace Antmicro.Renode.Peripherals.IRQControllers.PLIC
{
    public class IrqSource
    {
        public IrqSource(uint id, IPlatformLevelInterruptController irqController)
        {
            this.parent = irqController;

            Id = id;
            Reset();
        }

        public override string ToString()
        {
            return $"IrqSource id: {Id}, priority: {Priority}, state: {State}";
        }

        public void Reset()
        {
            Priority = DefaultPriority;
            State = false;
            IsPending = false;
            inService = false;
        }

        public void Claim()
        {
            IsPending = false;
            inService = true;
        }

        public void Complete()
        {
            inService = false;
            // A software request may have set the pending bit since the claim.
            IsPending |= State;
        }

        public void LatchAssertedLevel()
        {
            IsPending |= State && !inService;
        }

        public bool IsPending { get; set; }

        public bool CanBeClaimed => IsPending && !inService && Priority != 0;

        public uint Id { get; private set; }

        public uint Priority
        {
            get { return priority; }

            set
            {
                if(value == priority)
                {
                    return;
                }

                parent.Log(LogLevel.Noisy, "Setting priority {0} for source #{1}", value, Id);
                priority = value;
            }
        }

        public bool State
        {
            get { return state; }

            set
            {
                if(value == state)
                {
                    return;
                }

                state = value;
                parent.Log(LogLevel.Noisy, "Setting state to {0} for source #{1}", value, Id);
            }
        }

        private uint priority;
        private bool state;
        private bool inService;

        private readonly IPlatformLevelInterruptController parent;

        // 1 is the default, lowest value. 0 means "no interrupt".
        private const uint DefaultPriority = 1;
    }
}