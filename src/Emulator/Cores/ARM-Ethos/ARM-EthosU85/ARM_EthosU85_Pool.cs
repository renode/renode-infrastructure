//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

#nullable enable

namespace Antmicro.Renode.Peripherals.ARM_Ethos;

public partial class ARM_EthosU85
{
    protected override RescaleMode GetRescaleMode(PoolMode mode, bool hasPadding)
    {
        // U85 TRM pooling uses rescale_mode_normal, except for average pooling.
        var rescaleMode = mode == PoolMode.Average ? RescaleMode.AveragePool : RescaleMode.Normal;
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
        case (ushort)PoolMode.Sum:
        case (ushort)PoolMode.None:
        case (ushort)PoolMode.Min:
        case (ushort)PoolMode.ArgMaxX:
        case (ushort)PoolMode.ArgMaxY:
            mode = (PoolMode)parameter;
            return true;
        default:
            return false;
        }
    }
}
