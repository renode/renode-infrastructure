//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2011-2015 Realtime Embedded
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Linq;

using Antmicro.Renode.Debugging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Memory;

using ELFSharp.ELF;

namespace Antmicro.Renode.Peripherals.DMA
{
    public sealed class DmaEngine
    {
        public static Response IssueCopy(IBusController sysbus, Request request, IPeripheral context = null)
        {
            var response = new Response
            {
                ReadAddress = request.Source.Address,
                WriteAddress = request.Destination.Address,

                ReadData = request.Source.Array,
                WriteData = request.Destination.Array,
            };

            var readLengthInBytes = (int)request.ReadTransferType;
            var writeLengthInBytes = (int)request.WriteTransferType;

            // Signed values in C# are represented in two's complement notation.
            // For example Int64 values are represented in 63 bits, with the sixty-fourth bit used as a sign bit.
            // https://github.com/dotnet/docs/blob/99ce0718695bdc617ffe77d7ebfd62d893d43a53/docs/fundamentals/runtime-libraries/system-int64.md#work-with-non-decimal-64-bit-integer-values
            // Because of that we can cast Source/DestinationIncrementStep with a negative value represented by a signed type (sbyte, short, int, long) to ulong to reinterpret the signed value as an unsigned value.
            // After addition to another ulong (Address + SourceIncrementStep) we get the same binary representation as after adding the signed value.
            // Therefore ReadAddress/WriteAddress calculated upon return from this function respects offset that was intended to be negative by the caller.
            var sourceOffsetStep = request.SourceIncrementStep;
            var destinationOffsetStep = request.DestinationIncrementStep;

            // some sanity checks
            if((request.Size % readLengthInBytes) != 0 || (request.Size % writeLengthInBytes) != 0)
            {
                throw new ArgumentException("Request size is not aligned properly to given read or write transfer type (or both).");
            }

            var buffer = new byte[request.Size];
            var sourceAddress = request.Source.Address ?? 0;
            var whatIsAtSource = sysbus.WhatIsAt(sourceAddress, context);
            var isSourceContinuousMemory = (whatIsAtSource == null || whatIsAtSource.Peripheral is MappedMemory) // Not a peripheral
                                                        && (ulong)readLengthInBytes == request.SourceIncrementStep; // Consistent memory region
            if(!request.Source.Address.HasValue)
            {
                // request array based copy
                Array.Copy(request.Source.Array, request.Source.StartIndex.Value, buffer, 0, request.Size);
            }
            else if(isSourceContinuousMemory)
            {
                if(request.IncrementReadAddress)
                {
                    // Transfer Units |  1  |  2  |  3  |  4  |
                    // Source         |  A  |  B  |  C  |  D  |
                    // Copied         |  A  |  B  |  C  |  D  |
                    sysbus.ReadBytes(sourceAddress, request.Size, buffer, 0, context: context);
                    response.ReadAddress += (ulong)request.Size;
                }
                else
                {
                    // When reading from the memory with IncrementReadAddress unset, effectively, only the last unit will be used
                    // Transfer Units |  1  |  2  |  3  |  4  |
                    // Source         |  A  |  B  |  C  |  D  |
                    // Copied         |  D  |     |     |     |
                    sysbus.ReadBytes(sourceAddress, readLengthInBytes, buffer, 0, context: context);
                }
            }
            else if(whatIsAtSource != null)
            {
                // Read from peripherals
                var transferred = 0;
                var offset = 0UL;
                while(transferred < request.Size)
                {
                    var readAddress = sourceAddress + offset;
                    switch(request.ReadTransferType)
                    {
                    case TransferType.Byte:
                        buffer[transferred] = sysbus.ReadByte(readAddress, context);
                        break;
                    case TransferType.Word:
                        BitConverter.GetBytes(sysbus.ReadWord(readAddress, context)).CopyTo(buffer, transferred);
                        break;
                    case TransferType.DoubleWord:
                        BitConverter.GetBytes(sysbus.ReadDoubleWord(readAddress, context)).CopyTo(buffer, transferred);
                        break;
                    case TransferType.QuadWord:
                        BitConverter.GetBytes(sysbus.ReadQuadWord(readAddress, context)).CopyTo(buffer, transferred);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException($"Requested read transfer size: {request.ReadTransferType} is not supported by DmaEngine");
                    }
                    transferred += readLengthInBytes;
                    if(request.IncrementReadAddress)
                    {
                        offset += sourceOffsetStep;
                        response.ReadAddress += sourceOffsetStep;
                    }
                }
            }

            var destinationAddress = request.Destination.Address ?? 0;
            var whatIsAtDestination = sysbus.WhatIsAt(destinationAddress, context);
            var isDestinationContinuousMemory = (whatIsAtDestination == null || whatIsAtDestination.Peripheral is MappedMemory) // Not a peripheral
                                                        && (ulong)writeLengthInBytes == request.DestinationIncrementStep;  // Consistent memory region
            if(!request.Destination.Address.HasValue)
            {
                // request array based copy
                Array.Copy(buffer, 0, request.Destination.Array, request.Destination.StartIndex.Value, request.Size);
            }
            else if(isDestinationContinuousMemory)
            {
                if(request.IncrementWriteAddress)
                {
                    if(request.IncrementReadAddress || !isSourceContinuousMemory)
                    {
                        // Transfer Units |  1  |  2  |  3  |  4  |
                        // Source         |  A  |  B  |  C  |  D  |
                        // Destination    |  A  |  B  |  C  |  D  |
                        sysbus.WriteBytes(buffer, destinationAddress, context: context);
                    }
                    else
                    {
                        // When writing memory with IncrementReadAddress unset all destination units are written with the first source unit
                        // Transfer Units |  1  |  2  |  3  |  4  |
                        // Source         |  A  |  B  |  C  |  D  |
                        // Destination    |  A  |  A  |  A  |  A  |
                        var chunkStartOffset = 0UL;
                        var chunk = buffer.Take(writeLengthInBytes).ToArray();
                        while(chunkStartOffset < (ulong)request.Size)
                        {
                            var writeAddress = destinationAddress + chunkStartOffset;
                            sysbus.WriteBytes(chunk, writeAddress, context: context);
                            chunkStartOffset += (ulong)writeLengthInBytes;
                        }
                    }
                    response.WriteAddress += (ulong)request.Size;
                }
                else
                {
                    // When writing to memory with IncrementWriteAddress unset, effectively, only the last unit is written with the last unit of source
                    // Transfer Units |  1  |  2  |  3  |  4  |
                    // Source         |  A  |  B  |  C  |  D  |
                    // Destination    |  D  |     |     |     |
                    var skipCount = (request.Size == writeLengthInBytes) ? 0 : request.Size - writeLengthInBytes;
                    DebugHelper.Assert((skipCount + request.Size) <= buffer.Length);
                    sysbus.WriteBytes(buffer.Skip(skipCount).ToArray(), destinationAddress, context: context);
                }
            }
            else if(whatIsAtDestination != null)
            {
                // Write to peripheral
                var transferred = 0;
                var offset = 0UL;
                while(transferred < request.Size)
                {
                    switch(request.WriteTransferType)
                    {
                    case TransferType.Byte:
                        sysbus.WriteByte(destinationAddress + offset, buffer[transferred], context);
                        break;
                    case TransferType.Word:
                        sysbus.WriteWord(destinationAddress + offset, BitConverter.ToUInt16(buffer, transferred), context);
                        break;
                    case TransferType.DoubleWord:
                        sysbus.WriteDoubleWord(destinationAddress + offset, BitConverter.ToUInt32(buffer, transferred), context);
                        break;
                    case TransferType.QuadWord:
                        sysbus.WriteQuadWord(destinationAddress + offset, BitConverter.ToUInt64(buffer, transferred), context);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException($"Requested write transfer size: {request.WriteTransferType} is not supported by DmaEngine");
                    }
                    transferred += writeLengthInBytes;
                    if(request.IncrementWriteAddress)
                    {
                        offset += destinationOffsetStep;
                        response.WriteAddress += destinationOffsetStep;
                    }
                }
            }

            return response;
        }

        public DmaEngine(IHasBusController owner)
        {
            busControllerGetter = () => owner.BusController;
        }

        public DmaEngine(Func<IBusController> busControllerGetter)
        {
            this.busControllerGetter = busControllerGetter;
        }

        public Response IssueCopy(Request request, IPeripheral context = null)
        {
            return IssueCopy(BusController, request, context);
        }

        // Transfer one source unit.
        public void IssueSingleTransfer(ulong sourceAddress, ulong destinationAddress, TransferType readTransferType, TransferType writeTransferType,
            bool incrementReadAddress = true, bool incrementWriteAddress = true, IPeripheral context = null)
        {
            if(readTransferType == writeTransferType)
            {
                // Use the matching bus access width to avoid allocating a copy buffer for each DMA transfer.
                switch(readTransferType)
                {
                case TransferType.Byte:
                    BusController.WriteByte(destinationAddress, BusController.ReadByte(sourceAddress, context), context);
                    return;
                case TransferType.Word when((sourceAddress | destinationAddress) & 1) == 0 && BusController.Endianess == HostEndianness:
                    BusController.WriteWord(destinationAddress, BusController.ReadWord(sourceAddress, context), context);
                    return;
                }
            }

            IssueCopy(new Request(sourceAddress, destinationAddress, (int)readTransferType, readTransferType, writeTransferType,
                incrementReadAddress, incrementWriteAddress), context);
        }

        private IBusController BusController => busControllerGetter();

        private readonly Func<IBusController> busControllerGetter;

        // IssueCopy converts between raw memory bytes and peripheral words with BitConverter.
        private static readonly Endianess HostEndianness = BitConverter.IsLittleEndian ? Endianess.LittleEndian : Endianess.BigEndian;
    }
}
