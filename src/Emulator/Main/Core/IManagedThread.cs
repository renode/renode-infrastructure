//
// Copyright (c) 2010-2026 Antmicro
// Copyright (c) 2011-2015 Realtime Embedded
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Core
{
    public interface IManagedThread : ISimpleManagedThread
    {
        void Restart();

        ulong Frequency { get; set; }

        TimeInterval Period { get; set; }
    }
}
