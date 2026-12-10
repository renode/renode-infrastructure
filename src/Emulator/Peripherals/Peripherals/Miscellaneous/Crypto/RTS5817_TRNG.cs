//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public sealed class RTS5817_TRNG : BasicDoubleWordPeripheral, IKnownSize
    {
        public RTS5817_TRNG(IMachine machine) : base(machine)
        {
            random = EmulationManager.Instance.CurrentEmulation.RandomGenerator;
            DefineRegisters();
        }

        public override void Reset()
        {
            base.Reset();
            fifoCleared = false;
        }

        public long Size => 0x80;

        private void DefineRegisters()
        {
            Registers.Status.Define(this)
                .WithReservedBits(0, 1)
                .WithFlag(1, FieldMode.Read, valueProviderCallback: _ => fifoCleared, name: "FIFO_CLEARED")
                .WithReservedBits(2, 6)
                .WithFlag(8, FieldMode.Read, valueProviderCallback: _ => !GeneratingData, name: "RNG_IDLE")
                .WithFlag(9, FieldMode.Read, valueProviderCallback: _ => false, name: "HEALTH_TEST_ACTIVE")
                .WithFlag(10, FieldMode.Read, valueProviderCallback: _ => GeneratingData, name: "GENERATING_RANDOM_DATA")
                .WithFlag(11, FieldMode.Read, valueProviderCallback: _ => false, name: "HALTED")
                .WithReservedBits(12, 20)
            ;

            Registers.Control.Define(this, 0x2) // clk_en comes up set out of the PUF reset
                .WithFlag(0, out funEnabled, name: "FUN_EN")
                .WithFlag(1, out clkEnabled, name: "CLK_EN")
                .WithReservedBits(2, 30)
                .WithChangeCallback((_, value) =>
                {
                    // Data is only pushed to the FIFO once the engine is running, so a FIFO that
                    // was cleared before the TRNG was enabled no longer counts as cleared.
                    if((value & ControlEnableMask) == ControlEnableMask)
                    {
                        fifoCleared = false;
                    }
                })
            ;

            Registers.DataPath.Define(this)
                // Selects what rn_dat returns: 0x20000 - RNG data, 0x30000 - raw entropy.
                .WithValueField(0, 32, name: "RNG_CONFIG")
            ;

            Registers.HealthTestClear.Define(this)
                .WithFlag(0, FieldMode.Write, writeCallback: (_, value) =>
                {
                    if(value)
                    {
                        this.Log(LogLevel.Debug, "Clearing the RNG FIFO");
                        fifoCleared = true;
                    }
                }, name: "HT_CLR")
                .WithReservedBits(1, 31)
            ;

            Registers.DataOut.Define(this)
                .WithValueField(0, 32, FieldMode.Read, valueProviderCallback: _ => ReadRandomData(), name: "RN_DAT")
            ;
        }

        private uint ReadRandomData()
        {
            if(!GeneratingData)
            {
                // The macro outputs a fixed pattern when the TRNG function or its clock is disabled.
                this.Log(LogLevel.Debug, "TRNG is disabled - returning the fixed 0xDEADDEAD pattern");
                return DisabledDataPattern;
            }

            return (uint)random.NextUlong();
        }

        private bool GeneratingData => funEnabled.Value && clkEnabled.Value;

        private IFlagRegisterField funEnabled;
        private IFlagRegisterField clkEnabled;

        private bool fifoCleared;

        private readonly PseudorandomNumberGenerator random;

        private const uint DisabledDataPattern = 0x0;
        private const uint ControlEnableMask = 0x3;

        private enum Registers : long
        {
            Status = 0x10,
            Control = 0x20,
            DataPath = 0x24,
            HealthTestClear = 0x6C,
            DataOut = 0x70,
        }
    }
}
