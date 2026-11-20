//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using System.Collections.Generic;
using System.Linq;

using Antmicro.Renode.Logging;

#nullable enable

namespace Antmicro.Renode.Peripherals.IRQControllers.PLIC
{
    public class IrqContext
    {
        public IrqContext(uint id, IPlatformLevelInterruptController irqController)
        {
            this.irqController = irqController;
            this.id = id;

            enabledSources = new HashSet<IrqSource>();
        }

        public override string ToString()
        {
            return $"[Context #{id}]";
        }

        public void Reset()
        {
            enabledSources.Clear();

            RefreshInterrupt();
        }

        public void RefreshInterrupt()
        {
            var isPending = false;
            foreach(var source in enabledSources)
            {
                source.LatchAssertedLevel();
                isPending |= source.CanBeClaimed;
            }

            var forcedContext = irqController.ForcedContext;
            if(forcedContext != -1 && this.id != forcedContext)
            {
                irqController.Connections[(int)this.id].Set(false);
                return;
            }

            irqController.Connections[(int)this.id].Set(isPending);
        }

        public void CompleteHandlingInterrupt(IrqSource irq)
        {
            irqController.Log(LogLevel.Noisy, "Completing irq {0} at {1}", irq.Id, this);
            irq.Complete();
        }

        public void EnableSource(IrqSource s, bool enabled)
        {
            if(enabled)
            {
                enabledSources.Add(s);
            }
            else
            {
                enabledSources.Remove(s);
            }
            irqController.Log(LogLevel.Noisy, "{0} source #{1} @ {2}", enabled ? "Enabling" : "Disabling", s.Id, this);
        }

        public bool IsSourceEnabled(IrqSource s)
        {
            return enabledSources.Contains(s);
        }

        public uint AcknowledgePendingInterrupt()
        {
            IrqSource? pendingIrq;

            var forcedContext = irqController.ForcedContext;
            if(forcedContext != -1 && this.id != forcedContext)
            {
                pendingIrq = null;
            }
            else
            {
                pendingIrq = enabledSources.Where(x => x.CanBeClaimed)
                    .OrderByDescending(x => x.Priority)
                    .ThenBy(x => x.Id).FirstOrDefault();
            }

            if(pendingIrq == null)
            {
                irqController.Log(LogLevel.Noisy, "There is no pending interrupt to acknowledge at the moment for {0}. Currently enabled sources: {1}", this, string.Join(", ", enabledSources.Select(x => x.ToString())));
                return 0;
            }
            pendingIrq.Claim();

            irqController.Log(LogLevel.Noisy, "Acknowledging pending interrupt #{0} @ {1}", pendingIrq.Id, this);

            return pendingIrq.Id;
        }

        private readonly uint id;
        private readonly IPlatformLevelInterruptController irqController;
        private readonly HashSet<IrqSource> enabledSources;
    }
}
