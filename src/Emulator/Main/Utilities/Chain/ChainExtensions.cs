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

public static class ChainExtensions
{
    // NOTE: We need to have separate methods for `Chain` and `Chain<T>` because
    // C# doesn't try to do any convertions (including implicit ones) when
    // checking for extension methods (also for convenience in the case for
    // `Select`s so that the consumer doesn't need to return `ValueTuple`s)

    /// <summary>Maps the result and cancellation state of the <see cref="Chain"/></summary>
    public static Chain<B> SelectWhole<A, B>(this Chain<A> chain, Func<A?, bool, (B?, bool)> map)
    {
        return new(callback => chain.Invoke((a, cancelled) =>
        {
            var (b, bCancelled) = map(a, cancelled);
            callback(b, bCancelled);
        }));
    }

    /// <summary>Maps the result and cancellation state of the <see cref="Chain"/></summary>
    public static Chain<B> SelectWhole<B>(this Chain chain, Func<bool, (B?, bool)> map)
    {
        return ((Chain<ValueTuple>)chain)
            .SelectWhole((_, cancelled) => map(cancelled));
    }

    /// <summary>Maps the result and cancellation state of the <see cref="Chain"/></summary>
    public static Chain SelectWhole<A>(this Chain<A> chain, Func<A?, bool, bool> map)
    {
        return chain.SelectWhole((a, cancelled) => (new ValueTuple(), map(a, cancelled)));
    }

    /// <summary>Maps the result and cancellation state of the <see cref="Chain"/></summary>
    public static Chain SelectWhole(this Chain chain, Func<bool, bool> map)
    {
        return ((Chain<ValueTuple>)chain)
            .SelectWhole((_, cancelled) => map(cancelled));
    }

    /// <summary>Maps the result of the <see cref="Chain"/> if the operation succeeded</summary>
    public static Chain<B> Select<A, B>(this Chain<A> chain, Func<A, B> map)
    {
        return chain.SelectWhole(
            (a, cancelled) => (cancelled ? default : map(a!), cancelled)
        );
    }

    /// <summary>Maps the result of the <see cref="Chain"/> if the operation succeeded</summary>
    public static Chain<B> Select<B>(this Chain chain, Func<B> map)
    {
        return ((Chain<ValueTuple>)chain).Select(_ => map());
    }

    /// <summary>Maps the result of the <see cref="Chain"/> if the operation succeeded</summary>
    public static Chain Select<A>(this Chain<A> chain, Action<A> map)
    {
        return chain.Select(a =>
        {
            map(a);
            return new ValueTuple();
        });
    }

    /// <summary>Maps the result of the <see cref="Chain"/> if the operation succeeded</summary>
    public static Chain Select(this Chain chain, Action map)
    {
        return ((Chain<ValueTuple>)chain).Select(_ => map());
    }

    public static T Block<T>(this Chain<T> chain, CancellationToken token = default)
    {
        using var finishEvent = new ManualResetEventSlim();

        var cancelled = false;
        T? result = default;

        var cancel = chain.Invoke((innerResult, innerCancelled) =>
        {
            result = innerResult;
            cancelled = innerCancelled;
            finishEvent.Set();
        });

        using(token.Register(cancel))
        {
            finishEvent.Wait();
        }

        if(cancelled)
        {
            throw new OperationCanceledException();
        }

        return result!;
    }

    public static void Block(this Chain chain, CancellationToken token = default) => Block((Chain<ValueTuple>)chain, token);

    public static (Action, Chain<(T?, bool)>) Try<T>(this Chain<T> chain)
    {
        var subChainCancelAttempted = false;
        Action? subCancel = null;

        var cancelSubChain = () =>
        {
            Volatile.Write(ref subChainCancelAttempted, true);
            Volatile.Read(ref subCancel)?.Invoke();
        };

        return (cancelSubChain, new(callback =>
        {
            var superChainCancelled = false;
            Volatile.Write(ref subCancel, chain.Invoke((value, cancelled) =>
            {
                if(!cancelled)
                {
                    callback((value, false), false);
                    return;
                }
                if(Volatile.Read(ref superChainCancelled))
                {
                    callback(default, true);
                    return;
                }
                callback((default, true), false);
            }));
            if(Volatile.Read(ref subChainCancelAttempted))
            {
                subCancel!();
            }
            return () =>
            {
                Volatile.Write(ref superChainCancelled, true);
                subCancel!();
            };
        }));
    }

    public static (Action, Chain<bool>) Try(this Chain chain)
    {
        var (subCancel, subChain) = ((Chain<ValueTuple>)chain).Try();
        return (subCancel, subChain.Select(subResult => subResult switch
        {
            (_, var cancelled) => cancelled
        }));
    }
}
