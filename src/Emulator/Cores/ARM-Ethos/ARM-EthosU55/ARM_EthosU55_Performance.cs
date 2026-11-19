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

using Antmicro.Renode.Logging;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.ARM_Ethos;

#nullable enable

public partial class ARM_EthosU55
{
    private TimeInterval EstimateElementwiseDuration()
    {
        var (width, height, depth) = GetOfmStripeDimensions();
        return EstimateDuration("ELEMENTWISE", (double)width * height * depth);
    }

    private TimeInterval EstimatePoolDuration(ushort parameter)
    {
        var (width, height, depth) = GetOfmStripeDimensions();
        var kernelRows = commandRegisters.KernelHeightM1 / (BitHelper.GetValue(commandRegisters.KernelStride, 4, 1) + 1) + 1;
        var kernelColumns = commandRegisters.KernelWidthM1 / (BitHelper.GetValue(commandRegisters.KernelStride, 3, 1) + 1) + 1;
        var inputsPerOutput = parameter == (ushort)PoolMode.ReduceSum
            ? commandRegisters.IfmDepthM1 + 1
            : kernelRows * kernelColumns;
        return EstimateDuration("POOL", (double)width * height * depth * inputsPerOutput);
    }

    private TimeInterval EstimateConvDuration(bool isDepthwise)
    {
        var kernelHeight = commandRegisters.KernelHeightM1 + 1;
        var kernelWidth = commandRegisters.KernelWidthM1 + 1;

        var outputHeight = commandRegisters.OfmHeightM1 + 1;
        var outputWidth = commandRegisters.OfmWidthM1 + 1;
        var outputDepth = commandRegisters.OfmDepthM1 + 1;

        var kernelYDilation = BitHelper.GetValue(commandRegisters.KernelStride, 4, 1) + 1;
        var kernelXDilation = BitHelper.GetValue(commandRegisters.KernelStride, 3, 1) + 1;
        var kernelRows = (kernelHeight + kernelYDilation - 1) / kernelYDilation;
        var kernelColumns = (kernelWidth + kernelXDilation - 1) / kernelXDilation;

        var inputChannelsPerKernelPosition = isDepthwise ? 1 : commandRegisters.IfmDepthM1 + 1;

        var macs = (double)outputHeight * outputWidth * outputDepth * kernelRows * kernelColumns * inputChannelsPerKernelPosition;
        return EstimateDuration(isDepthwise ? "DEPTHWISE" : "CONV", macs);
    }

    private TimeInterval EstimateDuration(string operation, double operationCount)
    {
        // Assume MAC == (any math operation) for time approximation.
        var cycles = Math.Ceiling(operationCount / macsPerCycle);
        var ticks = Math.Ceiling(cycles * TimeInterval.TicksPerSecond / (clockMhz * 1_000_000.0));
        var duration = TimeInterval.FromTicks((ulong)Math.Max(1, ticks));
        this.DebugLog("Estimated {0} duration: {1:F3} us ({2:F0} cycles at {3} MHz)", operation, duration.TotalMicroseconds, cycles, clockMhz);
        return duration;
    }
}
