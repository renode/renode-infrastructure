//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using System;
using System.Diagnostics;

using Antmicro.Renode.Logging;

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

    protected override bool ValidatePoolConfiguration(PoolMode mode, PoolGeometry geometry, IfmUpscaleMode upscale, AccumulatorInput accumulatorInput, FusedActivation activation)
    {
        var useIfm = mode != PoolMode.None;
        var useIfm2 = accumulatorInput == AccumulatorInput.Ifm2;

        return CheckPoolAssertions(mode, geometry, upscale) // NPU_OP_POOL
            && (!useIfm || ValidateIfm(upscale, geometry.StrideX, geometry.StrideY)) // read_ifm
            && (!useIfm2 || ValidateIfm2(readAccumulator: true, geometry.AccumulatorBits)) // read_ifm2
            && ValidateOutputZeroPoint(FeatureMap.Ofm, (FusedActivationU85)activation) // activation
            && ValidateOfm(); // write_ofm
    }

    // U85 TRM 3.10.10 NPU_OP_POOL asserts.
    private bool CheckPoolAssertions(PoolMode mode, PoolGeometry geometry, IfmUpscaleMode upscale)
    {
        bool Check(bool condition, string message)
        {
            if(!condition)
            {
                this.ErrorLog("Invalid {0} pooling: {1}", mode, message);
            }
            return condition;
        }

        var (ifmSigned, ifmByteLength) = DecodeActivationType(commandRegisters.IfmPrecision, isOfm: false);

        var valid = Check(geometry.DilationX == 1 && geometry.DilationY == 1, "kernel dilation is not allowed")
            // Check pad range
            && Check(geometry.InputWidth >= 1 && geometry.InputHeight >= 1, "padding leaves an empty IFM")
            // Check IFM precision
            && Check(ifmByteLength == 1 || (ifmSigned && (ifmByteLength == 2 || ifmByteLength == 4)), "the IFM must be 8-bit or signed 16/32-bit")
            // Accumulator format must be 32-bit except for sum, reduce_sum or null pooling modes
            && Check(geometry.AccumulatorBits == 32 || mode == PoolMode.Sum || mode == PoolMode.ReduceSum || mode == PoolMode.None,
                "a 48-bit accumulator requires sum, reduce_sum or none");
        if(!valid)
        {
            return false;
        }

        var depthFirst = ((commandRegisters.KernelStride >> 2) & 1) == 0;
        var decomposition8x8 = ((commandRegisters.KernelStride >> 5) & 1) == 0;

        // Check IFM precision and kernel size for each mode
        switch(mode)
        {
        case PoolMode.Max:
        case PoolMode.Min:
            return Check((long)geometry.KernelHeight * geometry.KernelWidth <= 65536, "the kernel exceeds 65536 elements")
                && Check(geometry.KernelHeight <= 256 || geometry.KernelWidth <= 256, "kernel height and width both exceed 256")
                && Check(upscale != IfmUpscaleMode.InsertZeros, "zero-insertion upscale is not allowed");
        case PoolMode.Average:
            return Check(geometry.KernelHeight <= 8 && geometry.KernelWidth <= 8, "the kernel exceeds 8x8")
                && Check(Math.Max(geometry.PadTop, geometry.PadBottom) < geometry.KernelHeight && Math.Max(geometry.PadLeft, geometry.PadRight) < geometry.KernelWidth,
                    "padding must be smaller than the kernel")
                && Check(decomposition8x8, "8x8 decomposition is required")
                && Check(ifmByteLength != 4, "a 32-bit IFM is not allowed");
        case PoolMode.ReduceSum:
            return Check(geometry.KernelHeight == 1 && geometry.KernelWidth == 1, "a 1x1 kernel is required")
                && Check(geometry.StrideX == 1 && geometry.StrideY == 1, "a stride of 1 is required")
                && Check(upscale == IfmUpscaleMode.None, "IFM upscale is not allowed")
                && Check(depthFirst, "depth-first weight order is required")
                && Check(commandRegisters.IfmZeroPoint == 0, "the IFM zero point must be 0")
                && Check(geometry.OutputDepth == 1, "the OFM depth must be 1");
        case PoolMode.Sum:
            // The 65536 kernel limits always hold for the 16-bit KERNEL_*_M1 fields.
            return Check(ifmByteLength != 4, "a 32-bit IFM is not allowed");
        case PoolMode.None:
            // "A pooling mode of none cannot be chained."
            return Check(!IsChained(FeatureMap.Ofm), "the OFM cannot be chained");
        case PoolMode.ArgMaxX:
        case PoolMode.ArgMaxY:
            var alongX = mode == PoolMode.ArgMaxX;
            return Check(ifmByteLength != 4, "a 32-bit IFM is not allowed")
                && Check(decomposition8x8, "8x8 decomposition is required")
                && Check(alongX ? geometry.KernelHeight == 1 : geometry.KernelWidth == 1, alongX ? "the kernel height must be 1" : "the kernel width must be 1")
                && Check(geometry.StrideX == 1 && geometry.StrideY == 1, "a stride of 1 is required")
                && Check(alongX ? geometry.OutputWidth == 1 : geometry.OutputHeight == 1, alongX ? "the OFM width must be 1" : "the OFM height must be 1")
                && Check(upscale == IfmUpscaleMode.None, "IFM upscale is not allowed");
        default:
            throw new UnreachableException();
        }
    }
}
