//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using System;
using System.Collections.Generic;

using Antmicro.Renode.Logging;

#nullable enable

namespace Antmicro.Renode.Peripherals.ARM_Ethos;

public partial class ARM_EthosU85
{
    // U85 TRM 3.6.4 add_operation_to_chain:
    // The following code adds an operation to a chain.
    // This function is called once for each kernel operation in the command stream.
    protected override bool AddOperationToChain(bool useIfm, bool useIfm2, bool append)
    {
        bool Check(bool condition, Logger.ErrorLogInterpolatedStringHandler handler)
        {
            if(!condition)
            {
                this.ErrorLog(handler);
            }
            return condition;
        }

        if(!Check(chainLength == 0 || append, "Only elementwise operations can continue a chain"))
        {
            return false;
        }
        if(chainLength == 0)
        {
            // Start of a chain. This chain must be independent of previous chains.
            chainExternalIfmCount = 0;
            Array.Clear(chainingFifoValid);
            foreach(var fifo in chainingFifos)
            {
                fifo.Clear();
            }
        }
        chainLength++;
        if(!Check(chainLength <= MaximumChainLength, $"A chain has at most {MaximumChainLength} operations"))
        {
            return false;
        }

        var ifmChained = IsChained(FeatureMap.Ifm);
        if(useIfm)
        {
            if(ifmChained)
            {
                if(!Check(commandRegisters.IfmRegion < ChainingFifoCount, $"Chained IFM region {commandRegisters.IfmRegion} is not a chaining FIFO")
                    || !Check(chainingFifoValid[commandRegisters.IfmRegion], $"Chained IFM reads FIFO {commandRegisters.IfmRegion}, which this chain has not written"))
                {
                    return false;
                }
            }
            else
            {
                chainExternalIfmCount++;
            }
        }
        if(useIfm2)
        {
            if(IsChained(FeatureMap.Ifm2))
            {
                if(!Check(commandRegisters.Ifm2Region < ChainingFifoCount, $"Chained IFM2 region {commandRegisters.Ifm2Region} is not a chaining FIFO")
                    || !Check(chainingFifoValid[commandRegisters.Ifm2Region], $"Chained IFM2 reads FIFO {commandRegisters.Ifm2Region}, which this chain has not written")
                    // Cannot read two inputs in parallel from the same chaining buffer.
                    || !Check(!useIfm || !ifmChained || commandRegisters.IfmRegion != commandRegisters.Ifm2Region,
                        $"IFM and IFM2 cannot read the same chaining FIFO {commandRegisters.Ifm2Region}"))
                {
                    return false;
                }
            }
            else
            {
                chainExternalIfmCount++;
            }
        }
        if(!Check(chainExternalIfmCount <= MaximumChainExternalIfms, $"A chain reads at most {MaximumChainExternalIfms} IFMs from memory"))
        {
            return false;
        }

        if(IsChained(FeatureMap.Ofm))
        {
            if(!Check(commandRegisters.OfmRegion < ChainingFifoCount, $"Chained OFM region {commandRegisters.OfmRegion} is not a chaining FIFO"))
            {
                return false;
            }
            chainingFifoValid[commandRegisters.OfmRegion] = true;
        }
        else
        {
            // This is the end of the chain.
            chainLength = 0;
        }
        return true;
    }

    // write_ofm truncates a chained value to the OFM type, so a chained read gets the same
    // value as a memory round trip.
    private static long TruncateToActivationType(long value, int byteLength, bool signed)
    {
        if(byteLength >= 8)
        {
            return value;
        }
        var shift = 64 - 8 * byteLength;
        return signed ? (value << shift) >> shift : (long)((ulong)(value << shift) >> shift);
    }

    // U85 TRM 3.6.4 write_chaining_fifo.
    private bool TryWriteChainingFifo(ushort fifoNumber, long value)
    {
        if(fifoNumber >= ChainingFifoCount)
        {
            this.ErrorLog("Chaining FIFO {0} does not exist", fifoNumber);
            return false;
        }
        // data[head] = value; head = head + 1
        chainingFifos[fifoNumber].Enqueue(value);
        return true;
    }

    // U85 TRM 3.6.4 read_chaining_fifo.
    private bool TryReadChainingFifo(ushort fifoNumber, out long value)
    {
        if(fifoNumber >= ChainingFifoCount)
        {
            this.ErrorLog("Chaining FIFO {0} does not exist", fifoNumber);
            value = 0;
            return false;
        }
        // value = data[tail]; tail = tail + 1; assert(head >= tail): reading an empty FIFO fails.
        if(!chainingFifos[fifoNumber].TryDequeue(out value))
        {
            this.ErrorLog("Chaining FIFO {0} is empty", fifoNumber);
            return false;
        }
        return true;
    }

    // Storage is bits 15:14 of the precision parameter.
    private bool IsChained(FeatureMap map) => GetActivationStorage(map) == TileStorage.Chained;

    private void ResetChaining()
    {
        foreach(var fifo in chainingFifos)
        {
            fifo.Clear();
        }
        chainingFifoValid = new bool[ChainingFifoCount];
        chainLength = 0;
        chainExternalIfmCount = 0;
    }

    private bool CheckOutsideChain(string command)
    {
        if(chainLength == 0)
        {
            return true;
        }
        ParseError($"{command} cannot be used within a chain");
        return false;
    }

    private bool[] chainingFifoValid = new bool[ChainingFifoCount];
    private int chainLength;
    private int chainExternalIfmCount;
    // Chained OFM values per FIFO, in the y, x, c order the operations write and read them.
    private readonly Queue<long>[] chainingFifos = { new Queue<long>(), new Queue<long>(), new Queue<long>() };
    private const int ChainingFifoCount = 3;
    private const int MaximumChainLength = 4;
    private const int MaximumChainExternalIfms = 3;
}
