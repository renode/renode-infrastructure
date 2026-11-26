//
// Copyright (c) 2010-2026 Antmicro
//
// Renode-specific code is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// Portions derived from the Arm Ethos-U Vela:
// Copyright 2021-2026 Arm Limited and/or its affiliates <open-source-office@arm.com>
//
// Those portions are licensed under the Apache License, Version 2.0 (the "License").
// You may not use those portions except in compliance with the License.
// A copy of the License is available in 'ethos_u_vela-license' and at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.
//

using System;
using System.Diagnostics;

using Antmicro.Renode.Logging;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;

using Shape = (int Height, int Width, int Depth);

namespace Antmicro.Renode.Peripherals.ARM_Ethos;

#nullable enable

public partial class ARM_EthosU55
{
    private static int DivideRoundingUp(int value, int divisor)
    {
        return (value + divisor - 1) / divisor;
    }

    private TimeInterval EstimateElementwiseDuration()
    {
        var (ofmWidth, ofmHeight, ofmDepth) = GetOfmStripeDimensions();
        // Use the advanced Add/Sub rate as the estimate for elementwise operations.
        // https://gitlab.arm.com/artificial-intelligence/ethos-u/ethos-u-vela/-/blob/0f8edf7d00bf471845c4b44a16f8d2bac53c2dff/ethosu/regor/architecture/ethosu55/ethos_u55_performance.cpp#L532
        // TODO: Implement other performance indices depending on precision and mode
        var aoCyclesPerElem = GetAcceleratorConfig().PerfInfo.OutputCycles[(int)OutputPerfIndex.AdvancedAddSub];
        var cycles = Math.Ceiling((double)ofmWidth * ofmHeight * ofmDepth * aoCyclesPerElem);
        return DurationFromCycles("ELEMENTWISE", cycles);
    }

    private TimeInterval EstimatePoolDuration(PoolMode mode)
    {
        var macOp = mode switch
        {
            PoolMode.Max => MacOp.MaxPool,
            PoolMode.ReduceSum => MacOp.ReduceSum,
            _ => MacOp.AveragePool,
        };
        return DurationFromCycles("POOL", EstimateMacOpCycles(macOp));
    }

    private TimeInterval EstimateConvDuration(bool isDepthwise)
    {
        var macOp = isDepthwise ? MacOp.Depthwise : MacOp.Convolution;
        return DurationFromCycles(isDepthwise ? "DEPTHWISE" : "CONV", EstimateMacOpCycles(macOp));
    }

    private TimeInterval EstimateDmaDuration(ulong length)
    {
        return DurationFromCycles("DMA", Math.Ceiling(length / ReferenceSramBandwidthBytesPerCycle));
    }

    private TimeInterval DurationFromCycles(string operation, double cycles)
    {
        var ticks = Math.Ceiling(cycles * TimeInterval.TicksPerSecond / (clockMhz * 1_000_000.0));
        var duration = TimeInterval.FromTicks((ulong)Math.Max(1, ticks));
        this.DebugLog("Estimated {0} duration: {1:F3} us ({2:F0} cycles at {3} MHz)", operation, duration.TotalMicroseconds, cycles, clockMhz);
        return duration;
    }

    // Adaptation of Vela Regor's EstimateMacOpCycles.
    // https://gitlab.arm.com/artificial-intelligence/ethos-u/ethos-u-vela/-/blob/0f8edf7d00bf471845c4b44a16f8d2bac53c2dff/ethosu/regor/architecture/ethosu55/ethos_u55_performance.cpp#L279-325
    private double EstimateMacOpCycles(MacOp macOp)
    {
        var (ofmWidth, ofmHeight, ofmDepth) = GetOfmStripeDimensions();
        var (_, ifmElementBytes) = DecodeActivationType(commandRegisters.IfmPrecision, isOfm: false);
        var (_, ofmElementBytes) = DecodeActivationType(commandRegisters.OfmPrecision, isOfm: true);
        var kernelDilationX = BitHelper.GetValue(commandRegisters.KernelStride, 3, 1) + 1;
        var kernelDilationY = BitHelper.GetValue(commandRegisters.KernelStride, 4, 1) + 1;
        var kernelWidth = commandRegisters.KernelWidthM1 / kernelDilationX + 1;
        var kernelHeight = commandRegisters.KernelHeightM1 / kernelDilationY + 1;
        var isPooling = macOp is MacOp.MaxPool or MacOp.AveragePool;
        var isDepthwise = macOp == MacOp.Depthwise;
        var isConvolutionMxN = macOp == MacOp.Convolution;
        var isPartKernel = isConvolutionMxN && BitHelper.GetValue(commandRegisters.KernelStride, 2, 1) != 0;
        var use40BitAcc = commandRegisters.AccFormat == 1;

        var config = GetAcceleratorConfig();
        var configOfmBlockDepth = commandRegisters.OfmBlkDepthM1 + 1;
        // Calculate number of fractional OFM blocks (clipped to OFM shape) and aligned to microblocks.
        var ofmBlockWidth = Math.Min(ofmWidth, commandRegisters.OfmBlkWidthM1 + 1);
        var ofmBlockHeight = Math.Min(ofmHeight, commandRegisters.OfmBlkHeightM1 + 1);
        var ofmBlockDepth = Math.Min(ofmDepth, commandRegisters.OfmBlkDepthM1 + 1);
        // Regor's GetOfmMicroBlock optimization for single-row convolutions.
        // https://gitlab.arm.com/artificial-intelligence/ethos-u/ethos-u-vela/-/blob/0f8edf7d00bf471845c4b44a16f8d2bac53c2dff/ethosu/regor/architecture/ethosu55/ethos_u55_performance.cpp#L144-155
        var (ofmUBlockHeight, ofmUBlockWidth, ofmUBlockDepth) = config.OfmUBlock;
        if(ofmUBlockHeight == 2 && isConvolutionMxN && ofmHeight == 1 && ofmWidth % 2 == 0 && kernelHeight == 1)
        {
            ofmUBlockWidth = 4;
            ofmUBlockHeight = 1;
        }

        var numUBlocks = (
            Height: DivideRoundingUp(ofmBlockHeight, ofmUBlockHeight),
            Width: DivideRoundingUp(ofmBlockWidth, ofmUBlockWidth),
            Depth: DivideRoundingUp(ofmBlockDepth, ofmUBlockDepth)
        );
        var uBlocksInOfmBlock = (double)numUBlocks.Width * numUBlocks.Height * numUBlocks.Depth;
        var numOfmBlks = (double)DivideRoundingUp(ofmWidth, ofmUBlockWidth)
            * DivideRoundingUp(ofmHeight, ofmUBlockHeight)
            * DivideRoundingUp(ofmDepth, ofmUBlockDepth) / uBlocksInOfmBlock;

        // Estimate AO cycles.
        var outputPerfIndex = use40BitAcc ? OutputPerfIndex.MulOrAcc40 : OutputPerfIndex.Default;
        if(macOp == MacOp.MaxPool)
        {
            outputPerfIndex = OutputPerfIndex.MaxPool;
        }
        var aoCyclesPerElem = config.PerfInfo.OutputCycles[(int)outputPerfIndex];
        if(commandRegisters.Activation != 0)
        {
            aoCyclesPerElem = Math.Max(aoCyclesPerElem, 1);
        }
        var ofmBlockElements = (double)ofmBlockWidth * ofmBlockHeight * ofmBlockDepth;
        var aoComputeCyclesPerBlock = Math.Ceiling(ofmBlockElements * aoCyclesPerElem);

        // Estimate scale and bias read cycles if present.
        var biasCyclesPerBlock = 0.0;
        if(isConvolutionMxN || isDepthwise)
        {
            biasCyclesPerBlock = 10.0 * ofmBlockDepth * ReferenceSramAccessLatency / 256;
        }
        var aoCyclesPerBlock = Math.Max(aoComputeCyclesPerBlock, biasCyclesPerBlock);

        var ifmDepth = commandRegisters.IfmDepthM1 + 1;
        // TRM Table 4-140 defines IFM_MEMBLK_DEPTH.
        var configIfmBlockDepth = macOp switch
        {
            // For depth-wise convolution, max or average pooling IFM_MEMBLK_DEPTH = OFM_BLK_DEPTH.
            MacOp.MaxPool or MacOp.AveragePool or MacOp.Depthwise => configOfmBlockDepth,
            // reduce_sum with 32-bit activation
            MacOp.ReduceSum when ifmElementBytes == 4 => Math.Min(ifmDepth, 8).AlignUpToMultipleOf(2),
            // 16-bit activation
            _ when ifmElementBytes == 2 => Math.Min(ifmDepth, 16).AlignUpToMultipleOf(4),
            // For 8-bit convolution, part-kernel limits the block to 16 channels.
            _ => Math.Min(ifmDepth, isPartKernel ? 16 : 32).AlignUpToMultipleOf(8),
        };
        // https://gitlab.arm.com/artificial-intelligence/ethos-u/ethos-u-vela/-/blob/0f8edf7d00bf471845c4b44a16f8d2bac53c2dff/ethosu/regor/architecture/ethosu55/ethos_u55_performance.cpp#L165
        var ifmBlockDepth = Math.Min(ifmDepth, configIfmBlockDepth);

        // Estimate MAC cycles.
        var macCyclesPerBlock = EstimateMacCyclesPerBlock(macOp, kernelWidth, kernelHeight, numUBlocks,
            ofmUBlockDepth, ifmElementBytes, use40BitAcc, isPartKernel, ifmDepth, ifmBlockDepth);

        // Estimate the command issuing limit cycles.
        var minMemCycles = EstimateMinimumMemoryCycles(ofmBlockWidth, ofmBlockHeight, ifmBlockDepth,
            ifmElementBytes, ofmBlockElements * ofmElementBytes);
        var cmdIssueLimitCycles = (minMemCycles + macCyclesPerBlock + aoCyclesPerBlock) / 4;

        // Estimate full Op cycles.
        var balancedMacCyclesPerBlock = Math.Max(macCyclesPerBlock, cmdIssueLimitCycles);
        var balancedAoCyclesPerBlock = Math.Max(aoCyclesPerBlock, cmdIssueLimitCycles);

        double totalCycles;
        if(balancedMacCyclesPerBlock > balancedAoCyclesPerBlock)
        {
            totalCycles = balancedMacCyclesPerBlock * numOfmBlks + balancedAoCyclesPerBlock;
        }
        else
        {
            totalCycles = balancedAoCyclesPerBlock * numOfmBlks + balancedMacCyclesPerBlock;
        }
        return Math.Ceiling(totalCycles);
    }

    // Approximation of Vela Regor's EstimateMinimumMemoryCycles using the High End Embedded SRAM reference.
    // https://gitlab.arm.com/artificial-intelligence/ethos-u/ethos-u-vela/-/blob/0f8edf7d00bf471845c4b44a16f8d2bac53c2dff/ethosu/regor/architecture/ethosu55/ethos_u55_performance.cpp#L467-496
    // https://gitlab.arm.com/artificial-intelligence/ethos-u/ethos-u-vela/-/blob/0f8edf7d00bf471845c4b44a16f8d2bac53c2dff/ethosu/config_files/Arm/vela.ini#L41-51
    private double EstimateMinimumMemoryCycles(int ofmBlockWidth, int ofmBlockHeight, int ifmBlockDepth,
        int ifmElementBytes, double ofmBytes)
    {
        var (strideX, strideY) = GetKernelStrides();
        var ifmBlockWidth = Math.Min(commandRegisters.IfmWidth0M1 + 1, (ofmBlockWidth - 1) * strideX + commandRegisters.KernelWidthM1 + 1);
        var ifmBlockHeight = Math.Min(commandRegisters.IfmHeight0M1 + 1, (ofmBlockHeight - 1) * strideY + commandRegisters.KernelHeightM1 + 1);
        var ifmBytes = (double)ifmBlockWidth * ifmBlockHeight * ifmBlockDepth * ifmElementBytes;
        // TODO: Implement EstimateMemoryTransfer burst estimation
        double cyclesIfm = ReferenceSramAccessLatency;
        cyclesIfm += ifmBytes / ReferenceSramBandwidthBytesPerCycle;
        double cyclesOfm = ReferenceSramAccessLatency;
        cyclesOfm += ofmBytes / ReferenceSramBandwidthBytesPerCycle;
        return cyclesIfm + cyclesOfm;
    }

    // Adaptation of Vela Regor's EstimateMacCyclesPerBlock.
    // https://gitlab.arm.com/artificial-intelligence/ethos-u/ethos-u-vela/-/blob/0f8edf7d00bf471845c4b44a16f8d2bac53c2dff/ethosu/regor/architecture/ethosu55/ethos_u55_performance.cpp#L157-276
    private double EstimateMacCyclesPerBlock(MacOp macOp, int kernelWidth, int kernelHeight,
        Shape numUBlocks, int ofmUBlockDepth, int ifmElementBytes,
        bool use40BitAcc, bool isPartKernel, int ifmDepth, int ifmBlockDepth)
    {
        const int kernelSubkernelSize = 8;

        var cyclesDpuBlk = 0.0;
        var cyclesWb = 4 * ofmUBlockDepth;
        var numUBlocksWH = (double)numUBlocks.Width * numUBlocks.Height;
        for(var x = 0; x < kernelWidth; x += kernelSubkernelSize)
        {
            for(var y = 0; y < kernelHeight; y += kernelSubkernelSize)
            {
                var subKernelElements = Math.Min(kernelHeight - y, kernelSubkernelSize);
                subKernelElements *= Math.Min(kernelWidth - x, kernelSubkernelSize);

                // Calculate processing cycles.
                int numKernelSteps;
                double cycles;
                if(macOp is MacOp.MaxPool or MacOp.AveragePool)
                {
                    numKernelSteps = 1;
                    cycles = Math.Max(4, subKernelElements) * numUBlocksWH * numUBlocks.Depth;
                    if(macsPerCycle != 32)
                    {
                        cycles *= ifmElementBytes * 4;
                    }
                }
                else if(macOp == MacOp.Depthwise)
                {
                    numKernelSteps = DivideRoundingUp(subKernelElements, 4);
                    cycles = 4 * numUBlocksWH * ifmElementBytes;
                    cycles = Math.Max(cyclesWb, cycles) * numKernelSteps * numUBlocks.Depth;
                }
                else if((macOp == MacOp.Convolution && !isPartKernel) || macOp == MacOp.ReduceSum)
                {
                    numKernelSteps = subKernelElements;
                    cycles = Math.Max(cyclesWb, 4 * numUBlocksWH) * numKernelSteps * numUBlocks.Depth;
                }
                else
                {
                    var divider = ifmElementBytes == 2 ? 2 : 4;
                    numKernelSteps = DivideRoundingUp(subKernelElements, divider);
                    cycles = Math.Max(cyclesWb, 4 * numUBlocksWH) * numKernelSteps * numUBlocks.Depth
                        * DivideRoundingUp(ifmBlockDepth, 8);
                }

                // Calculate delay.
                var delayCycles = 0;
                if(macsPerCycle == 32)
                {
                    var delay = use40BitAcc ? 7 : 3;
                    if(numUBlocksWH == 1)
                    {
                        if(numUBlocks.Depth == 1)
                        {
                            delayCycles = delay * numKernelSteps;
                        }
                        else if(numKernelSteps > 1)
                        {
                            delayCycles = delay * (numKernelSteps - 1) * numUBlocks.Depth;
                        }
                    }

                    if((numUBlocks.Width == 1 || numUBlocks.Height == 1) && numUBlocks.Depth > 1 && use40BitAcc)
                    {
                        delayCycles += delay * numUBlocks.Depth;
                    }
                }
                else
                {
                    var delay = use40BitAcc && macsPerCycle <= 128 ? 3 : 2;
                    if(numUBlocksWH == 1)
                    {
                        if(numUBlocks.Depth == 1)
                        {
                            delayCycles = delay * numKernelSteps;
                        }
                        else if(numKernelSteps > 1)
                        {
                            delayCycles = delay * (numKernelSteps - 1) * numUBlocks.Depth;
                        }
                    }
                }

                if(macOp == MacOp.Convolution && isPartKernel)
                {
                    delayCycles *= DivideRoundingUp(ifmBlockDepth, 8);
                }

                cyclesDpuBlk += cycles;
                cyclesDpuBlk += delayCycles;
            }
        }

        // Regor emits NPU_OP_CONV for VectorProduct, so it is handled as MacOp.Convolution.
        if(macOp is MacOp.Convolution or MacOp.ReduceSum)
        {
            cyclesDpuBlk *= DivideRoundingUp(ifmDepth, ifmBlockDepth);
        }

        return cyclesDpuBlk;
    }

    private AcceleratorConfig GetAcceleratorConfig()
    {
        foreach(var config in AcceleratorConfigs)
        {
            if(config.Macs == macsPerCycle)
            {
                return config;
            }
        }
        throw new UnreachableException();
    }

    // Vela Regor's s_EthosU55PerfInfo and s_EthosU55Configs.
    // https://gitlab.arm.com/artificial-intelligence/ethos-u/ethos-u-vela/-/blob/0f8edf7d00bf471845c4b44a16f8d2bac53c2dff/ethosu/regor/architecture/ethosu55/ethos_u55.cpp#L61-81
    private static readonly PerformanceInfo[] PerfInfo =
    {
        new([2.0, 3.0, 3.0, 3.0, 4.0, 6.0, 1.0, 2.0], [1.0, 1.0, 0.0]),
        new([1.0, 1.5, 1.5, 1.5, 2.0, 3.0, 0.5, 1.0], [1.0, 1.0, 0.0]),
        new([0.75, 1.25, 0.75, 0.75, 1.0, 1.5, 0.25, 0.5], [1.0, 0.5, 0.0]),
        new([0.625, 1.125, 0.5, 0.375, 0.5, 0.75, 0.125, 0.25], [1.0, 0.25, 0.0]),
    };

    private static readonly AcceleratorConfig[] AcceleratorConfigs =
    {
        new(32, 1, (1, 1, 4), (1, 1, 8), 16, [2, 2, 2, 2, 4, 4, 4, 4], 1, PerfInfo[0]),
        new(64, 1, (1, 1, 8), (1, 1, 8), 16, [2, 2, 2, 2, 4, 4, 4, 8], 2, PerfInfo[1]),
        new(128, 1, (1, 2, 8), (1, 2, 8), 24, [4, 4, 4, 4, 8, 4, 8, 12], 4, PerfInfo[2]),
        new(256, 1, (2, 2, 8), (2, 2, 8), 48, [8, 8, 8, 8, 16, 8, 16, 20], 8, PerfInfo[3]),
    };

    // Vela's Ethos_U55_High_End_Embedded profile specifies Sram_read/write_latency=32
    private const int ReferenceSramAccessLatency = 32;
    // Vela's Ethos_U55_High_End_Embedded profile transfers 4 GB/s at a 500 MHz NPU clock.
    private const double ReferenceSramBandwidthBytesPerCycle = 4_000_000_000.0 / 500_000_000;

    private readonly record struct PerformanceInfo(double[] OutputCycles, double[] ActivationCycles);

    private readonly struct AcceleratorConfig
    {
        public AcceleratorConfig(int macs, int cores, Shape ofmUBlock,
            Shape ifmUBlock, int shramBanks, byte[] shramGranules,
            int elemUnits, PerformanceInfo perfInfo)
        {
            Macs = macs;
            Cores = cores;
            OfmUBlock = ofmUBlock;
            IfmUBlock = ifmUBlock;
            ShramBanks = shramBanks;
            ShramGranules = shramGranules;
            ElemUnits = elemUnits;
            PerfInfo = perfInfo;
        }

        public readonly int Macs;
        public readonly int Cores;
        public readonly Shape OfmUBlock;
        public readonly Shape IfmUBlock;
        public readonly int ShramBanks;
        public readonly byte[] ShramGranules;
        public readonly int ElemUnits;
        public readonly PerformanceInfo PerfInfo;
    }

    private enum OutputPerfIndex
    {
        MulOrAcc40 = 3,
        AdvancedAddSub = 5,
        MaxPool = 6,
        Default = 7,
    }

    private enum MacOp
    {
        Convolution,
        Depthwise,
        MaxPool,
        AveragePool,
        ReduceSum,
    }
}
