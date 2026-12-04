// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using LockFob.Internal;

namespace LockFob;

/// <summary>
/// A non-reentrant, first-in-first-out asynchronous mutual-exclusion lock.
/// </summary>
/// <remarks>
/// <para>Waiters are granted the lock strictly in arrival order. When the holder releases while waiters are
/// queued, ownership is handed directly to the oldest waiter, so the lock never appears free in between and
/// a newcomer cannot barge ahead (<see cref="TryLock"/> fails while waiters are queued).</para>
/// <para>Continuations of granted waits always run asynchronously; they never run inline on the thread
/// that releases the lock, and they run in the execution context captured by the awaiting code.</para>
/// <para>The lock is not reentrant and has no notion of owning thread or flow: a holder that calls
/// <see cref="LockAsync(CancellationToken)"/> again and awaits the result waits for itself and never
/// completes. A <see cref="Releaser"/> may be disposed on any thread.</para>
/// </remarks>
/// <example>
/// <para>Protect a critical section; the <see langword="using"/> statement disposes the releaser, which
/// releases the lock (or hands it to the oldest waiter):</para>
/// <code language="csharp">
/// var mutex = new AsyncLock();
///
/// using (await mutex.LockAsync(cancellationToken))
/// {
///     // critical section: one holder at a time, waiters are granted in arrival order
/// }
/// </code>
/// <para>Give up after a bounded wait without an exception:</para>
/// <code language="csharp">
/// using var attempt = await mutex.TryLockAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
/// if (!attempt.IsAcquired)
/// {
///     return;
/// }
/// </code>
/// </example>
public sealed class AsyncLock
{
    // Bit 0 of _word: held. Bit 1: waiters are queued. Bits 2..63: the token (sequence number) of the latest
    // acquisition, which is the current holder's token while held. Tokens are monotonic and never 0.
    private const long HeldBit = 1;
    private const long WaitersBit = 2;

    // Only Sync and Queue are used: the holder lives in _word.
    private readonly MutexState<Releaser> _state = new();
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// The lock's state word (held bit, waiters bit, holder token). Lock-free fast paths: an acquisition of a free
    /// lock with no waiters (one compare-and-swap) and a release by the holder when no waiters are queued (one
    /// compare-and-swap). Everything else (queuing, hand-off, removing a waiter) runs under <c>_state.Sync</c>.
    /// While <see cref="WaitersBit"/> is set no fast path can succeed (both require it clear), so only code holding
    /// <c>_state.Sync</c> changes the word; it is set (under the lock) only while the lock is held and cleared when
    /// the last waiter leaves the queue. A release hands off to the oldest waiter, so the lock is never free while
    /// waiters are queued and nobody barges past them.
    /// </summary>
    private long _word;

#if NET
    // Idle waiters for reuse (.NET only), created by the first wait that has to queue.
    private WaiterPool<LockWaiter, Releaser>? _pool;
#endif

    /// <summary>Creates a lock that uses <see cref="TimeProvider.System"/> for timeouts.</summary>
    public AsyncLock()
        : this(TimeProvider.System)
    {
    }

    /// <summary>Creates a lock that uses <paramref name="timeProvider"/> for timeouts.</summary>
    /// <param name="timeProvider">The time provider used to create timeout timers.</param>
    /// <exception cref="ArgumentNullException"><paramref name="timeProvider"/> is <see langword="null"/>.</exception>
    public AsyncLock(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <summary>Gets a value indicating whether the lock is currently held.</summary>
    /// <remarks>The value is a snapshot and may be stale as soon as it is returned.</remarks>
    public bool IsHeld => (Volatile.Read(ref _word) & HeldBit) != 0;

    /// <summary>Acquires the lock asynchronously, waiting in FIFO order if it is held.</summary>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns>
    /// A task that completes with a <see cref="Releaser"/> once the lock is acquired; dispose the releaser to
    /// release the lock. Completes synchronously when the lock is free and no one is waiting.
    /// </returns>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was canceled before the lock was acquired (also when it is already
    /// canceled on entry, even if the lock is free).
    /// </exception>
    [SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "API shape fixed by the design; the overloads differ in their first required parameter (CancellationToken vs TimeSpan), so no call is ambiguous.")]
    public ValueTask<Releaser> LockAsync(CancellationToken cancellationToken = default) =>
        AcquireAsync(Timeout.InfiniteTimeSpan, throwOnTimeout: true, cancellationToken);

    /// <summary>
    /// Acquires the lock asynchronously, waiting in FIFO order if it is held, and fails with
    /// <see cref="TimeoutException"/> if it is not acquired within <paramref name="timeout"/>.
    /// </summary>
    /// <param name="timeout">
    /// How long to wait: <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely, <see cref="TimeSpan.Zero"/>
    /// to try only once (failing immediately, without queuing, if the lock is not free), or a value up to
    /// 4294967294 milliseconds. Measured with the lock's <see cref="TimeProvider"/>.
    /// </param>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns>
    /// A task that completes with a <see cref="Releaser"/> once the lock is acquired; dispose the releaser to
    /// release the lock. Completes synchronously when the lock is free and no one is waiting.
    /// </returns>
    /// <remarks>
    /// <para>If the lock is handed to this caller at the same moment the timeout elapses or the token is
    /// canceled, exactly one outcome wins: either the task completes with an acquired releaser (which the caller
    /// then owns and must dispose) or it fails and the caller never held the lock.</para>
    /// <para>A waiting call creates its timeout timer with the lock's <see cref="TimeProvider"/> before
    /// returning. If the time provider throws, the exception propagates synchronously from this call (not
    /// through the returned task) and no waiter is left queued.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="timeout"/> is negative (other than <see cref="Timeout.InfiniteTimeSpan"/>) or greater
    /// than 4294967294 milliseconds. Thrown synchronously, before any other check and without changing state.
    /// </exception>
    /// <exception cref="TimeoutException">The lock was not acquired within <paramref name="timeout"/>.</exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was canceled before the lock was acquired (also when it is already
    /// canceled on entry, even if the lock is free).
    /// </exception>
    [SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "See LockAsync(CancellationToken).")]
    public ValueTask<Releaser> LockAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Validation.ThrowIfInvalidTimeout(timeout, nameof(timeout));
        return AcquireAsync(timeout, throwOnTimeout: true, cancellationToken);
    }

    /// <summary>
    /// Tries to acquire the lock asynchronously, waiting in FIFO order for at most <paramref name="timeout"/>
    /// if it is held.
    /// </summary>
    /// <param name="timeout">
    /// How long to wait: <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely, <see cref="TimeSpan.Zero"/>
    /// to try only once (completing immediately, without queuing, if the lock is not free), or a value up to
    /// 4294967294 milliseconds. Measured with the lock's <see cref="TimeProvider"/>.
    /// </param>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns>
    /// A task that completes with an acquired <see cref="Releaser"/> once the lock is acquired, or with a
    /// releaser whose <see cref="Releaser.IsAcquired"/> is <see langword="false"/> if the timeout elapsed first.
    /// Completes synchronously when the lock is free and no one is waiting.
    /// </returns>
    /// <remarks>
    /// <para>If the lock is handed to this caller at the same moment the timeout elapses or the token is
    /// canceled, exactly one outcome wins: either the task completes with an acquired releaser (which the caller
    /// then owns and must dispose) or the caller never held the lock.</para>
    /// <para>A waiting call creates its timeout timer with the lock's <see cref="TimeProvider"/> before
    /// returning. If the time provider throws, the exception propagates synchronously from this call (not
    /// through the returned task) and no waiter is left queued.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="timeout"/> is negative (other than <see cref="Timeout.InfiniteTimeSpan"/>) or greater
    /// than 4294967294 milliseconds. Thrown synchronously, before any other check and without changing state.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was canceled before the lock was acquired (also when it is already
    /// canceled on entry, even if the lock is free).
    /// </exception>
    public ValueTask<Releaser> TryLockAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Validation.ThrowIfInvalidTimeout(timeout, nameof(timeout));
        return AcquireAsync(timeout, throwOnTimeout: false, cancellationToken);
    }

    /// <summary>Gets the number of queued acquisitions (diagnostic snapshot, taken under the lock).</summary>
    internal int QueuedCount
    {
        get
        {
            lock (_state.Sync)
            {
                return _state.Queue.Count;
            }
        }
    }

    /// <summary>Returns a diagnostic snapshot of the lock's state, taken under the lock.</summary>
    internal StateDump Describe()
    {
        var sb = new System.Text.StringBuilder("AsyncLock: ");
        bool grantable;
        lock (_state.Sync)
        {
            long word = Volatile.Read(ref _word);
            bool held = (word & HeldBit) != 0;
            StateDump.AppendMutex(sb, held ? TokenOf(word) : 0, _state.Queue.Count, out grantable);
        }

        return new StateDump(sb.ToString(), grantable);
    }

#if LOCKFOB_TEST_HOOKS
    private static int s_abortCount;

    /// <summary>
    /// Gets the number of times <see cref="LockWaiter.Abort"/> has been entered, across all instances
    /// (hooked test builds only; tests that read it must not run in parallel).
    /// </summary>
    internal static int AbortCount => Volatile.Read(ref s_abortCount);
#endif

    /// <summary>Acquires the lock only if it is free and no one is waiting for it.</summary>
    /// <param name="releaser">
    /// On success, the releaser to dispose to release the lock; otherwise a default releaser whose
    /// <see cref="Releaser.IsAcquired"/> is <see langword="false"/>.
    /// </param>
    /// <returns><see langword="true"/> if the lock was acquired.</returns>
    /// <remarks>
    /// Never waits, never queues and never creates a timer. Because ownership is handed directly to the oldest
    /// waiter on release, this method fails while anyone is queued, even if the lock appears free for a moment.
    /// </remarks>
    public bool TryLock(out Releaser releaser)
    {
        if (TryAcquireFast(out ulong token))
        {
            releaser = new Releaser(this, token);
            return true;
        }

        releaser = default;
        return false;
    }

    private static ulong TokenOf(long word) => (ulong)word >> 2;

    private static long HeldWord(ulong token) => (long)(token << 2) | HeldBit;

    /// <summary>
    /// Acquires iff the lock is free and no waiter is queued (no barging), with a compare-and-swap; needs no lock.
    /// </summary>
    private bool TryAcquireFast(out ulong token)
    {
        long word = Volatile.Read(ref _word);
        while ((word & (HeldBit | WaitersBit)) == 0)
        {
            ulong next = TokenOf(word) + 1;
            long seen = Interlocked.CompareExchange(ref _word, HeldWord(next), word);
            if (seen == word)
            {
                token = next;
                return true;
            }

            word = seen;
        }

        token = 0;
        return false;
    }

    /// <summary>Clears <see cref="WaitersBit"/> once the queue is empty. Caller holds <c>_state.Sync</c>.</summary>
    private void OnWaiterRemovedLocked()
    {
        if (_state.Queue.IsEmpty)
        {
            // While the bit is set only holders of _state.Sync change the word, so a plain write loses nothing.
            long word = Volatile.Read(ref _word);
            Debug.Assert((word & WaitersBit) != 0, "Waiters were queued, so the waiters bit must be set.");
            Volatile.Write(ref _word, word & ~WaitersBit);
        }
    }

    /// <summary>
    /// Shared acquisition path; <paramref name="timeout"/> is already validated. Order of checks: canceled
    /// token, fast path, zero timeout (fails without a waiter or timer), then enqueue and arm.
    /// </summary>
    private ValueTask<Releaser> AcquireAsync(TimeSpan timeout, bool throwOnTimeout, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new ValueTask<Releaser>(Task.FromCanceled<Releaser>(cancellationToken));
        }

        if (TryAcquireFast(out ulong token))
        {
            return new ValueTask<Releaser>(new Releaser(this, token));
        }

        if (timeout == TimeSpan.Zero)
        {
            // Zero timeout and the lock is not available: fail immediately, without a waiter or a timer.
            return throwOnTimeout
                ? new ValueTask<Releaser>(Task.FromException<Releaser>(new TimeoutException()))
                : default;
        }

        LockWaiter waiter;
        lock (_state.Sync)
        {
            // Rented first: nothing may throw between setting the waiters bit and enqueuing (the bit must never be
            // set over an empty queue). In the rare case that the lock is taken below instead, the waiter is dropped.
            waiter = RentWaiterLocked();
            while (true)
            {
                long word = Volatile.Read(ref _word);
                if ((word & (HeldBit | WaitersBit)) == 0)
                {
                    // Released in the meantime, and nobody is queued (queuing needs this lock): take it.
                    ulong next = TokenOf(word) + 1;
                    if (Interlocked.CompareExchange(ref _word, HeldWord(next), word) == word)
                    {
                        return new ValueTask<Releaser>(new Releaser(this, next));
                    }

                    continue;
                }

                Debug.Assert((word & HeldBit) != 0, "The lock is never free while waiters are queued.");
                if ((word & WaitersBit) == 0 && Interlocked.CompareExchange(ref _word, word | WaitersBit, word) != word)
                {
                    // The holder released (fast) in the meantime: look again.
                    continue;
                }

                // Held, and the waiters bit is set: from here the holder's release takes the slow path (this lock).
                break;
            }

            waiter.ThrowOnTimeout = throwOnTimeout;
            _state.Queue.Enqueue(waiter);
        }

        TestHooks.Hit(HookPoint.AfterEnqueue, waiter);

        if (cancellationToken.CanBeCanceled || timeout != Timeout.InfiniteTimeSpan)
        {
            Arm(waiter, timeout, cancellationToken);
        }

        return waiter.ValueTask;
    }

    /// <summary>
    /// Attaches cancellation/timeout to an enqueued waiter. If arming throws, the waiter is withdrawn
    /// before the exception propagates.
    /// </summary>
    private void Arm(LockWaiter waiter, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            WaitArming.Arm(waiter, _state.Sync, cancellationToken, timeout, _timeProvider);
        }
        catch
        {
            // Not armed. Withdraw the waiter; a synchronous cancellation callback may already have removed
            // (and cancelled) it, or a concurrent release may already have granted it.
            // Keep in sync with AsyncKeyedLock<TKey>.Arm.
            bool removed;
            lock (_state.Sync)
            {
                removed = _state.Queue.Remove(waiter);
                if (removed)
                {
                    OnWaiterRemovedLocked();
                }
            }

            if (!removed)
            {
                // If it was granted, nobody will ever see the releaser: release it once it is delivered.
                waiter.Poison();
                _ = waiter.Task.ContinueWith(
                    static t => t.Result.Dispose(),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            throw;
        }
    }

    // Keep in sync with AsyncKeyedLock<TKey>.Release.
    private void Release(ulong token)
    {
        if (token == 0)
        {
            return;
        }

        // Fast path: held by this token and nobody queued. A stale or repeated release fails the comparison.
        long held = HeldWord(token);
        if (Interlocked.CompareExchange(ref _word, held & ~HeldBit, held) == held)
        {
            return;
        }

        Waiter<Releaser> granted;
        ulong grantedToken;
        bool armed;
        lock (_state.Sync)
        {
            while (true)
            {
                long word = Volatile.Read(ref _word);
                if ((word & HeldBit) == 0 || TokenOf(word) != token)
                {
                    // Stale or repeated release: this releaser's acquisition no longer holds the lock.
                    return;
                }

                if ((word & WaitersBit) == 0)
                {
                    // The last waiter left (cancelled or timed out) after the fast path looked: plain release.
                    if (Interlocked.CompareExchange(ref _word, word & ~HeldBit, word) == word)
                    {
                        return;
                    }

                    continue;
                }

                // Hand-off to the oldest waiter under a new token. The waiters bit is set, so nobody else changes
                // the word now (see _word).
                granted = _state.Queue.Dequeue();
                grantedToken = token + 1;
                Volatile.Write(ref _word, HeldWord(grantedToken) | (_state.Queue.IsEmpty ? 0 : WaitersBit));
                armed = granted.Armed;
                break;
            }
        }

        TestHooks.Hit(HookPoint.BeforeComplete, granted);

        // Complete first, then disarm: ownership is delivered even if disarming misbehaves. A cancellation or
        // timeout callback that fires in between finds the waiter dequeued and does nothing.
        granted.TrySetResult(new Releaser(this, grantedToken));

        if (armed)
        {
            WaitArming.Disarm(granted, fromCancellationCallback: false);
        }

        granted.CompleterDone();
    }

    /// <summary>
    /// Releases a lock acquired through <see cref="LockAsync(CancellationToken)"/>,
    /// <see cref="LockAsync(TimeSpan, CancellationToken)"/>, <see cref="TryLockAsync(TimeSpan, CancellationToken)"/>
    /// or <see cref="TryLock"/>.
    /// </summary>
    /// <remarks>
    /// Each releaser carries the token of the acquisition it represents. Disposing it releases the lock only
    /// if that acquisition still holds it, so disposing a releaser (or a copy of it) more than once never
    /// releases a later owner. Disposing a default releaser does nothing. Disposal may happen on any thread.
    /// </remarks>
    public readonly struct Releaser : IDisposable
    {
        private readonly AsyncLock? _owner;
        private readonly ulong _token;

        internal Releaser(AsyncLock owner, ulong token)
        {
            _owner = owner;
            _token = token;
        }

        /// <summary>Gets a value indicating whether this releaser represents an acquisition of the lock.</summary>
        public bool IsAcquired => _owner is not null;

        /// <summary>
        /// Releases the lock if this releaser's acquisition still holds it, handing it to the oldest waiter if
        /// any; otherwise does nothing.
        /// </summary>
        public void Dispose() => _owner?.Release(_token);
    }

    /// <summary>A pooled waiter if one is idle, else a new one. Caller holds <c>_state.Sync</c>.</summary>
    private LockWaiter RentWaiterLocked()
    {
#if NET
        var pool = _pool ??= new WaiterPool<LockWaiter, Releaser>();
        return pool.TryRent() ?? new LockWaiter(this) { Pool = pool };
#else
        return new LockWaiter(this);
#endif
    }


    private sealed class LockWaiter : Waiter<Releaser>
    {
        private readonly AsyncLock _owner;

        internal LockWaiter(AsyncLock owner)
        {
            _owner = owner;
        }

        // Keep in sync with AsyncKeyedLock<TKey>.KeyedWaiter.Abort.
        internal override void Abort(AbortReason reason, bool fromCancellationCallback)
        {
#if LOCKFOB_TEST_HOOKS
            Interlocked.Increment(ref s_abortCount);
#endif
            bool removed;
            bool armed;
            lock (_owner._state.Sync)
            {
                removed = _owner._state.Queue.Remove(this);
                armed = removed && Armed;
                if (removed)
                {
                    _owner.OnWaiterRemovedLocked();
                }
            }

            if (!removed)
            {
                // Already granted or aborted by someone else.
                return;
            }

            TestHooks.Hit(HookPoint.BeforeAbortComplete, this);

            // Complete first, then disarm (same order as Release).
            if (reason == AbortReason.Canceled)
            {
                TrySetCanceled(Token);
            }
            else if (ThrowOnTimeout)
            {
                TrySetException(new TimeoutException());
            }
            else
            {
                TrySetResult(default);
            }

            if (armed)
            {
                WaitArming.Disarm(this, fromCancellationCallback);
            }

            CompleterDone();
        }
    }
}
