//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System.Threading;

namespace Antmicro.Renode.Utilities;

// Hack for `bool` not being supported in `Interlocked.CompareExchange`
public struct AtomicFlag
{
    public bool Value
    {
        get => innerValue != 0;
        set => innerValue = value ? 1 : 0;
    }

    public bool TrySet() => Interlocked.CompareExchange(ref innerValue, 1, 0) == 0;

    public bool TryClear() => Interlocked.CompareExchange(ref innerValue, 0, 1) != 0;

    public bool Exchange(bool newValue) => Interlocked.Exchange(ref innerValue, newValue ? 1 : 0) != 0;

    private volatile int innerValue;
}
