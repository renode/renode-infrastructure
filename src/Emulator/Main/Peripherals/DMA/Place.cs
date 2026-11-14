//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2011-2015 Realtime Embedded
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.DMA
{
    // A struct, as two places are created for every DMA request
    public readonly struct Place
    {
        public Place(byte[] array, int startIndex)
        {
            Address = null;
            Array = array;
            StartIndex = startIndex;
        }

        public Place(ulong address)
        {
            Address = address;
            Array = null;
            StartIndex = null;
        }

        public override string ToString()
        {
            return Address.HasValue ? $"0x{Address:X}" : $"{{{Misc.PrettyPrintCollectionHex(Array)}, start: {StartIndex}}}";
        }

        public ulong? Address { get; }

        public byte[] Array { get; }

        public int? StartIndex { get; }

        public static implicit operator Place(ulong address)
        {
            return new Place(address);
        }
    }
}

