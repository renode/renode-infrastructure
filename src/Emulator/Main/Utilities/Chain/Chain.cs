//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//

using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Antmicro.Renode.Utilities.Chain;

#nullable enable

public interface IChainAwaiting
{
    bool IsOperationCancelledThrown { set; }
}

public interface IChainAwaiter : INotifyCompletion
{
    Action Start();

    IChainAwaiting? Awaiting { set; }
}

public class ChainAwaiter<T> : IChainAwaiter
{
    public ChainAwaiter(Chain<T> chain)
    {
        this.chain = chain;
    }

    public Action Start() => chain.Invoke(ChainCallback);

    public T GetResult()
    {
        if(cancelled)
        {
            if(Awaiting != null)
            {
                Awaiting.IsOperationCancelledThrown = true;
            }
            throw new OperationCanceledException();
        }
        return result!;
    }

    public void OnCompleted(Action completion)
    {
        Completed += completion;
    }

    public bool IsCompleted => false;

    public IChainAwaiting? Awaiting { set; private get; }

    private void ChainCallback(T? result, bool cancelled)
    {
        this.result = result;
        this.cancelled = cancelled;
        Completed?.Invoke();
    }

    private event Action? Completed;

    private T? result;
    private bool cancelled;

    private readonly Chain<T> chain;
}

/// <summary>
/// <para>
///   The serialisable, cancellable, and `await`able asynchrony primitive.
/// </para>
/// <para><![CDATA[
///   A `Chain<T>` is simply a delegate of type `Func<Action<T?, bool>, Action>`, wrapped in a struct for technical reasons.
/// ]]></para>
/// <para>
///   The `Chain` function takes a callback, which is called when the asynchronous operation resolves.
/// </para>
/// <para>
///   The callback is invoked with two arguments - the return value, and the cancellation state.
///   The return value is initialised (and can thus be safely `value!`ed) if the cancellation state is false.
///   If the cancellation state is true, the return value is simply the `default` value.
/// </para>
/// <para>
///   The `Chain` function returns a cancel function.
///   After the cancel function is called, the callback may be called with the cancellation state set to true.
///   The callback is guaranteed to be called with a `false` cancellation state if the cancel function was not called.
/// </para>
/// <para>
///   The cancel function can be called multiple times.
///   It is guaranteed to work until resources associated with the asynchronous operation are disposed.
/// </para>
/// <para>
///   Resources associated with the asynchronous operation must not be disposed until the callback is called.
///   <see cref="CancelSet"/> can be used to manage disposal of running asynchronous operations.
/// </para>
/// </summary>
/// <remarks>
/// <para>
///   One common pattern is for methods to accept arguments and return a
///  `Chain`-wrapped lambda which executes the method logic
/// </para>
/// <![CDATA[
/// <code>
///   Chain<int> Add(int a, int b)
///   {
///       return new(callback =>
///       {
///           callback(a + b, false);
///           return () => { };
///       });
///   }
/// </code>
/// ]]>
/// </remarks>
[AsyncMethodBuilder(typeof(ChainBuilder<>))]
public struct Chain<T>
{
    public Chain(Func<Action<T?, bool>, Action> invoke)
    {
        this.Invoke = invoke;
    }

    public Func<Action<T?, bool>, Action> Invoke { get; }

    public ChainAwaiter<T> GetAwaiter() => new(this);
}

/// <summary><see craf="Chain&lt;T&gt;"/> without a return value (or rather, with an implied <see cref="ValueTuple"/> return value). See the generic type for details.</summary>
[AsyncMethodBuilder(typeof(ChainBuilder))]
public struct Chain
{
    public static implicit operator Chain<ValueTuple>(Chain chain)
    {
        // Add the implicit `ValueTuple` by constructing it
        return new(cb => chain.Invoke(cancelled => cb(new(), cancelled)));
    }

    public static implicit operator Chain(Chain<ValueTuple> chain)
    {
        // Remove the implicit `ValueTuple` by just not using it.
        return new(cb => chain.Invoke((_, cancelled) => cb(cancelled)));
    }

    public Chain(Func<Action<bool>, Action> invoke)
    {
        this.Invoke = invoke;
    }

    public Func<Action<bool>, Action> Invoke { get; }

    public ChainAwaiter<ValueTuple> GetAwaiter() => new(this);
}

public class ChainBuilder<T> : IChainAwaiting
{
    public static ChainBuilder<T> Create() => new();

    public void Start<TStateMachine>(ref TStateMachine stateMachine)
        where TStateMachine : IAsyncStateMachine
    {
        this.stateMachine = stateMachine;
    }

    // This method isn't called for `class` builders. Roslyn requires it to be present anyway
    public void SetStateMachine(IAsyncStateMachine stateMachine) => throw new NotImplementedException();

    public void SetException(Exception exception)
    {
        // We keep track of `IsOperationCancelledThrown` to make sure this is an
        // exception thrown by us, and not by a random function which happened
        // to throw a cancellation exception
        if(exception is OperationCanceledException && IsOperationCancelledThrown)
        {
            callback!(default, true);
            return;
        }
        throw new NotSupportedException("An async `Chain` method must not throw exceptions", exception);
    }

    public void SetResult(T result) => callback!(result, false);

    public void AwaitOnCompleted<TAwaiter, TStateMachine>(
            ref TAwaiter awaiter, ref TStateMachine _)
            where TAwaiter : INotifyCompletion
            where TStateMachine : IAsyncStateMachine
    {
        if(awaiter is not IChainAwaiter chain)
        {
            throw new NotImplementedException();
        }
        if(cancelled.Value)
        {
            IsOperationCancelledThrown = true;
            throw new OperationCanceledException();
        }

        var notReadyToAdvance = new AtomicFlag();
        var onCompleted = () =>
        {
            // This guarantees the actual logic is only executed when the
            // `Chain` has called back and `AwaitOnCompleted` finished its
            // initialisation
            if(notReadyToAdvance.TrySet())
            {
                return;
            }
            // This assignment has to go before the deferral check, otherwise
            // `Cancel` can be called between the `if` and the assignment,
            // and here we're advancing the state machine while the old cancel
            // function will be called in `Cancel`
            currentCancel = null;
            if(cancelled.Value && cancelCallWillAdvanceStateMachine.TrySet())
            {
                return;
            }
            stateMachine!.MoveNext();
        };

        chain.Awaiting = this;
        chain.OnCompleted(onCompleted);

        var cancel = chain.Start();

        if(Interlocked.Exchange(ref currentCancel, cancel) == DeferCancelToAwaitOnCompletedSentinel)
        {
            cancel();
            // `Cancel` deferred to us, so it won't be able to advance the
            // state machine after the cancel. Pretend it finished first so that
            // `onCompleted` won't defer to `Cancel` which deferred to us
            cancelCallWillAdvanceStateMachine.Value = true;
        }
        onCompleted();
    }

    // IDE0060 is "Remove unused parameter". Making the parameters `_`/`__` doesn't remove it
#pragma warning disable IDE0060
    // We don't support `await`ing on any types that implement
    // `ICriticalNotifyCompletion` (which is that this method is for)
    public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(
        ref TAwaiter awaiter, ref TStateMachine stateMachine)
        => new NotImplementedException();
#pragma warning restore IDE0060

    public bool IsOperationCancelledThrown { private get; set; }

    public Chain<T> Task => new(Invoke);

    private static void DeferCancelToAwaitOnCompletedSentinel()
    { }

    private Action Invoke(Action<T?, bool> callback)
    {
        this.callback = callback;
        stateMachine!.MoveNext();
        return Cancel;
    }

    private void Cancel()
    {
        if(!cancelled.TrySet())
        {
            return;
        }
        var cancel = Interlocked.CompareExchange(ref currentCancel, DeferCancelToAwaitOnCompletedSentinel, null);
        if(cancel == null)
        {
            // The cofunction is either advancing the state machine, or
            // the next `Chain` is being started. In either case we're
            // deferring to `AwaitOnCompleted`: the former case is handled
            // by `if(cancelled.Value)`, the latter by the `currentCancel`
            // exchange.
            return;
        }
        cancel();
        if(!cancelCallWillAdvanceStateMachine.TrySet())
        {
            stateMachine!.MoveNext();
        }
    }

    private Action<T?, bool>? callback;

    private IAsyncStateMachine? stateMachine;

    private AtomicFlag cancelled;
    private AtomicFlag cancelCallWillAdvanceStateMachine;

    private volatile Action? currentCancel;
}

public class ChainBuilder : ChainBuilder<ValueTuple>
{
    public static new ChainBuilder Create() => new();

    // The magic async builder class doesn't support inheritance. It needs the final class specifically to have all of the methods.
    public new void Start<TStateMachine>(ref TStateMachine stateMachine)
        where TStateMachine : IAsyncStateMachine
        => base.Start(ref stateMachine);

    public new void SetStateMachine(IAsyncStateMachine stateMachine) => base.SetStateMachine(stateMachine);

    public new void SetException(Exception exception) => base.SetException(exception);

    public void SetResult() => base.SetResult(new());

    public new void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion
        where TStateMachine : IAsyncStateMachine
        => base.AwaitOnCompleted(ref awaiter, ref stateMachine);

    public new void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        => base.AwaitUnsafeOnCompleted(ref awaiter, ref stateMachine);

    public new Chain Task => base.Task;
}

