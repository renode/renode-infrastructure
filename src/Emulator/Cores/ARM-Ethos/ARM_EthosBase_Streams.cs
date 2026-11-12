//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using System;
using System.Collections.Generic;
using System.Linq;

using Antmicro.Renode.Logging;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.ARM_Ethos;

public partial class ARM_EthosBase
{
    // Section for weight stream parsing

    protected virtual bool TryUpdateWeights(bool isDepthwise)
    {
        this.ErrorLog("Weight stream is not implemented for this NPU");
        return false;
    }

    protected bool TryParseWeightStream(BitStreamReader encodedStream, out List<int> weightStream)
    {
        weightStream = new List<int>();

        // U85 TODO: Implement support for fast weight decoding
        var endOfStream = false;
        var palette = new List<uint>();
        var paletteSize = 0u;
        var paletteBits = 0u;
        var directModeOffset = 0u;
        try
        {
            while(!endOfStream)
            {
                // The zDiv symbol specifies the coding mode:
                // 0-3 selects alternating mode with zero-run compression using a GRC
                // divisor of (1 << zDiv)
                // 6 selects that zero-run compression is not used
                // 7 specifies end of stream
                // other values are reserved
                var zDiv = encodedStream.ReadAsByte(3);
                if(zDiv == 7)
                {
                    // align to 128 bits using padding with '1' (we don't check if padding is done with '1')
                    encodedStream.AlignTo(128);
                    endOfStream = true;
                }
                else if(zDiv < 4 || zDiv == 6)
                {
                    var sliceLength = encodedStream.ReadAsUInt32(15) + 1u;
                    var wDiv = encodedStream.ReadAsByte(3);
                    if(wDiv == 6)
                    {
                        this.ErrorLog("Received invalid wDiv value: {0}", wDiv);
                        return false;
                    }
                    var wTruncate = encodedStream.ReadAsBool();
                    var newPalette = encodedStream.ReadAsBool();

                    if(newPalette)
                    {
                        directModeOffset = encodedStream.ReadAsByte(5);
                        paletteSize = encodedStream.ReadAsByte(5);
                        paletteSize = (paletteSize == 0) ? 0 : paletteSize + 1u;
                        paletteBits = encodedStream.ReadAsByte(3) + 2u;
                        palette.Clear();
                        for(var i = 0; i < paletteSize; i++)
                        {
                            palette.Add(encodedStream.ReadAsUInt32(paletteBits));
                        }
                    }
                    else if(weightStream.Count == 0)
                    {
                        this.ErrorLog("Newpal must be set for the first slice");
                        return false;
                    }

                    var nonZeroWeightCount = 0;

                    while(nonZeroWeightCount < sliceLength)
                    {
                        if(!TryParseWeightChunk(encodedStream, zDiv, wDiv, paletteSize, paletteBits, sliceLength, newPalette, wTruncate, out var weightIndices, out var zRuns))
                        {
                            return false;
                        }

                        if(zDiv >= 4)
                        {
                            if(zRuns.Count > 0)
                            {
                                this.ErrorLog("Weights chunk got decoded in non alternating mode, yet zRuns got populated");
                                return false;
                            }
                        }
                        else
                        {
                            if(zRuns.Count == 0)
                            {
                                this.ErrorLog("Weights chunk got decoded in alternating mode, yet zRuns didn't get populated");
                                return false;
                            }
                        }

                        if(zRuns.Count > 0 && newPalette)
                        {
                            weightStream.AddRange(Enumerable.Repeat(0, (int)zRuns[0]));
                        }

                        for(var i = 0; i < weightIndices.Count; i++)
                        {
                            var weightIndex = weightIndices[i];
                            var encodedWeightValue = (ulong)0;
                            if(weightIndex < paletteSize)
                            {
                                encodedWeightValue = palette[(int)weightIndex];
                            }
                            else
                            {
                                encodedWeightValue = weightIndex - paletteSize + directModeOffset;
                            }
                            var weightValue = (encodedWeightValue & 1) == 1 ? -(int)(encodedWeightValue >> 1) : (int)(encodedWeightValue >> 1);
                            weightStream.Add(weightValue);
                            if(zRuns.Count > 0)
                            {
                                weightStream.AddRange(Enumerable.Repeat(0, (int)zRuns[i + (newPalette ? 1 : 0)]));
                            }
                        }

                        nonZeroWeightCount += weightIndices.Count;
                    }
                }
                else
                {
                    this.ErrorLog("Received invalid zDiv {0}", zDiv);
                    return false;
                }
            }
        }
        catch(ArgumentOutOfRangeException e)
        {
            this.ErrorLog("Ran out of buffer while reading stream: {0}", e.Message);
            return false;
        }
        return true;
    }

    protected bool TryParseWeightChunk(BitStreamReader encodedStream, uint zDiv, uint wDiv, uint paletteSize, uint paletteBits, uint sliceLength, bool newPalette, bool wTruncate, out List<uint> weightIndices, out List<uint> zRuns)
    {
        var wCnt = sliceLength;
        var zCnt = sliceLength + (newPalette ? 1 : 0);

        weightIndices = new List<uint>((int)wCnt);
        zRuns = new List<uint>((int)zCnt);

        var zUnaryLength = (zDiv < 3) ? 12u : 8u;
        var isAlternatingMode = (zDiv < 4);
        var isUncompressedMode = (wDiv == 7);
        var uncompressedBits = paletteSize > 0 ? (uint)Math.Ceiling(Math.Log2(paletteSize)) : paletteBits;
        var wRemainderBits = isUncompressedMode ? uncompressedBits : wDiv;
        var uncompressedPerChunk = (uncompressedBits <= 5) ? 12 : 8;

        var wq = 0u;
        var wqI = 0;
        var wrI = 0;
        var zq = 0u;
        var zqI = 0;
        var zrI = 0;
        var previousWEnabled = false;
        var previousZEnabled = false;
        var previousWqI = 0;
        var previousZqI = 0;
        var wUnary0 = 0u;

        do
        {
            // In alternating mode, balance ensures the rate of weight indices and zrun values are kept about the same.
            var balance = wqI - zqI;
            var wEnabled = (balance < 8 || !isAlternatingMode) && wqI < wCnt;
            var zEnabled = balance >= 0 && isAlternatingMode && zqI < zCnt;

            if(wEnabled && !isUncompressedMode)
            {
                wUnary0 = encodedStream.ReadAsUInt32(12);
            }

            if(zEnabled)
            {
                var zUnary = encodedStream.ReadAsUInt32(zUnaryLength);
                for(var i = 0; i < zUnaryLength; i++) // in pseudocde the halting value is set to zunary_bits which aren't defined earlier, Vela uses z_unary_len in this case
                {
                    if(((zUnary >> i) & 1) == 1)
                    {
                        zq++;
                    }
                    else
                    {
                        // No need to append values above zCnt as they will be dropped anyway
                        if(zqI < zCnt)
                        {
                            // zRuns[zqI++] = zq << (int)zDiv;
                            zRuns.Add(zq << (int)zDiv);
                        }
                        zqI++;
                        zq = 0;
                    }
                }
            }

            if(wEnabled && !isUncompressedMode)
            {
                var wUnary1Len = 0u;
                for(var i = 0; i < 12; i++)
                {
                    if(((wUnary0 >> i) & 1) == 1)
                    {
                        wUnary1Len++;
                    }
                }
                var wUnary1 = encodedStream.ReadAsUInt32(wUnary1Len);
                for(int i = 0, j = 0; i < 12 && wqI < wCnt; i++)
                {
                    var c = 0u;
                    if(((wUnary0 >> i) & 1) == 1)
                    {
                        c = 1 + ((wUnary1 >> j) & 1);
                        j++;
                    }
                    wq += c;
                    if((c < 2) || wTruncate)
                    {
                        if(wq >= 32)
                        {
                            this.ErrorLog("Invalid weight chunk decode, wq larger than 32");
                            return false;
                        }
                        // weight_indices[wqI++] = wq << (int)wDiv;
                        weightIndices.Add(wq << (int)wDiv);
                        wqI++;
                        wq = 0;
                    }
                }
            }

            if(wEnabled && isUncompressedMode)
            {
                for(var i = 0; i < uncompressedPerChunk && wqI < wCnt; i++)
                {
                    // weight_indices[wqI++] = 0;
                    weightIndices.Add(0);
                    wqI++;
                }
            }

            // Remainders corresponding to the quotients in the previous chunk
            if(previousWEnabled)
            {
                while(wrI < previousWqI && wrI < wCnt)
                {
                    weightIndices[wrI++] += encodedStream.ReadAsUInt32(wRemainderBits);
                }
            }

            if(previousZEnabled)
            {
                while(zrI < previousZqI && zrI < zCnt) // zrI < zCnt is optimization used by Vela, without it we run out of buts in the encoded stream
                {
                    zRuns[zrI++] += encodedStream.ReadAsUInt32(zDiv);
                }
            }
            previousWEnabled = wEnabled;
            previousWqI = wqI;
            previousZEnabled = zEnabled;
            previousZqI = zqI;
        } while(previousWEnabled || previousZEnabled);

        return true;
    }

    // Section for bias, scale and shift parsing
    protected virtual bool TryUpdateBiasScaleShiftStream()
    {
        biasStream = new List<long>();
        scaleStream = new List<long>();
        shiftStream = new List<int>();

        if(!TryGetBufferAddress(CommonRegisters.ScaleRegion, CommonRegisters.ScaleBase, out var address, "bias, scale, shift", CommonRegisters.ScaleLength))
        {
            return false;
        }

        var encodedBuffer = sysbus.ReadBytes(address, (int)CommonRegisters.ScaleLength);
        if(!TryParseBiasScaleShiftStream(new BitStreamReader(encodedBuffer)))
        {
            this.ErrorLog("Bias, scale, shift stream decoding aborted");
            return false;
        }
        return true;
    }

    protected virtual bool TryParseBiasScaleShiftStream(BitStreamReader encodedStream)
    {
        this.ErrorLog("Bias/Scale/Shift stream is not implemented for this NPU");
        return false;
    }

    protected void ValidateReserved(ulong reserved)
    {
        if(reserved > 0)
        {
            this.WarningLog("Received 1 when reading reserved sequence");
        }
    }

    protected List<long> biasStream;
    protected List<long> scaleStream;
    protected List<int> shiftStream;
    protected int[] weights;
}
