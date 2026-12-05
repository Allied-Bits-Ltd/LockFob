// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

#if NET
using System.Threading.Tasks.Sources;
#endif

namespace LockFob.Internal;

/// <summary>Why a pending wait is being abandoned.</summary>
internal enum AbortReason
{
    Canceled,
    TimedOut,
}

/// <summary>
/// Intrusive doubly-linked-list links. Lets one <see cref="WaiterQueue{TNode}"/> hold waiters of
/// different handle types (e.g. reader and writer waiters of a reader/writer lock).
/// </summary>
internal interface IWaiterNode
{
    IWaiterNode? Prev { get; set; }

    IWaiterNode? Next { get; set; }

    bool IsQueued { get; set; }
}

/// <summary>Takes back waiters whose use has ended (see <see cref="Waiter{T}"/>, "Pooling").</summary>
/// <typeparam name="TWaiter">The waiter type.</typeparam>
internal interface IWaiterPool<in TWaiter>
{
    void Return(TWaiter waiter);
}

/// <summary>
/// A pending acquisition. Its result is observed through <see cref="ValueTask"/>; continuations never run inline on
/// the releasing thread.
/// </summary>
/// <remarks>
/// <para>Completion: exactly one party completes a waiter, whoever removes it from its owner's queue under the
/// owner's lock (a grant, a cancellation, a timeout, or an abandoned upgrade). The <c>TrySet*</c> methods are
/// nevertheless idempotent: the first call wins.</para>
/// <para>Pooling (.NET only; netstandard2.0 completes a <see cref="TaskCompletionSource{TResult}"/> and never
/// pools): an owner may set <c>Pool</c> and reuse waiters. A waiter goes back to its pool only when both of
/// its parties are finished with it: the consumer (who called <c>GetResult</c> exactly once) and the completer
/// (who calls <see cref="CompleterDone"/> after its last access, i.e. after disarming). Until then nothing can
/// reuse it. A waiter is never pooled again (<em>poisoned</em>) when something else may still touch it after
/// both parties are done: a timeout timer (its callback can be in flight after <c>Dispose</c>), a cancellation
/// callback that had already started when it was unregistered, a failed arming, or a blocking wait. Reuse
/// resets the waiter, which invalidates every <see cref="System.Threading.Tasks.ValueTask{TResult}"/> handed
/// out for an earlier use: <c>GetResult</c> through such a stale handle throws <see cref="InvalidOperationException"/>
/// instead of returning another acquisition's result, as does a second <c>GetResult</c> through the same handle.</para>
/// </remarks>
internal abstract class Waiter<T> : IWaiterNode
#if NET
    , IValueTaskSource<T>
#endif
{
    /// <summary>
    /// True once <see cref="WaitArming.Arm{T}"/> observed the waiter still queued. Written only under
    /// the owner's lock; whoever later removes the waiter (also under that lock) and sees
    /// <c>Armed == true</c> must call <see cref="WaitArming.Disarm{T}"/> exactly once.
    /// </summary>
    internal bool Armed;

    /// <summary>The token the wait observes (used e.g. for <c>TrySetCanceled(Token)</c>).</summary>
    internal CancellationToken Token;

    /// <summary>Whether a timeout faults the task (true) or completes it with a "not acquired" result (false).</summary>
    internal bool ThrowOnTimeout;

    internal CancellationTokenRegistration Registration;

    internal ITimer? Timer;

#if NET
    private ManualResetValueTaskSourceCore<T> _core;

    // 0 until the first TrySet* call wins.
    private int _completed;

    // Parties still using the waiter (consumer and completer); the one that brings it to 0 returns it to the pool.
    private int _parties = 2;

    // 1 once GetResult ran for the current use.
    private int _consumed;

    private volatile bool _poisoned;

    private Task<T>? _task;

    protected Waiter()
    {
        _core.RunContinuationsAsynchronously = true;
    }

    /// <summary>Where the waiter goes when both parties are done with it; null means never pooled.</summary>
    internal IWaiterPool<Waiter<T>>? Pool { get; set; }

    /// <summary>The awaitable for the current use. Hand out once per use.</summary>
    internal ValueTask<T> ValueTask => new(this, _core.Version);

    /// <summary>
    /// The current use as a <see cref="Task{TResult}"/> (created once, on first access; this counts as the consumer
    /// reading the result). For cleanup paths and tests; not used on the hot path.
    /// </summary>
    internal Task<T> Task => _task ??= ValueTask.AsTask();
#else
    private readonly TaskCompletionSource<T> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected Waiter()
    {
    }

    /// <summary>The awaitable for this wait.</summary>
    internal ValueTask<T> ValueTask => new(_tcs.Task);

    /// <summary>The wait as a <see cref="Task{TResult}"/>.</summary>
    internal Task<T> Task => _tcs.Task;
#endif

    // IWaiterNode members: owned by WaiterQueue, mutated only under the owner's SyncLock.
    public IWaiterNode? Prev { get; set; }

    public IWaiterNode? Next { get; set; }

    public bool IsQueued { get; set; }

    /// <summary>
    /// Abandons the wait. Called never under the owner's lock. The implementation takes the owner's
    /// lock, removes the waiter if still queued, and — only if it removed it — completes the task and then calls
    /// <see cref="WaitArming.Disarm{T}"/> (when <see cref="Armed"/> was set), passing
    /// <paramref name="fromCancellationCallback"/> through unchanged (complete before disarm: ruling R9), and
    /// finally <see cref="CompleterDone"/>. It may be invoked after the waiter was already granted or removed; it
    /// must then do nothing.
    /// </summary>
    /// <param name="reason">Why the wait is abandoned.</param>
    /// <param name="fromCancellationCallback">
    /// Who is calling: <c>true</c> only from the waiter's own cancellation-token callback (registered
    /// by <see cref="WaitArming.Arm{T}"/>, which passes <c>(Canceled, true)</c>); the timeout timer
    /// passes <c>(TimedOut, false)</c>; any other caller passes <c>false</c>. Never derive it from
    /// <paramref name="reason"/>.
    /// </param>
    internal abstract void Abort(AbortReason reason, bool fromCancellationCallback);

    /// <summary>
    /// Clears what a derived waiter keeps per use (a key entry, a parent scope) before the waiter goes back to its
    /// pool, so an idle waiter keeps nothing of an earlier acquisition reachable.
    /// </summary>
    protected virtual void ResetForReuse()
    {
    }

#if NET
    internal bool TrySetResult(T result)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
        {
            return false;
        }

        _core.SetResult(result);
        return true;
    }

    // TaskCanceledException, as a cancelled TaskCompletionSource task threw: callers may match the exact type.
    internal bool TrySetCanceled(CancellationToken cancellationToken) =>
        TrySetException(new TaskCanceledException(null, null, cancellationToken));

    internal bool TrySetException(Exception exception)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
        {
            return false;
        }

        _core.SetException(exception);
        return true;
    }

    /// <summary>Marks the waiter as never to be pooled again (see type remarks).</summary>
    internal void Poison() => _poisoned = true;

    /// <summary>
    /// Called by the party that completed the waiter, after its last access to it (after disarming).
    /// </summary>
    internal void CompleterDone() => PartyDone();

    T IValueTaskSource<T>.GetResult(short token)
    {
        // Throws InvalidOperationException for a handle of an earlier use (the version moved on at reset).
        if (_core.GetStatus(token) == ValueTaskSourceStatus.Pending)
        {
            BlockUntilCompleted(token);
        }

        if (Interlocked.Exchange(ref _consumed, 1) != 0)
        {
            throw new InvalidOperationException("The result of this lock acquisition was already read.");
        }

        try
        {
            return _core.GetResult(token);
        }
        finally
        {
            PartyDone();
        }
    }

    ValueTaskSourceStatus IValueTaskSource<T>.GetStatus(short token) => _core.GetStatus(token);

    void IValueTaskSource<T>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);

    /// <summary>
    /// Synchronous wait on a pending acquisition (<c>.Result</c> or <c>GetAwaiter().GetResult()</c> on the
    /// <see cref="System.Threading.Tasks.ValueTask{TResult}"/>), which a Task-backed waiter allowed. Rare; the waiter
    /// is not pooled again.
    /// </summary>
    private void BlockUntilCompleted(short token)
    {
        Poison();
        using var done = new ManualResetEventSlim(false);
        _core.OnCompleted(static s => ((ManualResetEventSlim)s!).Set(), done, token, ValueTaskSourceOnCompletedFlags.None);
        done.Wait();
    }

    private void PartyDone()
    {
        if (Interlocked.Decrement(ref _parties) != 0)
        {
            return;
        }

        var pool = Pool;
        if (pool is null || _poisoned)
        {
            return;
        }

        // Both parties are done and nothing else can reach the waiter: reset it for the next use. Reset moves the
        // version on, so handles of this use become invalid.
        Armed = false;
        Token = default;
        ThrowOnTimeout = false;
        Registration = default;
        Timer = null;
        Prev = null;
        Next = null;
        IsQueued = false;
        _task = null;
        _core.Reset();
        _completed = 0;
        _consumed = 0;
        ResetForReuse();
        Volatile.Write(ref _parties, 2);
        pool.Return(this);
    }
#else
    internal bool TrySetResult(T result) => _tcs.TrySetResult(result);

    internal bool TrySetCanceled(CancellationToken cancellationToken) => _tcs.TrySetCanceled(cancellationToken);

    internal bool TrySetException(Exception exception) => _tcs.TrySetException(exception);

#pragma warning disable CA1822 // Same shape as the .NET members; nothing to do without pooling.
    internal void Poison()
    {
    }

    internal void CompleterDone()
    {
    }
#pragma warning restore CA1822
#endif
}
