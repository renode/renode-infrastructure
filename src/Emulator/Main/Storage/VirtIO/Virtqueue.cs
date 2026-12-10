//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;

using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Utilities;
using Antmicro.Renode.Utilities.Packets;

namespace Antmicro.Renode.Storage.VirtIO
{
    // Implementation of split virtqueue
    // Source: https://docs.oasis-open.org/virtio/virtio/v1.2/csd01/virtio-v1.2-csd01.html#x1-350007
    public class Virtqueue
    {
        public Virtqueue(VirtIO parent, uint maxSize, ulong arrayIndex)
        {
            this.parent = parent;
            this.MaxSize = maxSize;
            this.ArrayIndex = arrayIndex;
        }

        public Virtqueue(VirtIO parent, uint maxSize)
        {
            this.parent = parent;
            this.MaxSize = maxSize;
            this.ArrayIndex = 0;
        }

        public void Reset()
        {
            DescTableAddress = 0;
            AvailableAddress = 0;
            UsedAddress = 0;
            AvailableIndex = 0;
            AvailableIndexFromDriver = 0;
            UsedIndex = 0;
            UsedIndexForDriver = 0;
            IsReady = false;
            IsReset = false;
        }

        /// <summary>
        /// Tries to read data from buffers described in chained descriptors from available ring.
        /// Partial reads of chained descriptor are supported. This means that if <paramref name="len"/>
        /// is less than the sum of chained descriptor lengths, next calls to <c>TryReadFromBuffers</c>
        /// will continue reading from the same descriptor chain. Partial reads of the current buffer
        /// within the chain also work, bytes from current buffer not read will be consumed by next call.
        /// </summary>
        /// <param name="len">
        /// Number of bytes to read from the current available buffer descriptors chain.
        /// The current buffer length can be retrieved via the <c>Descriptor.Length</c> property.
        /// </param>
        /// <param name="data">
        /// Buffer holding the data. Its content is valid when <c>TryReadFromBuffers</c> returns true.
        /// Otherwise its content is undefined.
        /// </param>
        public bool TryReadFromBuffers(int len, out byte[] data)
        {
            int toRead = 0;
            var readLen = 0;
            data = new byte[len];
            while(readLen < len)
            {
                ReadDescriptorMetadata();
                toRead = (int)Math.Min(Descriptor.Length - currentBufferIdx, len - readLen);
                parent.Log(LogLevel.Debug, "Reading data from buffer at addr 0x{0:X}+{1}, toRead {2}, length {3}, len {4}",
                           Descriptor.BufferAddress, currentBufferIdx, toRead, Descriptor.Length, len, currentBufferIdx);

                var readData = parent.SystemBus.ReadBytes(Descriptor.BufferAddress + (ulong)currentBufferIdx, toRead, context: GetCurrentContext());
                parent.Log(LogLevel.Debug, "Read data: {0}", Misc.PrettyPrintCollection(readData));

                Array.Copy(readData, 0, data, (int)readLen, toRead);
                readLen += toRead;

                if(currentBufferIdx + toRead == Descriptor.Length)
                {
                    /* Even if readLen == len, TrySetNextIndex must be called to make
                     * DescriptorIndex points to the appropriate descriptor for the next call to
                     * TryReadFromBuffers.
                     */
                    var nextFlag = TrySetNextIndex();
                    parent.Log(LogLevel.Debug, "Next flag: {0}", nextFlag);
                    if(readLen < len)
                    {
                        if(!nextFlag)
                        {
                            return false;
                        }
                        else
                        {
                            parent.Log(LogLevel.Debug, "Reading next buffer");
                        }
                    }
                }
            }
            if(toRead + currentBufferIdx < Descriptor.Length)
            {
                parent.Log(LogLevel.Debug, "Partial read ({0}/{1}) that will be continued next call", toRead, Descriptor.Length);
                currentBufferIdx += toRead;
            }
            return true;
        }

        public bool TryWriteToBuffers(byte[] data)
        {
            var writtenLen = 0;
            var dataLen = data.Length;
            while(writtenLen < dataLen)
            {
                ReadDescriptorMetadata();
                if(!CanSafelyWriteToBuffer())
                {
                    return false;
                }
                var toWrite = Math.Min(data.Length, Descriptor.Length);
                parent.SystemBus.WriteBytes(data, Descriptor.BufferAddress, (long)toWrite, context: GetCurrentContext());

                writtenLen += toWrite;
                var dataLeft = new byte[data.Length - toWrite];
                Array.Copy(data, toWrite, dataLeft, 0, dataLeft.Length);
                data = dataLeft;

                BytesWritten += Descriptor.Length;
                parent.Log(LogLevel.Debug, "Wrote {0} bytes", toWrite);
                if(!TrySetNextIndex())
                {
                    break;
                }
                if(writtenLen < dataLen)
                {
                    parent.Log(LogLevel.Debug, "Continuing writing in next buffer...");
                }
            }
            return true;
        }

        public void Handle()
        {
            var idx = (ushort)parent.SystemBus.ReadWord(AvailableAddress + (ulong)UsedAndAvailable.Index, context: GetCurrentContext());
            /* Get available requests count. The index given by the driver starts at 0 and increases
             * but as uint16_t, it wraps on overflow.
             * https://docs.oasis-open.org/virtio/virtio/v1.4/virtio-v1.4.html#x1-490006
             */
            var count = (ushort)(idx - AvailableIndexFromDriver);
            if(count > Size)
            {
                parent.Log(LogLevel.Warning, "{0} buffers to handle is greater than virtqueue size {1}", count, Size);
                count = (ushort)Size;
            }
            // Processing all available requests
            // We're using 2 variables: availableIndex, availableIndexFromDriver
            // because we have to compare this value to index field in driver's
            // struct for available descriptors.
            // This field is meant to start at 0, then only increase and wrap around 65535.
            // That's why we have one variable for comparing and the other one for accessing tables.
            // Source: https://docs.oasis-open.org/virtio/virtio/v1.1/csprd01/virtio-v1.1-csprd01.html#x1-5300013
            for(var i = 0; i < count; i++)
            {
                BytesWritten = 0;
                var descriptor = ReadDescriptorFromAvail();
                DescriptorIndex = descriptor.chainFirstIndex;
                currentBufferIdx = 0;

                if(!parent.ProcessChain(this))
                {
                    BytesWritten = 0;
                    return;
                }
                WriteVirtqueueUsed(descriptor.chainFirstIndex, descriptor.noInterruptOnUsed);
                AvailableIndex = (AvailableIndex + 1u) % Size;
                AvailableIndexFromDriver++;
            }
        }

        // Write processed chain to used descriptors table.
        // usedIndex and usedIndexForDriver work analogically
        // to availableIndex and availableIndexFromDevice.
        public void WriteVirtqueueUsed(int chainFirstIndex, bool noInterruptOnUsed)
        {
            var context = GetCurrentContext();
            var ringAddress = UsedAddress + (ulong)UsedAndAvailable.Ring
                    + UsedRingEntrySize * ((ulong)UsedIndex);
            UsedIndex = (ushort)((UsedIndex + 1u) % Size);
            UsedIndexForDriver++;
            parent.SystemBus.WriteWord(UsedAddress + (ulong)UsedAndAvailable.Flags, 0, context: context);
            parent.SystemBus.WriteDoubleWord(ringAddress + (ulong)UsedRing.Index, (uint)chainFirstIndex, context: context);
            parent.SystemBus.WriteDoubleWord(ringAddress + (ulong)UsedRing.Length, (uint)BytesWritten, context: context);
            parent.SystemBus.WriteWord(UsedAddress + (ulong)UsedAndAvailable.Index, (ushort)UsedIndexForDriver, context: context);
            if(!noInterruptOnUsed)
            {
                parent.InterruptUsedBuffer();
            }
        }

        public bool TrySetNextIndex()
        {
            if((Descriptor.Flags & (ushort)DescriptorFlags.Next) != 0)
            {
                DescriptorIndex = Descriptor.Next;
                return true;
            }
            return false;
        }

        public void ReadDescriptorMetadata()
        {
            parent.Log(LogLevel.Debug, "Reading desc meta, queueIndex: {0}, descIndex: {1}", ArrayIndex, DescriptorIndex);
            var descriptorAddress = DescTableAddress + DescriptorSize * (ulong)DescriptorIndex;
            var scanBytes = parent.SystemBus.ReadBytes(descriptorAddress, DescriptorSizeOffset, context: GetCurrentContext());
            Descriptor = Packet.Decode<DescriptorMetadata>(scanBytes);
            parent.Log(LogLevel.Debug, "Processing buffer of addr: {0}, next: {1}, length: {2}, flags: {3}", Descriptor.BufferAddress, Descriptor.Next, Descriptor.Length, Descriptor.Flags);
        }

        public ulong Size { get; set; }
        /// Guest physical address of the descriptor table.
        public ulong DescTableAddress { get; set; }
        /// Guest physical address of the available ring.
        public ulong AvailableAddress { get; set; }
        /// Guest physical address of the used ring.
        public ulong UsedAddress { get; set; }

        public int DescriptorIndex { get; set; }

        public ulong AvailableIndex { get; set; }

        public ulong AvailableIndexFromDriver { get; set; }

        public ulong UsedIndex { get; set; }

        public ulong UsedIndexForDriver { get; set; }

        public bool IsReady { get; set; }

        public bool IsReset { get; set; }

        public DescriptorMetadata Descriptor { get; set; }

        public int BytesWritten { get; set; }

        public readonly uint MaxSize;
        // The index this queue has in its parents index
        public readonly ulong ArrayIndex;

        public const uint AvailableRingEntrySize = 0x2;
        public const uint UsedRingEntrySize = 0x8;
        public const uint DescriptorSize = 0x10;
        public const uint QueueMaxSize = 1 << 15;
        public const uint MaxBufferSize = 1 << 20;

        private bool CanSafelyWriteToBuffer()
        {
            if((Descriptor.Flags & (ushort)DescriptorFlags.Write) == 0)
            {
                parent.Log(LogLevel.Error, "IO Error: Trying to write to device-read buffer. Descriptor info: index: {0}, Address: {1}, Flags: {2}", DescriptorIndex, Descriptor.BufferAddress, Descriptor.Flags);
                return false;
            }
            return true;
        }

        // Reads descriptor entry index and interrupt flag from available ring
        private (int chainFirstIndex, bool noInterruptOnUsed) ReadDescriptorFromAvail()
        {
            var context = GetCurrentContext();
            var flag = parent.SystemBus.ReadWord(AvailableAddress + (ulong)UsedAndAvailable.Flags, context: context);
            var noInterruptOnUsed = (flag == (ushort)UsedAndAvailableFlags.NoNotify);
            var chainFirstIndex = (int)parent.SystemBus.ReadWord(AvailableAddress +
                (ulong)UsedAndAvailable.Ring + AvailableRingEntrySize * (ulong)AvailableIndex, context: context);
            DescriptorIndex = chainFirstIndex;
            parent.Log(LogLevel.Debug, "Chain starting at index {0}", chainFirstIndex);

            return (chainFirstIndex, noInterruptOnUsed);
        }

        // Returns null if no context was found; then only global peripherals will be accessible by DMA
        private ICPU GetCurrentContext()
        {
            if(!parent.SystemBus.TryGetCurrentCPU(out var cpu))
            {
                return null;
            }
            return cpu;
        }

        private int currentBufferIdx = 0;
        private readonly VirtIO parent;
        private const int DescriptorSizeOffset = 0x12;

        [LeastSignificantByteFirst]
        public struct DescriptorMetadata
        {
            [PacketField, Width(bits: 64)]
            public ulong BufferAddress;
            [PacketField, Offset(doubleWords: 2), Width(bits: 32)]
            public int Length;
            [PacketField, Offset(doubleWords: 3), Width(bits: 16)]
            public ushort Flags;
            [PacketField, Offset(doubleWords: 3, bits: 16), Width(bits: 16)]
            public ushort Next;
        }

        // Used and Available have the same structure. The main difference is type of elements used in ring arrays.
        // In Available it's only a 16bit number. In Used it's a structure described in UsedRing enum.
        public enum UsedAndAvailable
        {
            Flags = 0x0,
            Index = 0x2,
            Ring = 0x4,
        }

        public enum UsedRing
        {
            Index = 0x0,
            Length = 0x4,
        }

        [Flags]
        public enum DescriptorFlags : ushort
        {
            Next = 1 << 0,
            Write = 1 << 1,
            Indirect = 1 << 2,
        }

        [Flags]
        public enum UsedAndAvailableFlags : ushort
        {
            NoNotify = 1 << 0,
        }
    }
}
