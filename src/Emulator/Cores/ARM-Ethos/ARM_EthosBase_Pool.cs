//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using System;
using System.Diagnostics;

using Antmicro.Renode.Logging;
using Antmicro.Renode.Utilities;

#nullable enable

namespace Antmicro.Renode.Peripherals.ARM_Ethos;

public abstract partial class ARM_EthosBase
{
    protected virtual bool ValidatePoolingOperationRegisters()
    {
        return true;
    }

    protected bool ExecutePool(ushort parameter, out FeatureMapTiles? output)
    {
        output = null;
        if(!TryGetPoolMode(parameter, out var mode))
        {
            this.ErrorLog("Invalid OP_POOL mode: {0}", parameter);
            return false;
        }
        // NPU_OP_POOL: null pooling doesn't read the IFM, and IFM2 is only read as accumulator input.
        var useIfm = mode != PoolMode.None;

        if(!TryPrepareActivation(out var activation))
        {
            this.ErrorLog("Pooling activation {0} is invalid", CommonRegisters.Activation);
            return false;
        }

        if(!TryGetIfmUpscale(out var upscale))
        {
            return false;
        }
        if(!ValidatePoolingOperationRegisters() || !TryGetAccumulatorBits(out var accumulatorBits))
        {
            return false;
        }

        if(!TryGetAccumulatorInputType(out var accumulatorInput))
        {
            return false;
        }
        var useIfm2 = accumulatorInput == AccumulatorInput.Ifm2;

        var kernelXDilation = BitHelper.GetBits(CommonRegisters.KernelStride)[3] ? 2 : 1;
        var kernelYDilation = BitHelper.GetBits(CommonRegisters.KernelStride)[4] ? 2 : 1;
        var kernelWidth = (CommonRegisters.KernelWidthM1 / kernelXDilation) + 1;
        var kernelHeight = (CommonRegisters.KernelHeightM1 / kernelYDilation) + 1;
        var (kernelStrideX, kernelStrideY) = GetKernelStrides();

        if(mode == PoolMode.ReduceSum)
        {
            // Table 4-127: channel reduction supports 1x1 upscaling only.
            if(upscale != IfmUpscaleMode.None)
            {
                this.ErrorLog("Channel reduction does not support IFM upscale");
                return false;
            }
        }
        else
        {
            // Table 4-124: max pooling only supports nearest-neighbor upscale.
            if(upscale == IfmUpscaleMode.InsertZeros && mode == PoolMode.Max)
            {
                this.ErrorLog("Max pooling only supports nearest-neighbor IFM upscale");
                return false;
            }
            // Padding is applied after upscale, so a 2x2 upscale must use a stride of 1x1.
            if(upscale != IfmUpscaleMode.None && (kernelStrideX != 1 || kernelStrideY != 1))
            {
                this.ErrorLog("A 2x2 IFM upscale requires a stride of 1x1");
                return false;
            }
        }

        var (inputWidth, inputHeight, inputDepth) = GetTensorDimensions(FeatureMap.Ifm);
        var (outputWidth, outputHeight, outputDepth) = GetOfmStripeDimensions();

        // An upscaled IFM is read in its 2x coordinates and mapped back to the
        // stored elements, so bounds checks use the upscaled dimensions.
        var upscaleFactor = upscale == IfmUpscaleMode.None ? 1 : 2;
        var upscaledWidth = inputWidth * upscaleFactor;
        var upscaledHeight = inputHeight * upscaleFactor;

        FeatureMapTiles? input = null;
        if(useIfm && !TryReadFeatureMap(FeatureMap.Ifm, inputWidth, inputHeight, inputDepth, out input))
        {
            return false;
        }

        FeatureMapTiles? ifm2Accumulators = null;
        if(useIfm2 && !TryReadFeatureMap(FeatureMap.Ifm2, outputWidth, outputHeight, outputDepth, out ifm2Accumulators))
        {
            return false;
        }

        // U85 TRM write_ofm: storage none writes no OFM, only the result flag. The U55 always has storage.
        var writesOfm = GetActivationStorage(FeatureMap.Ofm) != TileStorage.None;
        if(writesOfm && !TryReadFeatureMap(FeatureMap.Ofm, outputWidth, outputHeight, outputDepth, out output))
        {
            return false;
        }

        var topPad = BitHelper.GetValue(CommonRegisters.IfmPadTop, 0, 15);
        var leftPad = BitHelper.GetValue(CommonRegisters.IfmPadLeft, 0, 15);
        var bottomPad = BitHelper.GetValue(CommonRegisters.IfmPadBottom, 0, 16);
        var rightPad = BitHelper.GetValue(CommonRegisters.IfmPadRight, 0, 16);
        var hasPadding = topPad != 0 || leftPad != 0 || bottomPad != 0 || rightPad != 0;

        // TODO: Validate all configuration options
        // Table 4-124: a 40-bit accumulator is only available for average
        // pooling without padding; Table 4-127 allows it for reduction.
        if(accumulatorBits == 40 && (mode == PoolMode.Max || (mode == PoolMode.Average && hasPadding)))
        {
            this.ErrorLog("A 40-bit accumulator is not supported for {0} pooling", mode);
            return false;
        }

        var rescaleMode = GetRescaleMode(mode, hasPadding);
        if(rescaleMode == RescaleMode.Normal && (((CommonRegisters.OfmPrecision >> 8) & 1) == 0))
        {
            if(!TryUpdateBiasScaleShiftStream())
            {
                return false;
            }
        }

        this.Log(LogLevel.Debug,
            "POOL configuration: kernel={0}x{1}, stride={2}x{3}, dilation={4}x{5}, output={6}x{7}x{8}, pad={9},{10},{11},{12}, mode={13}",
            kernelWidth, kernelHeight, kernelStrideX, kernelStrideY, kernelXDilation, kernelYDilation,
            outputWidth, outputHeight, outputDepth, topPad, leftPad, bottomPad, rightPad, mode);

        // OPTIMIZATION: decode the IFM once when windows overlap. Decoded values use stored IFM coordinates,
        // so only without upscale, and only when OFM channel oc reads IFM channel oc (not reduce sum).
        var inputValues = input != null && mode != PoolMode.ReduceSum && upscale == IfmUpscaleMode.None && input.Depth == outputDepth
            ? DecodeInputForReuseIfBeneficial(input, (double)outputHeight * outputWidth * outputDepth * kernelHeight * kernelWidth)
            : null;

        // The reset value of read_accumulator().
        long identity = mode switch
        {
            PoolMode.Max or PoolMode.ArgMaxX or PoolMode.ArgMaxY => int.MinValue,
            PoolMode.Min => int.MaxValue,
            _ => 0,
        };

        for(var oY = 0; oY < outputHeight; oY++)
        {
            for(var oX = 0; oX < outputWidth; oX++)
            {
                for(var oD = 0; oD < outputDepth; oD++)
                {
                    // read_accumulator(): acc_input = ifm2 starts from the IFM2 accumulator (U85 only).
                    var accumulator = ifm2Accumulators is not null
                        ? Accumulate(0, GetFeatureMapValue(ifm2Accumulators, oY, oX, oD), accumulatorBits)
                        : identity;
                    var validCount = 0;

                    if(mode == PoolMode.ReduceSum)
                    {
                        for(var iC = 0; iC < inputDepth; iC++)
                        {
                            var value = GetFeatureMapValue(input!, oY, oX, iC);
                            accumulator = unchecked(accumulator + value);
                        }
                    }
                    else if(mode != PoolMode.None)
                    {
                        for(var kY = 0; kY < kernelHeight; kY++)
                        {
                            for(var kX = 0; kX < kernelWidth; kX++)
                            {
                                var iX = -leftPad + oX * kernelStrideX + kX * kernelXDilation;
                                var iY = -topPad + oY * kernelStrideY + kY * kernelYDilation;
                                var iC = oD;
                                var pad = iX < 0 || iY < 0 || iX >= upscaledWidth || iY >= upscaledHeight;

                                // Don't include padding in calculations
                                if(pad)
                                {
                                    continue;
                                }
                                validCount++;

                                var value = inputValues != null
                                    ? inputValues[(iY * input!.Width + iX) * input.Depth + oD]
                                    : GetUpscaledIfmValue(input!, iY, iX, oD, upscale);
                                switch(mode)
                                {
                                case PoolMode.Max:
                                    accumulator = Math.Max(accumulator, value);
                                    break;
                                case PoolMode.Min:
                                    accumulator = Math.Min(accumulator, value);
                                    break;
                                case PoolMode.ArgMaxX:
                                case PoolMode.ArgMaxY:
                                    // Low 16 bits hold the maximum, the upper bits its kernel position (literal TRM).
                                    if(value > unchecked((short)accumulator))
                                    {
                                        accumulator = value + 65536L * (mode == PoolMode.ArgMaxX ? kX : kY);
                                    }
                                    break;
                                case PoolMode.Average:
                                case PoolMode.Sum:
                                    accumulator = unchecked(accumulator + value);
                                    break;
                                default:
                                    throw new UnreachableException();
                                }
                            }
                        }
                    }
                    // PoolMode.None keeps the read_accumulator() value.

                    // OPTIMIZATION: Wrap once after summing. Truncation commutes with addition, and the
                    // 64-bit sum stays below 2^49, so this equals accumulate() after every element.
                    if(mode == PoolMode.Sum || mode == PoolMode.Average || mode == PoolMode.ReduceSum)
                    {
                        accumulator = Accumulate(0, accumulator, accumulatorBits);
                    }

                    if(!WriteAccumulator(output, oY, oX, oD, accumulator, rescaleMode, activation, validCount: validCount))
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    // U85 NPU_SET_IFM/IFM2/OFM_PRECISION: activation_storage [15:14]
    // U55 only uses Tile2x2
    protected abstract TileStorage GetActivationStorage(FeatureMap map);

    protected abstract bool TryGetPoolMode(ushort parameter, out PoolMode mode);

    protected abstract RescaleMode GetRescaleMode(PoolMode mode, bool hasPadding);

    // NPU_OP_POOL modes. The U55 defines Max, Average and ReduceSum (U55 TRM Table 4-112),
    // the U85 keeps those values and adds the rest (U85 TRM Table 3-104).
    protected enum PoolMode
    {
        Max,
        Average,
        ReduceSum,
        Sum,
        None,
        Min,
        ArgMaxX,
        ArgMaxY,
    };
}
