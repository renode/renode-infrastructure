//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using System.Diagnostics;

using Antmicro.Renode.Logging;

#nullable enable

namespace Antmicro.Renode.Peripherals.ARM_Ethos;

public partial class ARM_EthosU55
{
    protected override bool ValidatePoolConfiguration(PoolMode mode, PoolGeometry geometry, IfmUpscaleMode upscale, AccumulatorInput accumulatorInput, FusedActivation activation)
    {
        if(!ValidateOperationRegisters(elementwise: false))
        {
            return false;
        }

        if(mode == PoolMode.ReduceSum)
        {
            // Table 4-127: channel reduction supports 1x1 upscaling only.
            if(upscale != IfmUpscaleMode.None)
            {
                this.ErrorLog("Channel reduction does not support IFM upscale");
                return false;
            }

            // Table 4-127: channel reduction has no input padding.
            if(geometry.HasPadding)
            {
                this.ErrorLog("Channel reduction does not support IFM padding");
                return false;
            }
        }
        else
        {
            // Table 4-124: average pool: 0-3 top/left, 0-4 bottom/right
            if(mode == PoolMode.Average && (geometry.PadTop > 3 || geometry.PadLeft > 3 || geometry.PadBottom > 4 || geometry.PadRight > 4))
            {
                this.ErrorLog("Average pooling allows padding up to 3 top/left and 4 bottom/right");
                return false;
            }

            // Table 4-124: max pooling only supports nearest-neighbor upscale.
            if(upscale == IfmUpscaleMode.InsertZeros && mode == PoolMode.Max)
            {
                this.ErrorLog("Max pooling only supports nearest-neighbor IFM upscale");
                return false;
            }
            // Padding is applied after upscale, so a 2x2 upscale must use a stride of 1x1.
            if(upscale != IfmUpscaleMode.None && (geometry.StrideX != 1 || geometry.StrideY != 1))
            {
                this.ErrorLog("A 2x2 IFM upscale requires a stride of 1x1");
                return false;
            }
        }

        // TODO: Validate all configuration options
        // Table 4-124: a 40-bit accumulator is only available for average pooling without padding;
        // Table 4-127 allows it for reduction.
        if(geometry.AccumulatorBits == 40 && (mode == PoolMode.Max || (mode == PoolMode.Average && geometry.HasPadding)))
        {
            this.ErrorLog("A 40-bit accumulator is not supported for {0} pooling", mode);
            return false;
        }
        return true;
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
