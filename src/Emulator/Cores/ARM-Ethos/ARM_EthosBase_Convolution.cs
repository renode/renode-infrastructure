//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using System;
using System.Diagnostics.CodeAnalysis;

using Antmicro.Renode.Logging;
using Antmicro.Renode.Utilities;

#nullable enable

namespace Antmicro.Renode.Peripherals.ARM_Ethos;

public partial class ARM_EthosBase
{
    protected bool ExecuteConv(bool isDepthwise, [NotNullWhen(true)] out FeatureMapTiles? output, bool weightsIfm2 = false)
    {
        output = null;
        if(isDepthwise == true && weightsIfm2 == true)
        {
            throw new ArgumentException("Depthwise convolution can't use IFM2 weights");
        }

        var kernelHeight = CommonRegisters.KernelHeightM1 + 1;
        var kernelWidth = CommonRegisters.KernelWidthM1 + 1;

        var outputHeight = CommonRegisters.OfmHeightM1 + 1;
        var outputWidth = CommonRegisters.OfmWidthM1 + 1;
        var outputDepth = CommonRegisters.OfmDepthM1 + 1;

        var (kernelStrideX, kernelStrideY) = GetKernelStrides();

        var kernelYDilation = BitHelper.GetValue(CommonRegisters.KernelStride, 4, 1) + 1;
        var kernelXDilation = BitHelper.GetValue(CommonRegisters.KernelStride, 3, 1) + 1;

        // Vela is able to compile much larger padding than 127/128 (top/left padding is within 0-127 and bottom/right padding is within 0-128),
        // while U55 documentation specifies padding to be below 31/32.
        // Testing on hardware showed that U55 is able to process padding above 31/32 and it seems it can process them to around 127/255.
        // Actual value still needs to be tested.
        var (padY, padX, padBottom, padRight) = GetIfmPadding();

        var padHeight = padY + padBottom;
        var padWidth = padX + padRight;

        var inputHeight = CommonRegisters.OfmHeightM1 * kernelStrideY + kernelHeight - padHeight;
        var inputWidth = CommonRegisters.OfmWidthM1 * kernelStrideX + kernelWidth - padWidth;
        var inputDepth = isDepthwise ? outputDepth : CommonRegisters.IfmDepthM1 + 1;

        var (ifmSigned, ifmByteLength) = DecodeActivationType(CommonRegisters.IfmPrecision, isOfm: false);
        var (ofmSigned, ofmByteLength) = DecodeActivationType(CommonRegisters.OfmPrecision, isOfm: true);
        if(ifmByteLength == 0 || ofmByteLength == 0 ||
           (!ifmSigned && ifmByteLength != 1) ||
           (!ofmSigned && ofmByteLength != 1) ||
           ifmByteLength == 4
        )
        {
            this.ErrorLog("Invalid precision: IFM=0x{0:X4}, OFM=0x{1:X4}",
                CommonRegisters.IfmPrecision, CommonRegisters.OfmPrecision);
            return false;
        }

        if(!(
            // U55 only allows for kernel height to be above 64, but we take U85 constraint that allows either of the dimensions (but not both) to be above 64
            CheckConvolution(kernelHeight <= 64 || kernelWidth <= 64, "Both kernel height and width higher than 64") &&
            CheckConvolution(kernelHeight * kernelWidth <= 64 * 64, "Dilated kernel surface higher than 64*64") &&
            CheckConvolution(inputHeight >= 1, "Input height lower than 1") &&
            CheckConvolution(inputWidth >= 1, "Input width lower than 1")
        ))
        {
            return false;
        }

        if(weightsIfm2)
        {
            if(!(

                CheckConvolution(kernelWidth == 1 && kernelHeight == 1, "IFM2 weights requirement: kernel size must to be equal 1") &&
                CheckConvolution(outputHeight == 1, "IFM2 weights requirement: Output height needs to be equal 1") &&
                CheckConvolution(padX == 0 && padY == 0, "IFM2 weights requirement: Padding needs to be equal 0") &&
                CheckConvolution(kernelXDilation == 1 && kernelYDilation == 1, "IFM2 weights requirement: Kernel dilation must be equal 1") &&
                CheckConvolution(kernelStrideX == 1 && kernelStrideY == 1, "IFM2 weights requirement: Kernel stride must be equal 1")
            ))
            {
                return false;
            }
        }

        if(!ValidateConvolutionOperationRegisters(weightsIfm2))
        {
            return false;
        }

        if(!TryGetAccumulatorInputType(out var accumulatorInput))
        {
            return false;
        }

        var useIfm2 = weightsIfm2 || accumulatorInput == AccumulatorInput.Ifm2;
        if(!AddOperationToChain(useIfm: true, useIfm2, append: false))
        {
            return false;
        }

        if(!TryPrepareActivation(out var activation))
        {
            this.ErrorLog("Activation {0} is invalid", CommonRegisters.Activation);
            return false;
        }

        if(!TryGetIfmUpscale(out var upscale))
        {
            return false;
        }
        if(upscale != IfmUpscaleMode.None && (kernelStrideX > 1 || kernelStrideY > 1))
        {
            return false;
        }

        var upscaleFactor = upscale == IfmUpscaleMode.None ? 1 : 2;

        if(!TryReadFeatureMap(FeatureMap.Ifm, inputWidth / upscaleFactor, inputHeight / upscaleFactor, inputDepth, out var input) ||
           !TryReadFeatureMap(FeatureMap.Ofm, outputWidth, outputHeight, outputDepth, out output))
        {
            return false;
        }

        FeatureMapTiles? input2 = null;
        if(weightsIfm2)
        {
            if(!TryReadFeatureMap(FeatureMap.Ifm2, 0, inputDepth, outputDepth, out input2))
            {
                return false;
            }
        }
        else
        {
            if(!TryUpdateWeights(isDepthwise))
            {
                return false;
            }
        }

        if(!TryGetAccumulatorBits(out var accumulatorBits))
        {
            return false;
        }

        if(((CommonRegisters.OfmPrecision >> 8) & 1) == 0)
        {
            if(!TryUpdateBiasScaleShiftStream())
            {
                return false;
            }
        }

        this.Log(LogLevel.Noisy,
            "Conv2D configuration: kernel={0}x{1}, stride={2}x{3}, dilation={4}x{5}, output={6}x{7}x{8}",
            kernelWidth, kernelHeight,
            kernelStrideX, kernelStrideY,
            kernelXDilation, kernelYDilation,
            outputWidth, outputHeight, outputDepth);

        var kernelRows = (kernelHeight + kernelYDilation - 1) / kernelYDilation;
        var kernelColumns = (kernelWidth + kernelXDilation - 1) / kernelXDilation;
        var weightInputDepth = isDepthwise ? 1 : inputDepth;
        var weightsPerRow = kernelColumns * weightInputDepth;
        var weightsPerOutputChannel = kernelRows * weightsPerRow;

        // OPTIMIZATION: Decode reused inputs once for non-upscaled convolution.
        long[]? inputValues = null;
        if(upscale == IfmUpscaleMode.None && !weightsIfm2)
        {
            var inputChannelsPerKernelPosition = isDepthwise ? 1 : inputDepth;
            var outputElements = (double)outputHeight * outputWidth * outputDepth;
            var estimatedReads = outputElements * kernelRows * kernelColumns * inputChannelsPerKernelPosition;
            inputValues = DecodeInputForReuseIfBeneficial(input, estimatedReads);
        }

        Span<int> channelWeights = default;

        for(var oY = 0; oY < outputHeight; oY++)
        {
            for(var oX = 0; oX < outputWidth; oX++)
            {
                for(var oC = 0; oC < outputDepth; oC++)
                {
                    if(!weightsIfm2)
                    {
                        channelWeights = weights.AsSpan(oC * weightsPerOutputChannel, weightsPerOutputChannel);
                    }

                    long accumulator = 0; // U85 TODO: Implement different ways of initializing accumulator
                    for(var kY = 0; kY * kernelYDilation < kernelHeight; kY++)
                    {
                        for(var kX = 0; kX * kernelXDilation < kernelWidth; kX++)
                        {
                            var iY = -padY + oY * kernelStrideY + kY * kernelYDilation;
                            var iX = -padX + oX * kernelStrideX + kX * kernelXDilation;

                            if(iY < 0 || iY >= inputHeight || iX < 0 || iX >= inputWidth)
                            {
                                continue;
                            }
                            var inputBase = inputValues != null ? (iY * inputWidth + iX) * inputDepth : 0;
                            var weightOffset = kY * weightsPerRow + kX * weightInputDepth;

                            if(isDepthwise)
                            {
                                var inputValueV = inputValues != null ? inputValues[inputBase + oC] : GetUpscaledIfmValue(input, iY, iX, oC, upscale);
                                var inputValueW = channelWeights[weightOffset];
                                accumulator = unchecked(accumulator + inputValueV * inputValueW);
                            }
                            else
                            {
                                if(input2 != null)
                                {
                                    for(var iC = 0; iC < inputDepth; iC++)
                                    {
                                        var inputValue = GetUpscaledIfmValue(input, iY, iX, iC, upscale);
                                        var inputValue2 = GetFeatureMapValue(input2, 0, iC, oC);
                                        accumulator = unchecked(accumulator + inputValue * inputValue2);
                                    }
                                }
                                else
                                {
                                    // OPTIMIZATION: Use equal-length spans for linear channel access.
                                    var weightBlock = channelWeights.Slice(weightOffset, inputDepth);
                                    if(inputValues != null)
                                    {
                                        var inputBlock = inputValues.AsSpan(inputBase, inputDepth);

                                        // OPTIMIZATION: 4 independent sums reduce loop overhead and the dependency chain.
                                        long sum0 = 0, sum1 = 0, sum2 = 0, sum3 = 0;
                                        var iC = 0;
                                        for(; iC <= inputBlock.Length - 4; iC += 4)
                                        {
                                            sum0 = unchecked(sum0 + inputBlock[iC] * weightBlock[iC]);
                                            sum1 = unchecked(sum1 + inputBlock[iC + 1] * weightBlock[iC + 1]);
                                            sum2 = unchecked(sum2 + inputBlock[iC + 2] * weightBlock[iC + 2]);
                                            sum3 = unchecked(sum3 + inputBlock[iC + 3] * weightBlock[iC + 3]);
                                        }
                                        accumulator = unchecked(accumulator + sum0 + sum1 + sum2 + sum3);

                                        // Accumulate remaining values.
                                        for(; iC < inputBlock.Length; iC++)
                                        {
                                            accumulator = unchecked(accumulator + inputBlock[iC] * weightBlock[iC]);
                                        }
                                    }
                                    else
                                    {
                                        for(var iC = 0; iC < weightBlock.Length; iC++)
                                        {
                                            var inputValue = GetUpscaledIfmValue(input, iY, iX, iC, upscale);
                                            accumulator = unchecked(accumulator + inputValue * weightBlock[iC]);
                                        }
                                    }
                                }
                            }
                        }
                    }

                    // OPTIMIZATION: Wrap once after summing instead of after every multiply-add.
                    // This preserves the same low 32/40 bits, even if the long sum overflows.
                    // Wrap before bias and scaling, which need the signed result.
                    accumulator = Accumulate(0, accumulator, accumulatorBits);

                    if(!WriteAccumulator(output, oY, oX, oC, accumulator, RescaleMode.Normal, activation))
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    protected bool CheckConvolution(bool result, string errorMessage)
    {
        if(!result)
        {
            this.ErrorLog("Parameters set for CONV operation are invalid: {0}", errorMessage);
        }
        return result;
    }

    protected virtual bool ValidateConvolutionOperationRegisters(bool weightsIfm2)
    {
        return true;
    }
}
