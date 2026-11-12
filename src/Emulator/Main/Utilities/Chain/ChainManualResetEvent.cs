//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using System;
using System.Threading;

namespace Antmicro.Renode.Utilities.Chain;

#nullable enable

public class ChainManualResetEvent
{
    public void Set()
    {
        var callback = Interlocked.Exchange(ref this.callback, EventActiveSentinel);
        callback?.Invoke(false);
    }

    public void Reset()
    {
        Interlocked.CompareExchange(ref this.callback, null, EventActiveSentinel);
    }

    /// <remarks>Only one `Wait` chain may run at a time</remarks>
    public Chain Wait()
    {
        return new(callback =>
        {
            var oldCallback = Interlocked.Exchange(ref this.callback, callback);
            if(oldCallback == null)
            {
                // Event was not already set, compare-exchange added the waiter, we're waiting now
                return Cancel;
            }
            if(oldCallback != EventActiveSentinel)
            {
                // Caller violated the contract, we have multiple waiters now
                throw new InvalidOperationException($"Only one {nameof(Wait)} {nameof(Chain)} may run at a time");
            }
            // Looks like the event is already active. Try to get the callback
            // back so that we can invoke it immediately. We can fail if there
            // was a `Set` between the two exchanges, in which case the `Set`
            // already called the callback, so we don't need to do anything.
            oldCallback = Interlocked.CompareExchange(ref this.callback, EventActiveSentinel, callback);
            if(oldCallback != callback)
            {
                // Already invoked by `Set`
                return () => { };
            }
            // Not invoked yet, do it ourselves
            callback(false);
            return () => { };
        });
    }

    private static void EventActiveSentinel(bool __)
    { }

    private void Cancel()
    {
        var callback = Interlocked.Exchange(ref this.callback, null);
        callback?.Invoke(true);
    }

    private volatile Action<bool>? callback;
}

