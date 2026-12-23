//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

using Antmicro.Renode.Logging;
using Antmicro.Renode.Utilities;

#nullable enable

namespace Antmicro.Renode.Peripherals.ARM_Ethos;

public partial class ARM_EthosU85
{
    // NPU_SET_ACC_FORMAT: acc_format [1:0], acc_input [5:4], acc_output [6], microblock [10:8].
    protected override bool TryGetAccumulatorInputType(out AccumulatorInput accumulatorInput)
    {
        var register = commandRegisters.AccFormat;
        var format = register & 0b11;
        var output = (register >> 6) & 1;
        accumulatorInput = (AccumulatorInput)((register >> 4) & 0b11);

        if(format > 1)
        {
            this.ErrorLog("Reserved accumulator format: {0}", format);
            return false;
        }
        if(accumulatorInput > AccumulatorInput.Ifm2)
        {
            this.ErrorLog("Reserved accumulator input: {0}", accumulatorInput);
            return false;
        }
        if(accumulatorInput == AccumulatorInput.Keep || output != 0)
        {
            // acc_input = keep and acc_output = disable need accumulator storage, which is not modelled.
            this.ErrorLog("Accumulator input {0} and output {1} are not implemented", accumulatorInput, output);
            return false;
        }
        return true;
    }

    // NPU_SET_IFM/IFM2/OFM_PRECISION: activation_storage [15:14].
    protected override TileStorage GetActivationStorage(FeatureMap map) => GetActivationStorage(GetPrecision(map));

    protected override bool TryGetAccumulatorBits(out int accumulatorBits)
    {
        var register = commandRegisters.AccFormat;
        var format = register & 0b11;
        accumulatorBits = format == 1 ? 48 : 32;
        if(format > 1)
        {
            this.ErrorLog("Reserved accumulator format: {0}", format);
            return false;
        }
        return true;
    }

    protected override bool TryGetRoundingMode(FeatureMap map, [NotNullWhen(true)] out RoundingMode? mode, out int doubleRounding)
    {
        doubleRounding = commandRegisters.OfmScaleDoubleRound;
        mode = null;
        if(map == FeatureMap.Ofm)
        {
            mode = commandRegisters.OfmScaleRoundMode switch
            {
                0 => RoundingMode.DoubleSymmetric,
                1 => RoundingMode.Natural,
                2 => RoundingMode.DoubleAsymmetric,
                3 => RoundingMode.Symmetric,
                4 => RoundingMode.TruncateToZero,
                5 => RoundingMode.TruncateToLower,
                _ => null
            };

            if(mode == null)
            {
                return false;
            }
        }
        else
        {
            this.ErrorLog("No support for rounding modes for different maps than Ofm");
            return false;
        }

        return true;
    }

    // U85 TRM 3.6.7 activation()
    protected override bool TryPrepareActivation([NotNullWhen(true)] out FusedActivation? returnActivation)
    {
        returnActivation = null;
        var register = commandRegisters.Activation;
        var function = (register >> 0) & 0x1F;
        var clipRange = ((register >> 12) & 1) == 0 ? ActivationClipRange.B16 : ActivationClipRange.None;
        if((register & ~((0x1F << 0) | (0x7 << 5) | (1 << 12))) != 0)
        {
            this.ErrorLog("Invalid activation encoding: 0x{0:X}", register);
            return false;
        }

        var kind = function switch
        {
            0 => ActivationKind.None,
            10 => ActivationKind.Tanh,
            11 => ActivationKind.Sigmoid,
            1 => ActivationKind.LutU8U8,
            4 => ActivationKind.LutS8S8,
            5 => ActivationKind.LutS8S16,
            7 => ActivationKind.LutS8S32,
            8 => ActivationKind.LutS16S16,
            9 => ActivationKind.LutS16S32,
            _ => ActivationKind.Reserved,
        };
        if(kind == ActivationKind.Reserved)
        {
            this.ErrorLog("Reserved activation function: {0}", function);
            return false;
        }

        var outputByteLength = GetElementByteLength(FeatureMap.Ofm);
        var outputSigned = IsSigned(FeatureMap.Ofm);
        var activation = new FusedActivationU85
        {
            OutputZeroPoint = GetZeroPoint(FeatureMap.Ofm, outputSigned),
            OutputSigned = outputSigned,
            OutputByteLength = outputByteLength,
            Function = kind,
            Table = BitHelper.GetValue(commandRegisters.Activation, 5, 3),
        };

        if(activation.Function == ActivationKind.Tanh)
        {
            activation.ClipMinimum = -0x10000;
            activation.ClipMaximum = 0xffff;
            activation.Clip = true;
        }
        else if(activation.Function == ActivationKind.Sigmoid)
        {
            activation.ClipMinimum = -0x1f000;
            activation.ClipMaximum = 0x1efff;
            activation.Clip = true;
        }
        else
        {
            activation.ClipMinimum = outputSigned ? (short)commandRegisters.ActivationMin : commandRegisters.ActivationMin;
            activation.ClipMaximum = outputSigned ? (short)commandRegisters.ActivationMax : commandRegisters.ActivationMax;
            activation.Clip = clipRange == ActivationClipRange.B16;
        }

        if(activation.Clip && activation.ClipMinimum > activation.ClipMaximum)
        {
            this.ErrorLog("Activation minimum exceeds maximum");
            return false;
        }

        if(activation.Function != ActivationKind.None)
        {
            var tableLimit = activation.Function switch
            {
                ActivationKind.LutU8U8 => 8,
                ActivationKind.LutS8S8 => 8,
                ActivationKind.LutS8S16 => 4,
                ActivationKind.LutS8S32 => 2,
                ActivationKind.LutS16S16 => 1,
                ActivationKind.LutS16S32 => 1,
                ActivationKind.Tanh => 1,
                ActivationKind.Sigmoid => 1,
                _ => throw new UnreachableException("Activation out of enum"),
            };
            if(activation.Table >= tableLimit)
            {
                this.ErrorLog($"Table index: {activation.Table} out of range for the chosen activation function: {activation.Function}");
                return false;
            }
        }

        returnActivation = activation;
        return true;
    }

    protected override long ActivationStage(long value, FusedActivation baseActivation)
    {
        var activation = (FusedActivationU85)baseActivation;

        if(activation.OutputByteLength == 8)
        {
            return value;
        }

        // The activation input is int32, including after a wider rescale.
        value = unchecked((int)(value + activation.OutputZeroPoint));

        if(activation.Clip)
        {
            value = Math.Clamp(value, activation.ClipMinimum, activation.ClipMaximum);
        }

        value = ApplyLookupTable(value, activation);

        return value;
    }

    protected override bool TryReadFeatureMap(FeatureMap map, long width, long height, long depth, [NotNullWhen(true)] out FeatureMapTiles? tiles)
    {
        // Currently we only store which feature map we access
        // TODO: Update U85 feature map buffering
        tiles = new FeatureMapTiles();
        tiles.Map = map;
        return true;
    }

    protected override bool WriteFeatureMap(FeatureMapTiles tiles)
    {
        // Do nothing for U85 for now
        return true;
    }

    protected override long GetFeatureMapValue(FeatureMapTiles tiles, long row, long column, long channel)
    {
        // For now U85 doesn't support tiles, so we only extract map data from the object
        var map = tiles.Map;
        if(!TryGetElementAddress(map, row, column, channel, out var address))
        {
            throw new ArgumentOutOfRangeException("Couldn't get element address");
        }

        var (signed, byteLength) = GetElementType(map);
        var bytes = BusController.ReadBytes(address, byteLength);
        return ReadValue(bytes, 0, byteLength, signed) - GetZeroPoint(map);
    }

    protected override bool WriteFeatureMapValue(FeatureMapTiles? tiles, long row, long column, long channel, long value)
    {
        // U85 TRM write_ofm: record the low bit even when output storage is
        // disabled. Only the OFM has a result flag, it is unspecified for
        // tensors with multiple elements.
        //
        // This method is on hot path, therefore all checks here are moved to ValidateOfm which should be called before accessing this method.
        //
        if(GetOfmStripeDimensions() == (1, 1, 1))
        {
            conditionResultFlag.Value = (value & 1) != 0;
        }

        var precision = GetPrecision(FeatureMap.Ofm);
        var storage = GetActivationStorage(precision);
        var reverse = GetOfmActivationReverse(precision);
        var transpose = GetOfmActivationTranspose(precision);
        var (signed, byteLength) = GetElementType(FeatureMap.Ofm);

        if(storage == TileStorage.Chained)
        {
            return TryWriteChainingFifo(commandRegisters.OfmRegion, TruncateToActivationType(value, byteLength, signed));
        }

        if(storage == TileStorage.None)
        {
            return true;
        }

        // Reverse coordinates before selecting the output tile.
        var (width, height, depth) = GetOfmStripeDimensions();
        switch(reverse)
        {
        case ActivationReverse.H:
            row = height - 1 - row;
            break;
        case ActivationReverse.W:
            column = width - 1 - column;
            break;
        case ActivationReverse.C:
            channel = depth - 1 - channel;
            break;
        }

        switch(transpose)
        {
        case ActivationTranspose.HWC:
            break;
        case ActivationTranspose.WHC:
            (column, row) = (row, column);
            break;
        case ActivationTranspose.HCW:
            (channel, column) = (column, channel);
            break;
        case ActivationTranspose.CWH:
            (channel, row) = (row, channel);
            break;
        case ActivationTranspose.CHW:
            (column, channel, row) = (row, column, channel);
            break;
        case ActivationTranspose.WCH:
            (channel, row, column) = (row, column, channel);
            break;
        default:
            throw new InvalidOperationException($"Reserved transpose: {transpose}");
        }

        if(!TryGetElementAddress(FeatureMap.Ofm, row, column, channel, out var address))
        {
            return false;
        }

        var bytes = new byte[byteLength];
        WriteValue(bytes, 0, value, byteLength);
        BusController.WriteBytes(bytes, address);
        return true;
    }

    protected override bool ValidateConvolutionOperationRegisters(bool weightsIfm2)
    {
        if(weightsIfm2)
        {
            if(!(
                CheckConvolution(BitHelper.GetValue(commandRegisters.IfmPrecision, 2, 2) == BitHelper.GetValue(commandRegisters.Ifm2Precision, 2, 2), "IFM2 weights requirement: Different activation precision than IFM") &&
                CheckConvolution(BitHelper.GetValue(commandRegisters.AccFormat, 4, 2) != 2, "IFM2 weights requirement: Accumulator can't be in IFM2 mode") &&
                CheckConvolution(BitHelper.GetValue(commandRegisters.WeightFormat, 4, 1) == 0, "IFM2 weights requirement: Weights can't be sparse") &&
                CheckConvolution(BitHelper.GetValue(commandRegisters.KernelStride, 2, 1) == 0, "IFM2 weights requirement: Weight order should be weight first")
            ))
            {
                return false;
            }

            if(!CheckConvolution(!IsChained(FeatureMap.Ifm2),
                "IFM2 weights cannot come from a chaining FIFO: a convolution can start a chain but not read one"))
            {
                return false;
            }
        }

        if(!CheckConvolution(!IsChained(FeatureMap.Ifm),
            "the IFM cannot be chained: convolutions can start a chain but not read one"))
        {
            return false;
        }

        if(!CheckConvolution(BitHelper.GetValue(commandRegisters.AccFormat, 4, 2) == 0, "Accumulator inputs beside reset are not supported for OP_CONV"))
        {
            return false;
        }

        if(!ValidateOfm())
        {
            return false;
        }
        return true;
    }

    // U85 TRM 3.10.34-3.10.37: pad is 7 bits for top/left ([22:16]) and 8 bits for bottom/right ([23:16]), with reserved bits above.
    // The pseudocode reads only the pad field, so the reserved bits are dropped.
    protected override (int Top, int Left, int Bottom, int Right) GetIfmPadding()
    {
        if(CommonRegisters.IfmPadTop > 0x7F || CommonRegisters.IfmPadLeft > 0x7F
            || CommonRegisters.IfmPadBottom > 0xFF || CommonRegisters.IfmPadRight > 0xFF)
        {
            this.WarningLog("Reserved bits set in the IFM padding (top 0x{0:X}, left 0x{1:X}, bottom 0x{2:X}, right 0x{3:X}); "
                + "using only the 7-bit top/left and 8-bit bottom/right pad fields",
                CommonRegisters.IfmPadTop, CommonRegisters.IfmPadLeft, CommonRegisters.IfmPadBottom, CommonRegisters.IfmPadRight);
        }
        return ((int)BitHelper.GetValue(CommonRegisters.IfmPadTop, 0, 7),
            (int)BitHelper.GetValue(CommonRegisters.IfmPadLeft, 0, 7),
            (int)BitHelper.GetValue(CommonRegisters.IfmPadBottom, 0, 8),
            (int)BitHelper.GetValue(CommonRegisters.IfmPadRight, 0, 8));
    }

    // NPU_SET_IFM/IFM2/OFM_PRECISION: activation_storage [15:14].
    private TileStorage GetActivationStorage(ushort precision)
    {
        return (TileStorage)((precision >> 14) & 0b11);
    }

    // NPU_SET_OFM_PRECISION: activation_transpose [13:11].
    private ActivationTranspose GetOfmActivationTranspose(ushort precision)
    {
        return (ActivationTranspose)((precision >> 11) & 0b111);
    }

    // NPU_SET_OFM_PRECISION: activation_reverse [10:9].
    private ActivationReverse GetOfmActivationReverse(ushort precision)
    {
        return (ActivationReverse)((precision >> 9) & 0b11);
    }

    // U85 TRM read_ifm asserts.
    private bool ValidateIfm(IfmUpscaleMode upscale, int strideX, int strideY)
    {
        // check for 2x2 upscale of this IFM
        if(upscale != IfmUpscaleMode.None && (strideX != 1 || strideY != 1 || IsChained(FeatureMap.Ifm)))
        {
            this.ErrorLog("IFM upscale requires a kernel stride of 1 and a non-chained IFM");
            return false;
        }
        var (signed, byteLength) = DecodeActivationType(commandRegisters.IfmPrecision, isOfm: false);
        return ValidateZeroPoint(FeatureMap.Ifm, byteLength, signed);
    }

    // U85 TRM read_ifm2 asserts.
    private bool ValidateIfm2(bool readAccumulator, int accumulatorBits = 32)
    {
        var (signed, byteLength) = DecodeActivationType(commandRegisters.Ifm2Precision, isOfm: false);
        var (expectedSigned, expectedByteLength) = readAccumulator
            ? (true, accumulatorBits == 48 ? 8 : 4)
            : DecodeActivationType(commandRegisters.IfmPrecision, isOfm: false);

        if(signed != expectedSigned || byteLength != expectedByteLength)
        {
            if(readAccumulator)
            {
                this.ErrorLog("Accumulator input needs a signed {0}-bit IFM2", expectedByteLength * 8);
            }
            else
            {
                this.ErrorLog("IFM2 precision 0x{0:X4} must match IFM precision 0x{1:X4}",
                    commandRegisters.Ifm2Precision, commandRegisters.IfmPrecision);
            }
            return false;
        }
        return ValidateZeroPoint(FeatureMap.Ifm2, byteLength, signed);
    }

    // U85 TRM write_ofm asserts.
    private bool ValidateOfm()
    {
        var blockWidth = commandRegisters.OfmBlkWidthM1 + 1;
        var blockHeight = commandRegisters.OfmBlkHeightM1 + 1;
        var blockDepth = commandRegisters.OfmBlkDepthM1 + 1;

        var precision = GetPrecision(FeatureMap.Ofm);
        var storage = GetActivationStorage(precision);
        var reverse = GetOfmActivationReverse(precision);
        var transpose = GetOfmActivationTranspose(precision);
        var is64bit = BitHelper.GetValue(precision, 1, 2) == (int)ActivationPrecision.b64;

        if(storage == TileStorage.Chained && (reverse != ActivationReverse.None || transpose != ActivationTranspose.HWC))
        {
            this.ErrorLog("A chained OFM cannot be reversed or transposed");
            return false;
        }

        if(storage == TileStorage.None)
        {
            // Don't check further when we skip the storage
            return true;
        }

        if(reverse != ActivationReverse.None && transpose != ActivationTranspose.HWC)
        {
            this.ErrorLog("OFM cannot be reversed and transposed at once");
            return false;
        }

        if(reverse != ActivationReverse.None && is64bit)
        {
            this.ErrorLog("OFM reversal is not supported for 64-bit activation precision");
            return false;
        }

        if(reverse == ActivationReverse.C)
        {
            var microblockDepth = GetMicroblockDepth();

            if(microblockDepth == 0)
            {
                return false;
            }
            var (_, _, depth) = GetOfmStripeDimensions();
            if(depth % Math.Max(16, microblockDepth) != 0
                && (IsNHCWB16Layout(FeatureMap.Ofm) || blockDepth > 16))
            {
                this.ErrorLog("OFM channel reverse with a partial microblock requires NHWC and block depth at most 16");
                return false;
            }
        }

        if(IsNHCWB16Layout(FeatureMap.Ofm))
        {
            if(transpose == ActivationTranspose.HCW || transpose == ActivationTranspose.CHW)
            {
                if(blockWidth % 16 != 0)
                {
                    this.ErrorLog("For NHCWB16 output the block dimension mapping to channel must be a multiple of 16");
                    return false;
                }
            }
            if(transpose == ActivationTranspose.CWH || transpose == ActivationTranspose.WCH)
            {
                if(blockHeight % 16 != 0)
                {
                    this.ErrorLog("For NHCWB16 output the block dimension mapping to channel must be a multiple of 16");
                    return false;
                }
            }
        }

        if(!Enum.IsDefined(transpose))
        {
            this.ErrorLog($"Selected reserved transpose number: {transpose}");
            return false;
        }

        if(transpose != ActivationTranspose.HWC && is64bit)
        {
            this.ErrorLog("OFM transposition is not supported for 64-bit activation precision");
            return false;
        }

        const int maxBlockHeight = 128;
        const int maxBlockWidth = 128;
        const int maxBlockDepth = 1024;
        var validTranspose = transpose switch
        {
            ActivationTranspose.HWC => true,
            ActivationTranspose.WHC => blockWidth <= maxBlockHeight && blockHeight <= maxBlockWidth,
            ActivationTranspose.HCW => blockDepth <= maxBlockWidth && blockWidth <= maxBlockDepth,
            ActivationTranspose.CWH => blockDepth <= maxBlockHeight && blockHeight <= maxBlockDepth,
            ActivationTranspose.CHW => blockDepth <= maxBlockHeight && blockHeight <= maxBlockWidth && blockWidth <= maxBlockDepth,
            ActivationTranspose.WCH => blockWidth <= maxBlockHeight && blockDepth <= maxBlockWidth && blockHeight <= maxBlockDepth,
            _ => throw new UnreachableException("Invalid enum")
        };

        if(!validTranspose)
        {
            this.ErrorLog($"OFM block dimensions ({blockWidth}, {blockHeight}, {blockDepth}) exceed maximum block limits allowed for {transpose} transposition");
            return false;
        }

        return true;
    }

    // U85 TRM 3.6.4 microblock_depth()
    private uint GetMicroblockDepth()
    {
        var microblock = BitHelper.GetValue(commandRegisters.AccFormat,8,3);
        uint depthDivider = microblock switch
        {
            0 => 8,   // u1x1
            1 => 16,  // u1x2
            2 => 32,  // u1x4
            3 => 32,  // u2x2
            4 => 64,  // u2x4
            5 => 128, // u4x4
            _ => 0,
        };

        if(depthDivider == 0)
        {
            this.ErrorLog("Reserved microblock encoding");
            return 0;
        }

        return macsPerCycle / depthDivider;
    }

    private bool ValidateZeroPoint(FeatureMap map, int byteLength, bool signed)
    {
        var value = GetZeroPoint(map, signed);
        if(signed)
        {
            if((byteLength == 1 && (value < -128 || value > 127))
                || (byteLength != 1 && value != 0))
            {
                this.ErrorLog("Invalid {0} zero point: {1}", map, value);
                return false;
            }
        }
        else
        {
            if((byteLength == 1 && (value < 0 || value > 255))
                || (byteLength == 2 && value != 0 && value != 32768)
                || (byteLength != 1 && byteLength != 2 && value != 0))
            {
                this.ErrorLog("Invalid {0} zero point: {1}", map, value);
                return false;
            }
        }
        return true;
    }

    private bool ValidateOutputZeroPoint(FeatureMap map, FusedActivationU85 activation)
    {
        var value = GetZeroPoint(map, activation.OutputSigned);
        // U85 TRM 3.10.57: these limits are independent of OFM precision.
        if(activation.OutputSigned ? value < -128 || value > 127 : value > 255 && value != 32768)
        {
            this.ErrorLog("Invalid {0} zero point: {1}", map, value);
            return false;
        }
        return true;
    }

    private long ApplyLookupTable(long value, FusedActivationU85 activation)
    {
        switch(activation.Function)
        {
        case ActivationKind.None:
            break;

        case ActivationKind.LutU8U8:
        {
            int offset = (activation.Table << 8) + (int)(value & 0xFF);
            value = ReadValue(lookupTable, offset, 1, signed: false);
            break;
        }

        case ActivationKind.LutS8S8:
        {
            int offset = (activation.Table << 8) + (int)((value + 128) & 0xFF);
            value = ReadValue(lookupTable, offset, 1, signed: true);
            break;
        }

        case ActivationKind.LutS8S16:
        {
            int offset = 2 * ((activation.Table << 8) + (int)((value + 128) & 0xFF));
            value = ReadValue(lookupTable, offset, 2, signed: true);
            break;
        }

        case ActivationKind.LutS8S32:
        {
            int offset = 4 * ((activation.Table << 8) + (int)((value + 128) & 0xFF));
            value = ReadValue(lookupTable, offset, 4, signed: true);
            break;
        }

        case ActivationKind.LutS16S16:
        {
            int index = 256 + (int)(value >> 7);
            long baseVal = ReadValue(lookupTable, (2 * index + 0) * 2, 2, signed: true);
            long slope = ReadValue(lookupTable, (2 * index + 1) * 2, 2, signed: true);
            value = ((baseVal << 7) + (value & 0x7F) * slope + 64) >> 7;
            value = (short)value; // Truncate to 16-bit signed
            break;
        }

        case ActivationKind.LutS16S32:
        {
            int index = 256 + (int)(value >> 7);
            long baseVal = ReadValue(lookupTable, (2 * index + 0) * 2, 2, signed: true);
            long slope = ReadValue(lookupTable, (2 * index + 1) * 2, 2, signed: true);
            value = (baseVal << 7) + (value & 0x7F) * slope;
            break;
        }

        case ActivationKind.Tanh:
        {
            int index = 256 + (int)(value >> 8);
            long baseVal = ReadValue(lookupTable, (2 * index + 0) * 2, 2, signed: true);
            long slope = ReadValue(lookupTable, (2 * index + 1) * 2, 2, signed: true);
            long round = (value >= 0) ? 0x80 : 0x7F;
            value = ((baseVal << 8) + (value & 0xFF) * slope + round) >> 8;
            break;
        }

        case ActivationKind.Sigmoid:
        {
            int index = 256 + (int)(value >> 9);
            long baseVal = ReadValue(lookupTable, (2 * index + 0) * 2, 2, signed: true);
            long slope = ReadValue(lookupTable, (2 * index + 1) * 2, 2, signed: true);
            long round = (value >= 0) ? 0x1000200 : 0x10001FF;
            value = ((baseVal << 9) + (value & 0x1FF) * slope + round) >> 10;
            break;
        }

        default:
            throw new ArgumentOutOfRangeException("Activation function set to reserved type");
        }

        return value;
    }

    // U85 TRM scale_a/scale_b: input scaling applies to 8-bit inputs and to
    // signed 16-bit inputs only.
    private long ScaleInput(FeatureMap map, long value)
    {
        // Both scale_a and scale_b use IFM precision. Leaky ReLU uses scale_b
        // for negative IFM values without reading IFM2 or its precision.
        var (signed, byteLength) = DecodeActivationType(commandRegisters.IfmPrecision, isOfm: false);
        if(byteLength != 1 && !(byteLength == 2 && signed))
        {
            return value;
        }

        var scale = map == FeatureMap.Ifm ? commandRegisters.IfmScale : commandRegisters.Ifm2Scale;
        var shift = map == FeatureMap.Ifm ? commandRegisters.IfmScaleShift : commandRegisters.Ifm2ScaleShift;
        var doubleRoundShift = map == FeatureMap.Ifm ? commandRegisters.IfmScaleDoubleRound : commandRegisters.Ifm2ScaleDoubleRound;
        var roundMode = map == FeatureMap.Ifm ? commandRegisters.IfmScaleRoundMode : commandRegisters.Ifm2ScaleRoundMode;
        var mode = roundMode != 0 ? RoundingMode.Natural : RoundingMode.DoubleSymmetric;
        return unchecked((int)RoundedShiftRight(checked(value * scale), shift, mode, doubleRoundShift));
    }

    private bool TryGetFeatureMapValue(FeatureMap map, long row, long column, long channel, out long value)
    {
        value = 0;
        if(!TryGetElementAddress(map, row, column, channel, out var address))
        {
            return false;
        }

        var (signed, byteLength) = GetElementType(map);
        var bytes = BusController.ReadBytes(address, byteLength);
        value = ReadValue(bytes, 0, byteLength, signed) - GetZeroPoint(map);
        return true;
    }

    private bool TryGetElementAddress(FeatureMap map, long row, long column, long channel, out ulong address)
    {
        address = 0;
        var storage = GetActivationStorage(map);
        var (width0, height0, _) = GetTensorDimensions(map);
        var height1 = GetTileHeight1(map);

        long tile = 0;
        long tileRow = row;
        long tileColumn = column;

        switch(storage)
        {
        case TileStorage.Tile2x2:
            (tile, tileRow, tileColumn) = SelectTile2x2(row, column, width0, height0, height1);
            break;
        case TileStorage.Tile3x1:
            if(tileRow >= height1)
            {
                tileRow -= height1;
                tile = 2;
            }
            else if(tileRow >= height0)
            {
                tileRow -= height0;
                tile = 1;
            }
            break;
        case TileStorage.None:
            break;
        default:
            this.ErrorLog("Unsupported {0} storage mode: {1}", map, storage);
            return false;
        }

        if(!TryGetBaseAddress(map, (int)tile, out var tileBase))
        {
            return false;
        }

        long offset;
        try
        {
            offset = GetTensorAddress(map, tileRow, tileColumn, channel);
        }
        catch(OverflowException)
        {
            this.ErrorLog("{0} element address overflow", map);
            return false;
        }

        if(offset >= 0)
        {
            if((ulong)offset > ulong.MaxValue - tileBase)
            {
                this.ErrorLog("{0} element address overflow", map);
                return false;
            }
            address = tileBase + (ulong)offset;
        }
        else
        {
            var magnitude = (ulong)(-offset);
            if(tileBase < magnitude)
            {
                this.ErrorLog("{0} element address underflow", map);
                return false;
            }
            address = tileBase - magnitude;
        }
        return true;
    }

    private class FusedActivationU85 : FusedActivation
    {
        public ActivationKind Function;
        public bool Clip; // Whether activation input value should be clipped to ClipMaximum/Minimum
        public bool OutputSigned;
        public int OutputByteLength;
        public int Table;
    }

    private enum ActivationReverse
    {
        None,
        H,
        W,
        C,
    }

    private enum ActivationTranspose
    {
        HWC = 0,
        WHC = 1,
        HCW = 2,
        WCH = 3,
        CHW = 6,
        CWH = 7,
    }

    private enum ActivationKind
    {
        None,
        Tanh,
        Sigmoid,
        LutU8U8,
        LutS8S8,
        LutS8S16,
        LutS8S32,
        LutS16S16,
        LutS16S32,
        Reserved,
    }

    private enum ActivationClipRange
    {
        B16,
        None,
    }
}
