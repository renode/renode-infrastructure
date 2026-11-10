//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using System;
using System.Collections.Concurrent;
using System.Threading;

using Antmicro.Renode.Utilities.Chain;

#nullable enable

/// <summary>This class manages cancellation of long-running operations, inlcuding `Chain`s.</summary>
public class CancelSet
{
    /// <summary>
    /// Adds an operation item.
    /// The cancel function should make the operation finish as fast as possible.
    /// The returned function must be called when the operation finishes in any way.
    /// </summary>
    public Action Add(Action cancel)
    {
        Interlocked.Increment(ref items);
        cancelFunctions[cancel] = new();
        return () =>
        {
            cancelFunctions.TryRemove(cancel, out var _);
            FinishItem();
        };
    }

    /// <summary>
    /// Adds a `Chain` operation item.
    /// The operation is registered when the returned `Chain` is invoked.
    /// </summary>
    public Chain<T> Add<T>(Chain<T> cont)
    {
        return new(callback =>
        {
            var addLock = new object();
            var finished = false;
            Action? finishOp = null;

            var cancel = cont.Invoke((value, cancelled) =>
            {
                lock(addLock)
                {
                    finished = true;
                    finishOp?.Invoke();
                }
                callback(value, cancelled);
            });

            lock(addLock)
            {
                if(!finished)
                {
                    finishOp = Add(cancel);
                }
            }
            return cancel;
        });
    }

    public Chain Add(Chain cont) => Add((Chain<ValueTuple>)cont);

    /// <summary>
    /// Cancels all running operations.
    /// Blocks until all operations finish.
    /// </summary>
    public async Chain Cancel()
    {
        zeroItemsEvent.Reset();
        foreach(var (cancel, _) in cancelFunctions)
        {
            cancel();
        }
        if(items != 0)
        {
            await zeroItemsEvent.Wait();
        }
    }

    private void FinishItem()
    {
        if(Interlocked.Decrement(ref items) == 0)
        {
            zeroItemsEvent.Set();
        }
    }

    private volatile int items = 0;

    private readonly ConcurrentDictionary<Action, ValueTuple> cancelFunctions = new();
    private readonly ChainManualResetEvent zeroItemsEvent = new();
}
