//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using System;
using System.Collections.Generic;
using System.Linq;

using Antmicro.Migrant;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.ARM_Ethos;

public partial class ARM_EthosU55
{
    // Section for weight stream parsing

    protected override bool TryUpdateWeights(bool isDepthwise)
    {
        var length = commandRegisters.WeightLength;

        if(!TryGetBufferAddress(commandRegisters.WeightRegion, commandRegisters.WeightBase, out var address, "weight", commandRegisters.WeightLength))
        {
            return false;
        }

        var encodedBuffer = BusController.ReadBytes(address, (int)length);
        // OPTIMIZATION: Reuse decoded weights after checking bytes in memory and every register used by tensor layout.
        // Input/output dimensions do not affect weight stream format.
        var key = new WeightCacheKey(address, length, isDepthwise, commandRegisters.KernelHeightM1,
            commandRegisters.KernelWidthM1, commandRegisters.KernelStride,
            commandRegisters.IfmDepthM1, commandRegisters.IfmPrecision,
            commandRegisters.OfmDepthM1, commandRegisters.OfmBlkDepthM1);
        if(TryGetCachedWeights(key, encodedBuffer, out var cachedWeights))
        {
            weights = cachedWeights;
            return true;
        }
        if(!TryParseWeightStream(new BitStreamReader(encodedBuffer), out var weightStream))
        {
            this.ErrorLog("Weight stream decoding aborted");
            return false;
        }

        if(!TryGenerateWeightTensor(weightStream, isDepthwise, out weights))
        {
            this.ErrorLog("Weight stream to weight tensor conversion aborted");
            return false;
        }

        CacheWeights(key, encodedBuffer, weights);
        return true;
    }

    protected bool TryGenerateWeightTensor(List<int> weightStream, bool isDepthwise, out int[] weightTensor)
    {
        // Mainly adapted from Vela source code
        // https://github.com/nxp-imx/ethos-u-vela/blob/lf-6.18.20_2.0.0/ethosu/mlw_codec/mlw_encode.c#L969
        var isPartkernel = BitHelper.GetValue(commandRegisters.KernelStride, 2, 1) == 1;

        var dilatedKernelHeightM1 = commandRegisters.KernelHeightM1;
        var dilatedKernelWidthM1 = commandRegisters.KernelWidthM1;

        var kernelYDilationM1 = BitHelper.GetValue(commandRegisters.KernelStride, 4, 1);
        var kernelXDilationM1 = BitHelper.GetValue(commandRegisters.KernelStride, 3, 1);

        // Undilate the height and width
        var kernelHeight = (dilatedKernelHeightM1 + (1 << kernelYDilationM1))  >> kernelYDilationM1;
        var kernelWidth = (dilatedKernelWidthM1 + (1 << kernelXDilationM1))  >> kernelXDilationM1;

        var outputDepth = commandRegisters.OfmDepthM1 + 1;
        var inputDepth = commandRegisters.IfmDepthM1 + 1;
        var outputBlockDepth = commandRegisters.OfmBlkDepthM1 + 1;

        var decomposition = BitHelper.GetValue(commandRegisters.KernelStride,5,1) == 1 ? 4 : 8;

        var decompositionWidth = decomposition >> kernelXDilationM1;
        var decompositionHeight = decomposition >> kernelYDilationM1;

        // OPTIMIZATION: Keep input-channel weights adjacent in a flat array.
        var weightInputDepth = isDepthwise ? 1 : inputDepth;
        weightTensor = new int[checked(outputDepth * kernelHeight * kernelWidth * weightInputDepth)];

        var inputBitDepth = (int)BitHelper.GetValue(commandRegisters.IfmPrecision, 2, 2);
        if(inputBitDepth == 2)
        {
            this.ErrorLog("32 bit precision is unsupported for weight stream");
            return false;
        }

        inputBitDepth = inputBitDepth == 0 ? 8 : 16;

        var inputBlockDepth = (isPartkernel || inputBitDepth == 16) ? 16 : 32;

        const int inputMicroblockDepth = 8;
        var outputMicroblockDepth = (int)configs.OutputMicroblockDepth;

        var weightStreamIndex = 0;

        for(var outputBlockZ = 0; outputBlockZ < outputDepth; outputBlockZ += outputBlockDepth)
        {
            // Don't iterate input for depthwise scenario (the code inside the for loop will be executed once with inputBlockZ set to 0)
            for(var inputBlockZ = 0; inputBlockZ < (isDepthwise ? 1 : inputDepth); inputBlockZ += inputBlockDepth)
            {
                // Don't trust the docs, it's Y first, X second just like in Vela compiler code: https://github.com/nxp-imx/ethos-u-vela/blob/lf-6.18.20_2.0.0/ethosu/mlw_codec/mlw_encode.c#L1024
                for(var kernelY = 0; kernelY < kernelHeight; kernelY += decompositionHeight)
                {
                    var subKernelHeight = Math.Min(kernelHeight - kernelY, decompositionHeight);
                    for(var kernelX = 0; kernelX < kernelWidth; kernelX += decompositionWidth)
                    {
                        var subKernelWidth = Math.Min(kernelWidth - kernelX, decompositionWidth);
                        var subKernelSize = subKernelWidth * subKernelHeight;

                        if(isPartkernel)
                        {
                            if(inputBitDepth == 16)
                            {
                                subKernelSize = ((subKernelSize + 1) / 2) * 2;
                            }
                            else if(inputBitDepth == 8)
                            {
                                subKernelSize = ((subKernelSize + 3) / 4) * 4;
                            }
                        }
                        else if(isDepthwise)
                        {
                            subKernelSize = ((subKernelSize + 3) / 4) * 4;
                        }

                        var subInputDepth = Math.Min(16, inputDepth - inputBlockZ);
                        // Iterate with subInputZPartkernel only in partkernel scenario. Don't iterate in depthwise scenario.
                        for(var subInputZPartkernel = 0; subInputZPartkernel < (!isPartkernel || isDepthwise ? 1 : subInputDepth); subInputZPartkernel += inputMicroblockDepth)
                        {
                            var subOutputDepth = Math.Min(outputBlockDepth, outputDepth - outputBlockZ);
                            for(var subOutputZ = 0; subOutputZ < subOutputDepth; subOutputZ += outputMicroblockDepth)
                            {
                                for(var kernelI = 0; kernelI < subKernelSize; kernelI++)
                                {
                                    var subKernelX = kernelI % subKernelWidth;
                                    var subKernelY = kernelI / subKernelWidth;
                                    // Iterate with subInputZDepthfirst only in depthfirst scenario. Don't iterate in depthwise scenario.
                                    for(var subInputZDepthfirst = 0; subInputZDepthfirst < (isPartkernel || isDepthwise ? 1 : inputBlockDepth); subInputZDepthfirst += inputMicroblockDepth)
                                    {
                                        var subInputZ = isPartkernel ? subInputZPartkernel : subInputZDepthfirst;
                                        for(var outputZ = 0; outputZ < outputMicroblockDepth; outputZ++)
                                        {
                                            // Don't iterate input for depthwise scenario
                                            for(var inputZ = 0; inputZ < (isDepthwise ? 1 : inputMicroblockDepth); inputZ++)
                                            {
                                                var kx = kernelX + subKernelX;
                                                var ky = kernelY + subKernelY;
                                                var iz = inputBlockZ + subInputZ + inputZ;
                                                var oz = outputBlockZ + subOutputZ + outputZ;
                                                if(subKernelY >= subKernelHeight ||
                                                   iz >= inputDepth ||
                                                   oz >= outputDepth)
                                                {
                                                    var check = weightStream[weightStreamIndex++];
                                                    if(check != 0)
                                                    {
                                                        this.ErrorLog("Read different value than 0 from out of bounds weight stream coordinates.");
                                                        return false;
                                                    }
                                                }
                                                else
                                                {
                                                    weightTensor[((oz * kernelHeight + ky) * kernelWidth + kx) * weightInputDepth + iz] = weightStream[weightStreamIndex++];
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
        return true;
    }

    // Section for bias, scale and shift parsing
    protected override bool TryParseBiasScaleShiftStream(BitStreamReader encodedStream)
    {
        // Mainly adapted from Vela source code
        // https://github.com/nxp-imx/ethos-u-vela/blob/lf-6.18.20_2.0.0/ethosu/regor/architecture/ethosu55/ethos_u55_weight_encoder.cpp#L89
        var ocSize = commandRegisters.OfmDepthM1 + 1;

        biasStream = new long[ocSize];
        scaleStream = new long[ocSize];
        shiftStream = new int[ocSize];

        try
        {
            for(var i = 0; i < ocSize; i++)
            {
                biasStream[i] = (long)BitHelper.SignExtend(encodedStream.ReadAsUInt64(40), 40);
                scaleStream[i] = (long)encodedStream.ReadAsUInt32(32);
                shiftStream[i] = encodedStream.ReadAsByte(6);
                ValidateReserved(encodedStream.ReadAsUInt64(2));
            }
        }
        catch(ArgumentOutOfRangeException e)
        {
            this.ErrorLog("Run out of buffer while reading stream: {0}", e.Message);
            return false;
        }
        return true;
    }

    private bool TryGetCachedWeights(WeightCacheKey key, byte[] encodedBuffer, out int[] tensor)
    {
        weightCache ??= new List<WeightCacheEntry>();
        for(var i = 0; i < weightCache.Count; i++)
        {
            var entry = weightCache[i];
            if(entry.Key != key)
            {
                continue;
            }
            // Verify that memory contents have not changed.
            if(encodedBuffer.AsSpan().SequenceEqual(entry.Encoded))
            {
                tensor = entry.Tensor;
                // Put most recently used entries at the end.
                weightCache.RemoveAt(i);
                weightCache.Add(entry);
                return true;
            }

            // Discard stale entry.
            weightCacheBytes -= entry.Size;
            weightCache.RemoveAt(i);
            break;
        }
        tensor = null;
        return false;
    }

    private void CacheWeights(WeightCacheKey key, byte[] encodedBuffer, int[] tensor)
    {
        var entry = new WeightCacheEntry(key, encodedBuffer, tensor);
        if(entry.Size > WeightCacheByteLimit)
        {
            return;
        }
        // Evict least recently used entries until the new entry fits.
        while(weightCache.Count >= WeightCacheEntryLimit || weightCacheBytes + entry.Size > WeightCacheByteLimit)
        {
            weightCacheBytes -= weightCache[0].Size;
            weightCache.RemoveAt(0);
        }
        weightCache.Add(entry);
        weightCacheBytes += entry.Size;
    }

    private void ClearWeightCache()
    {
        weightCache = null;
        weightCacheBytes = 0;
    }

    private readonly record struct WeightCacheKey(
        ulong Address, uint Length, bool IsDepthwise,
        ushort KernelHeightM1, ushort KernelWidthM1, ushort KernelStride,
        ushort InputDepthM1, ushort InputPrecision,
        ushort OutputDepthM1, ushort OutputBlockDepthM1);

    [Transient]
    private List<WeightCacheEntry> weightCache;
    [Transient]
    private long weightCacheBytes;

    private const long WeightCacheByteLimit = 128 * 1024 * 1024;
    private const int WeightCacheEntryLimit = 64;

    private sealed class WeightCacheEntry
    {
        public WeightCacheEntry(WeightCacheKey key, byte[] encoded, int[] tensor)
        {
            Key = key;
            Encoded = encoded;
            Tensor = tensor;
        }

        public long Size => Encoded.LongLength + Tensor.LongLength * sizeof(int);

        public readonly WeightCacheKey Key;
        public readonly byte[] Encoded;
        public readonly int[] Tensor;
    }
}
