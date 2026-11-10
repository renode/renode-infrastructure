//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using System;
using System.Collections.Generic;

#nullable enable

namespace Antmicro.Renode.Utilities.Chain;

public class ChainLock
{
    public Chain Lock()
    {
        return new(callback =>
        {
            var immediateCallback = false;
            lock(listLock)
            {
                if(!locked)
                {
                    locked = true;
                    immediateCallback = true;
                }
                else
                {
                    waiters.AddLast(callback);
                }
            }
            if(immediateCallback)
            {
                callback(false);
                return () => { };
            }
            return () =>
            {
                bool cancelled;
                lock(listLock)
                {
                    cancelled = waiters.Remove(callback);
                }
                if(cancelled)
                {
                    callback(true);
                }
            };
        });
    }

    public Chain<Scope> LockScope()
    {
        return Lock().Select(() => new Scope { Lock = this });
    }

    public void Unlock()
    {
        Action<bool>? callback;
        lock(listLock)
        {
            if(!waiters.TryRemoveFirst(out callback))
            {
                locked = false;
            }
        }
        callback?.Invoke(false);
    }

    private bool locked;
    private readonly object listLock = new();
    private readonly LinkedList<Action<bool>> waiters = new();

    public struct Scope : IDisposable
    {
        public void Dispose()
        {
            Lock.Unlock();
        }

        public ChainLock Lock { set; private get; }
    }
}
