//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;

#nullable enable

namespace Antmicro.Renode.Peripherals.Miscellaneous;

public class STM32H7_DBGMCU : BasicDoubleWordPeripheral, IKnownSize
{
    public STM32H7_DBGMCU(IMachine machine) : base(machine)
    {
        DefineRegisters();
    }

    public long Size => 0x1000;

    private void DefineRegisters()
    {
        Registers.IdentityCodeRegister.Define(this)
            .WithValueField(0, 12, FieldMode.Read, valueProviderCallback: _ => deviceID, name: "DEV_ID")
            .WithReservedBits(12, 4)
            .WithValueField(16, 15, FieldMode.Read, valueProviderCallback: _ => revisionID, name: "REV_ID");

        Registers.ConfigurationRegister.Define(this)
            .WithTaggedFlag("DBGSLEEP_D1", 0)
            .WithTaggedFlag("DBGSTOP_D1", 1)
            .WithTaggedFlag("DBGSTBY_D1", 2)
            .WithReservedBits(3, 17)
            .WithTaggedFlag("TRACECLKEN", 20)
            .WithTaggedFlag("D1DBGCKEN", 21)
            .WithTaggedFlag("D3DBGCKEN", 22)
            .WithReservedBits(23, 5)
            .WithTaggedFlag("TRGOEN", 28)
            .WithReservedBits(29, 3);
        Registers.APB3PeripheralFreezeRegister.Define(this)
            .WithReservedBits(0, 6)
            .WithTaggedFlag("WWDG1", 6)
            .WithReservedBits(7, 25);
        Registers.APB1LPeripheralFreezeRegister.Define(this)
            .WithTaggedFlag("DBG_TIM2", 0)
            .WithTaggedFlag("DBG_TIM3", 1)
            .WithTaggedFlag("DBG_TIM4", 2)
            .WithTaggedFlag("DBG_TIM5", 3)
            .WithTaggedFlag("DBG_TIM6", 4)
            .WithTaggedFlag("DBG_TIM7", 5)
            .WithTaggedFlag("DBG_TIM12", 6)
            .WithTaggedFlag("DBG_TIM13", 7)
            .WithTaggedFlag("DBG_TIM14", 8)
            .WithTaggedFlag("DBG_LPTIM1", 9)
            .WithReservedBits(10, 11)
            .WithTaggedFlag("DBG_I2C1", 21)
            .WithTaggedFlag("DBG_I2C2", 22)
            .WithTaggedFlag("DBG_I2C3", 23)
            .WithReservedBits(24, 7);
        Registers.APB2PeripheralFreezeRegister.Define(this)
            .WithTaggedFlag("DBG_TIM1", 0)
            .WithTaggedFlag("DBG_TIM8", 1)
            .WithReservedBits(2, 14)
            .WithTaggedFlag("DBG_TIM15", 16)
            .WithTaggedFlag("DBG_TIM16", 17)
            .WithTaggedFlag("DBG_TIM17", 18)
            .WithReservedBits(19, 10)
            .WithTaggedFlag("DBG_HRTIM", 29)
            .WithReservedBits(30, 2);
        Registers.APB4PeripheralFreezeRegister.Define(this)
            .WithReservedBits(0, 7)
            .WithTaggedFlag("DBG_I2C4", 7)
            .WithReservedBits(8, 1)
            .WithTaggedFlag("DBG_LPTIM2", 9)
            .WithTaggedFlag("DBG_LPTIM3", 10)
            .WithTaggedFlag("DBG_LPTIM4", 11)
            .WithTaggedFlag("DBG_LPTIM5", 12)
            .WithReservedBits(13, 3)
            .WithTaggedFlag("DBG_RTC", 16)
            .WithReservedBits(17, 1)
            .WithTaggedFlag("DBG_IIWDG1", 18)
            .WithReservedBits(19, 12);
    }

    private readonly ulong deviceID = 0x450;
    private readonly ulong revisionID = 0x1001;

    private enum Registers
    {
        IdentityCodeRegister = 0x00,
        ConfigurationRegister = 0x04,
        // Reserved: 0x08 - 0x30
        APB3PeripheralFreezeRegister = 0x34,
        // Reserved: 0x38
        APB1LPeripheralFreezeRegister = 0x3C,
        // Reserved: 0x40 - 0x48
        APB2PeripheralFreezeRegister = 0x4C,
        // Reserved: 0x50
        APB4PeripheralFreezeRegister = 0x54,
    }
}
