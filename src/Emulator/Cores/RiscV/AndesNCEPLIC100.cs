//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Utilities;

#nullable enable

namespace Antmicro.Renode.Peripherals.IRQControllers
{
    [AllowedTranslations(AllowedTranslation.QuadWordToDoubleWord | AllowedTranslation.ByteToDoubleWord)]
    public class AndesNCEPLIC100 : PlatformLevelInterruptController, IKnownSize, IProvidesRegisterCollection<DoubleWordRegisterCollection>
    {
        public AndesNCEPLIC100(int numberOfSources, int numberOfContexts, bool prioritiesEnabled = true)
            : base(numberOfSources, numberOfContexts, prioritiesEnabled)
        {
            // Each bit indicates the trigger type of the corresponding interrupt source.
            Registers.StartOfTriggerTypeArray.Define32Many(this, (uint)GetSourceRegisterCount(numberOfSources), (register, index) =>
            {
                register.WithFlags(0, 32, mode: FieldMode.Read, valueProviderCallback: (_, __) => IsEdgeTriggered);
            }, name: "Trigger type array");
        }

        public DoubleWordRegisterCollection RegistersCollection => base.registers;

        protected override DoubleWordRegister CreatePendingRegister(int firstSource)
        {
            // The NCEPLIC100 also accepts write-one-to-set software requests.
            return base.CreatePendingRegister(firstSource).WithWriteCallback((_, value) =>
            {
                lock(irqSources)
                {
                    foreach(var bit in BitHelper.GetSetBits(value))
                    {
                        var sourceNumber = firstSource + bit;
                        if(!IsIrqSourceAvailable(sourceNumber))
                        {
                            this.WarningLog("Trying to set pending non-existing source: {0}", sourceNumber);
                            continue;
                        }
                        irqSources[sourceNumber].IsPending = true;
                    }
                    RefreshInterrupts();
                }
            });
        }

        private const bool IsEdgeTriggered = false;

        private enum Registers : long
        {
            StartOfTriggerTypeArray = 0x1080,
        }
    }
}
