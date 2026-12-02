//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using System.Diagnostics;

#nullable enable

namespace Antmicro.Renode.Peripherals.ARM_Ethos;

public partial class ARM_EthosU55
{
    protected override bool ValidatePoolingOperationRegisters()
    {
        return ValidateOperationRegisters(elementwise: false);
    }

    protected override RescaleMode GetRescaleMode(PoolMode mode, bool hasPadding)
    {
        var rescaleMode = mode switch
        {
            PoolMode.Max => RescaleMode.None,
            PoolMode.Average => hasPadding ? RescaleMode.AveragePool : RescaleMode.Normal,
            PoolMode.ReduceSum => RescaleMode.ShiftOnly,
            _ => throw new UnreachableException(),
        };
        return rescaleMode;
    }

    protected override bool TryGetPoolMode(ushort parameter, out PoolMode mode)
    {
        mode = default;
        switch(parameter)
        {
        case (ushort)PoolMode.Max:
        case (ushort)PoolMode.Average:
        case (ushort)PoolMode.ReduceSum:
            mode = (PoolMode)parameter;
            return true;
        default:
            return false;
        }
    }
}
