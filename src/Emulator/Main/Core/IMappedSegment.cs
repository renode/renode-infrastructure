//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2011-2015 Realtime Embedded
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;

namespace Antmicro.Renode.Core
{
    [Flags]
    public enum MappedAccess : uint
    {
        KeepPrevious = 0b00,
        Read = 0b01,            // Must match `PAGE_READ` in tlib
        Write = 0b10,           // Must match `PAGE_WRITE` in tlib
        All = Read | Write,
    }

    public interface IMappedSegment
    {
        IntPtr Pointer { get; }

        ulong StartingOffset { get; }

        ulong Size { get; }

        MappedAccess MappedAccess { get; }

        void Touch();
    }

    public static class IMappedSegmentExtensions
    {
        public static Range GetRange(this IMappedSegment segment)
        {
            return new Range(segment.StartingOffset, segment.Size);
        }
    }
}
