//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using System;
using System.Collections.Generic;

using Antmicro.Renode.Logging;
using Antmicro.Renode.Utilities;

#nullable enable

namespace Antmicro.Renode.Peripherals.ARM_Ethos;

public partial class ARM_EthosU85
{
    // Section for weight stream parsing

    protected override bool TryUpdateWeights(bool isDepthwise)
    {
        var region = commandRegisters.WeightRegion;
        var useFastWeightDecoder = BitHelper.GetValue(commandRegisters.WeightFormat, 0, 1) == 1;
        List<int>[] weightStreams;

        if(isDepthwise == true && useFastWeightDecoder == true)
        {
            this.ErrorLog("Using fast weight decoding for depthwise convolution is not supported");
            return false;
        }

        if(useFastWeightDecoder)
        {
            if(!TryGetBufferAddress(region, commandRegisters.WeightBase, out var address, "weight"))
            {
                return false;
            }

            var encodedBuffer = BusController.ReadBytes(address, (int)commandRegisters.WeightLength);

            if(!TryParseFastWeightStream(new BitStreamReader(encodedBuffer), out var combinedStream))
            {
                this.ErrorLog("Fast weight stream decoding aborted");
                return false;
            }

            if(!TrySplitFastWeightStream(combinedStream, out weightStreams))
            {
                this.ErrorLog("Fast weight stream combination aborted");
                return false;
            }
        }
        else
        {
            weightStreams = new List<int>[configs.NumWd];
            for(uint i = 0; i < configs.NumWd; i++)
            {
                var (weightBase, weightLength) = i switch
                {
                    0 => (commandRegisters.WeightBase, commandRegisters.WeightLength),
                    1 => (commandRegisters.Weight1Base, commandRegisters.Weight1Length),
                    2 => (commandRegisters.Weight2Base, commandRegisters.Weight2Length),
                    3 => (commandRegisters.Weight3Base, commandRegisters.Weight3Length),
                    _ => throw new ArgumentOutOfRangeException($"Unsupported number of weight streams in the configs {configs.NumWd}"),
                };

                if(!TryGetBufferAddress(region, weightBase, out var address, "weight"))
                {
                    return false;
                }

                var encodedBuffer = BusController.ReadBytes(address, (int)weightLength);

                if(!TryParseWeightStream(new BitStreamReader(encodedBuffer), out weightStreams[i]))
                {
                    this.ErrorLog("Weight stream decoding aborted");
                    return false;
                }
            }
        }

        if(!TryGenerateWeightTensor(weightStreams, isDepthwise, out weights))
        {
            this.ErrorLog("Weight stream to weight tensor conversion aborted");
            return false;
        }

        return true;
    }

    protected bool TryGenerateWeightTensor(List<int>[] weightStreams, bool isDepthwise, out int[] weightTensor)
    {
        // Mainly adapted from vela source code
        // https://github.com/nxp-imx/ethos-u-vela/blob/lf-6.18.20_2.0.0/ethosu/regor/architecture/ethosu85/ethos_u85_weight_encoder.cpp#L272

        uint dilatedKernelHeightM1 = commandRegisters.KernelHeightM1;
        uint dilatedKernelWidthM1 = commandRegisters.KernelWidthM1;

        int kernelYDilationM1 = BitHelper.GetValue(commandRegisters.KernelStride, 4, 1);
        int kernelXDilationM1 = BitHelper.GetValue(commandRegisters.KernelStride, 3, 1);

        (uint kernelStrideX, uint kernelStrideY) = ((uint, uint))GetKernelStrides();

        // Undilate the height and width
        uint kernelHeight = (dilatedKernelHeightM1 + (1u << kernelYDilationM1))  >> kernelYDilationM1;
        uint kernelWidth = (dilatedKernelWidthM1 + (1u << kernelXDilationM1))  >> kernelXDilationM1;

        uint outputDepth = commandRegisters.OfmDepthM1 + 1u;
        uint inputDepth = isDepthwise ? 1 : commandRegisters.IfmDepthM1 + 1u;
        uint outputBlockDepth = commandRegisters.OfmBlkDepthM1 + 1u;

        uint decomposition = BitHelper.GetValue(commandRegisters.KernelStride,5,1) == 1 ? 4u : 8u;

        uint decompositionWidth = decomposition >> kernelXDilationM1;
        uint decompositionHeight = decomposition >> kernelYDilationM1;

        // OPTIMIZATION: Keep input-channel weights adjacent in a flat array.
        weightTensor = new int[checked(outputDepth * kernelHeight * kernelWidth * inputDepth)];

        const uint interleaveDepth = 4;
        uint streamsCount = (uint)weightStreams.Length;

        if(!TryGetBlockDepths(isDepthwise,
                              out var input16Bit,
                              out var isSparse,
                              out var outputMicroblockDepth,
                              out var inputBlockDepth,
                              out var inputMicroblockDepth,
                              out var subKernelRound))
        {
            return false;
        }

        if(outputMicroblockDepth % (interleaveDepth * streamsCount) != 0)
        {
            // This situation shouldn't occur on existing NPUs and is probably Renode's implementation problem
            this.WarningLog("outputMicroblockDepth % (interleaveDepth * streamsCount) != 0, current implementation of tensor decoding won't be able to decode tensor from streams properly");
        }

        if(subKernelRound == 1)
        {
            kernelStrideX = 1;
            kernelStrideY = 1;
        }

        int inputLoopInc = -inputBlockDepth;

        uint mainWeightStreamIndex = 0;
        uint depthwisePaddingCount = input16Bit ? configs.Depthwise16BitPadding : configs.Depthwise8BitPadding;
        uint inputMicroblockStep = isDepthwise ? 1u : (isSparse ? 16u : 8u);

        var inputBlockZStart = 0;

        for(var outputBlockZ = 0; outputBlockZ < outputDepth; outputBlockZ += (int)outputBlockDepth)
        {
            inputLoopInc = -inputLoopInc;
            var subOutputDepthOuter = Math.Min(outputBlockDepth, outputDepth - outputBlockZ);

            // Should execute once in depthwise scenario
            for(int inputBlockZ = inputBlockZStart; inputBlockZ < inputDepth && inputBlockZ >= 0; inputBlockZ += inputLoopInc)
            {
                inputBlockZStart = inputBlockZ;
                var subInputDepth = Math.Min(inputBlockDepth, inputDepth - inputBlockZ);
                for(uint kernelX = 0; kernelX < kernelWidth; kernelX += decompositionWidth)
                {
                    var subKernelWidth = Math.Min(kernelWidth - kernelX, decompositionWidth);
                    for(uint kernelY = 0; kernelY < kernelHeight; kernelY += decompositionHeight)
                    {
                        uint subKernelHeight = Math.Min(kernelHeight - kernelY, decompositionHeight);
                        // Should execute once in depthwise scenario
                        for(uint subInputZOuter = 0; subInputZOuter < subInputDepth; subInputZOuter += inputMicroblockDepth)
                        {
                            for(uint subOutputZOuter = 0; subOutputZOuter < subOutputDepthOuter; subOutputZOuter += outputMicroblockDepth)
                            {
                                uint subKernelSize = subKernelHeight * subKernelWidth;
                                subKernelSize = ((subKernelSize + subKernelRound - 1) / subKernelRound) * subKernelRound;
                                for(uint strideY = 0; strideY < kernelStrideY; strideY++)
                                {
                                    uint stridedKernelHeight = (subKernelHeight + kernelStrideY - 1 - strideY) / kernelStrideY;
                                    for(uint strideX = 0; strideX < kernelStrideX; strideX++)
                                    {
                                        uint stridedKernelWidth = (subKernelWidth + kernelStrideX - 1 - strideX) / kernelStrideX;

                                        for(uint subKernelY = 0; subKernelY < stridedKernelHeight; subKernelY++)
                                        {
                                            uint y = subKernelY;
                                            for(uint subKernelX = 0; subKernelX < stridedKernelWidth; subKernelX++)
                                            {
                                                var x = subKernelY % 2 == 0 ? subKernelX : stridedKernelWidth - 1 - subKernelX;
                                                subKernelSize--;
                                                // Should execute once in depthwise scenario
                                                for(uint subInputZInner = 0; subInputZInner < inputMicroblockDepth; subInputZInner += inputMicroblockStep)
                                                {
                                                    int localWeightStreamIndex = 0;
                                                    for(uint weightStreamNumber = 0; weightStreamNumber < streamsCount; weightStreamNumber++)
                                                    {
                                                        localWeightStreamIndex = (int)mainWeightStreamIndex;
                                                        for(uint outputZ = weightStreamNumber * interleaveDepth; outputZ < outputMicroblockDepth; outputZ += interleaveDepth * streamsCount)
                                                        {
                                                            for(uint subOutputZInner = 0; subOutputZInner < interleaveDepth; subOutputZInner++)
                                                            {
                                                                // Don't iterate input for depthwise scenario
                                                                for(uint inputZ = 0; inputZ < inputMicroblockStep; inputZ++)
                                                                {
                                                                    var kx = kernelX + strideX + x * kernelStrideX;
                                                                    var ky = kernelY + strideY + y * kernelStrideY;

                                                                    var iz = inputBlockZ + subInputZOuter + subInputZInner + inputZ;
                                                                    var oz = outputBlockZ + subOutputZOuter + subOutputZInner + outputZ;

                                                                    // TODO: Inspect what _transform does in vela
                                                                    // Possibly write reverse C axis tests
                                                                    var weight = weightStreams[weightStreamNumber][localWeightStreamIndex++];
                                                                    if(
                                                                       iz >= inputDepth ||
                                                                       oz >= outputDepth)
                                                                    {
                                                                        if(weight != 0)
                                                                        {
                                                                            this.ErrorLog("Read different value than 0 from out of bounds weight stream coordinates.");
                                                                            return false;
                                                                        }
                                                                    }
                                                                    else
                                                                    {
                                                                        weightTensor[((oz * kernelHeight + ky) * kernelWidth + kx) * inputDepth + iz] = weight;
                                                                    }
                                                                }
                                                            }
                                                        }
                                                    }
                                                    mainWeightStreamIndex = (uint)localWeightStreamIndex;
                                                }
                                                if(isDepthwise && subKernelSize % subKernelRound == 0)
                                                {
                                                    var padding = depthwisePaddingCount * outputMicroblockDepth / streamsCount;
                                                    // Padding should contain 0s
                                                    mainWeightStreamIndex += padding;
                                                }
                                            }
                                        }
                                    }
                                }
                                if(subKernelSize > 0)
                                {
                                    var padding = subKernelSize + (isDepthwise ? depthwisePaddingCount : 0u);
                                    padding = padding * inputMicroblockDepth * outputMicroblockDepth / streamsCount;
                                    // Padding should contain 0s
                                    mainWeightStreamIndex += padding;
                                }
                            }
                        }
                    }
                }
            }
        }
        return true;
    }

    protected bool TryParseFastWeightStream(BitStreamReader encodedStream, out List<int> weightStream)
    {
        weightStream = new List<int>();
        try
        {
            var useRawMode = encodedStream.ReadAsBool();
            var isSmallLut = encodedStream.ReadAsBool();
            encodedStream.Offset += 102; // Zero reserved
            var zeroPoint = (sbyte)encodedStream.ReadAsByte(8);

            var lut = new int[16];
            for(var i = 0; i < 16; i++)
            {
                var sign = encodedStream.ReadAsBool();
                int value = encodedStream.ReadAsByte(8);
                lut[i] = sign ? -value : value;
            }

            while(!encodedStream.AtEnd)
            {
                if(useRawMode)
                {
                    for(var i = 0; i < 32; i++)
                    {
                        int value = (sbyte)encodedStream.ReadAsByte(8);
                        value -= zeroPoint;
                        weightStream.Add(value);
                    }
                }
                else
                {
                    uint weightCount = isSmallLut ? 128u : 64u;
                    uint weightSize = 256 / weightCount;
                    for(var i = 0; i < weightCount; i++)
                    {
                        var index = encodedStream.ReadAsByte(weightSize);
                        weightStream.Add(lut[index]);
                    }
                }
            }
        }
        catch(ArgumentOutOfRangeException e)
        {
            this.ErrorLog("Run out of buffer while reading stream: {0}", e.Message);
            return false;
        }
        return true;
    }

    protected bool TrySplitFastWeightStream(List<int> combinedStream, out List<int>[] weightStreams)
    {
        var weightStreamCount = configs.NumWd;

        weightStreams = new List<int>[weightStreamCount];

        if(!TryGetBlockDepths(false, out _, out _, out var outputMicroblockDepth, out _, out var inputBlockSize, out var kernelBlockSize))
        {
            return false;
        }

        var blockSize = kernelBlockSize * outputMicroblockDepth * inputBlockSize / weightStreamCount;

        for(var i = 0; i < weightStreamCount; i++)
        {
            weightStreams[i] = new List<int>();
        }

        var position = 0;
        for(var i = 0; position < combinedStream.Count; i += (int)blockSize)
        {
            for(var ws = 0; ws < weightStreamCount; ws++)
            {
                for(var j = 0; j < blockSize; j++)
                {
                    weightStreams[ws].Add(combinedStream[position++]);
                }
            }
        }

        return true;
    }

    protected bool TryGetBlockDepths(bool isDepthwise, out bool input16Bit, out bool isSparse, out uint outputMicroblockDepth, out int inputBlockDepth, out uint inputMicroblockDepth, out uint subKernelBlockSize)
    {
        input16Bit = BitHelper.GetValue(commandRegisters.IfmPrecision, 2, 2) == (int)IfmActivationPrecision.b16;
        isSparse = BitHelper.GetValue(commandRegisters.WeightFormat, 4, 1) > 0;

        outputMicroblockDepth = GetMicroblockDepth();
        if(outputMicroblockDepth == 0)
        {
            subKernelBlockSize = 0;
            inputBlockDepth = 0;
            inputMicroblockDepth = 0;
            return false;
        }

        if(isDepthwise)
        {
            subKernelBlockSize = 10;
            inputBlockDepth = 1;
            inputMicroblockDepth = 1;
            return true;
        }

        ushort microblock = BitHelper.GetValue(commandRegisters.AccFormat, 8, 3);
        bool only16Bit = (outputMicroblockDepth == 16 && (microblock <= 1));
        var isPartkernel = BitHelper.GetValue(commandRegisters.KernelStride, 2, 1) == 1;

        if(isPartkernel)
        {
            inputBlockDepth = 16;
        }
        else if(!isSparse && only16Bit)
        {
            inputBlockDepth = 32;
        }
        else if(!isSparse || input16Bit)
        {
            inputBlockDepth = 64;
        }
        else
        {
            inputBlockDepth = 128;
        }

        inputMicroblockDepth = (isPartkernel && input16Bit && !isSparse ? 8u : (uint)inputBlockDepth);
        subKernelBlockSize = isPartkernel ? (!input16Bit && !isSparse ? 5u : 10u) : 1u;

        return true;
    }

    // Section for bias, scale and shift parsing
    protected override bool TryParseBiasScaleShiftStream(BitStreamReader encodedStream)
    {
        int channelSize = commandRegisters.OfmDepthM1 + 1;
        var activationReverse = BitHelper.GetValue(commandRegisters.OfmPrecision, 9, 2);
        int channelsInSet = (int)(((GetMicroblockDepth() + 15) / 16) * 16);
        channelSize = ((channelSize + channelsInSet - 1) / channelsInSet) * channelsInSet;

        biasStream = new long[channelSize];
        scaleStream = new long[channelSize];
        shiftStream = new int[channelSize];

        if(!TryGetAccumulatorBits(out var accumulatorBits))
        {
            return false;
        }

        try
        {
            if(activationReverse == (int)ActivationReverse.C)
            {
                for(int channel = channelSize - channelsInSet; channel >= 0; channel -= channelsInSet)
                {
                    for(var i = 0u; i < channelsInSet; i++)
                    {
                        ParseBiasScaleShiftChannel(encodedStream, (uint)accumulatorBits, (int)(channel + i));
                    }
                }
            }
            else
            {
                for(int channel = 0; channel < channelSize; channel++)
                {
                    ParseBiasScaleShiftChannel(encodedStream, (uint)accumulatorBits, channel);
                }
            }
        }
        catch(ArgumentOutOfRangeException e)
        {
            this.ErrorLog("Run out of buffer while reading stream: {0}", e.Message);
            return false;
        }

        return true;
    }

    protected void ParseBiasScaleShiftChannel(BitStreamReader encodedStream, uint accumulatorBits, int channel)
    {
        biasStream[channel] = (long)BitHelper.SignExtend(encodedStream.ReadAsUInt64(accumulatorBits), (int)accumulatorBits);
        scaleStream[channel] = encodedStream.ReadAsUInt32(63 - accumulatorBits);
        ValidateReserved(encodedStream.ReadAsByte(1));
        shiftStream[channel] = encodedStream.ReadAsByte(6);
        ValidateReserved(encodedStream.ReadAsUInt32(10));
    }
}
