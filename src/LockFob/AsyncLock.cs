// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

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
    private readonly MutexState<Releaser> _state = new();
    private readonly TimeProvider _timeProvider;

#if NET
    // Idle waiters for reuse (.NET only), created by the first wait that has to queue. Guarded by _state.Sync for
    // creation; the pool has its own lock for renting and returning.
    private LockWaiterPool? _pool;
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
    public bool IsHeld
    {
        get
        {
            lock (_state.Sync)
            {
                return !_state.IsFree;
            }
        }
    }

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
            StateDump.AppendMutexLocked(sb, _state, out grantable);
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
        lock (_state.Sync)
        {
            if (_state.TryAcquireLocked(out ulong token))
            {
                releaser = new Releaser(this, token);
                return true;
            }
        }

        releaser = default;
        return false;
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

        LockWaiter? waiter = null;
        lock (_state.Sync)
        {
            if (_state.TryAcquireLocked(out ulong token))
            {
                return new ValueTask<Releaser>(new Releaser(this, token));
            }

            if (timeout != TimeSpan.Zero)
            {
                waiter = RentWaiterLocked();
                waiter.ThrowOnTimeout = throwOnTimeout;
                _state.Queue.Enqueue(waiter);
            }
        }

        if (waiter is null)
        {
            // Zero timeout and the lock is not available: fail immediately.
            return throwOnTimeout
                ? new ValueTask<Releaser>(Task.FromException<Releaser>(new TimeoutException()))
                : default;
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
        Waiter<Releaser>? granted;
        ulong grantedToken;
        bool armed;
        lock (_state.Sync)
        {
            if (!_state.ReleaseLocked(token, out granted, out grantedToken) || granted is null)
            {
                return;
            }

            armed = granted.Armed;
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
        _pool ??= new LockWaiterPool();
        return _pool.TryRent() ?? new LockWaiter(this) { Pool = _pool };
#else
        return new LockWaiter(this);
#endif
    }

#if NET
    /// <summary>
    /// Up to <see cref="Capacity"/> idle waiters of one lock. Waiters come back only when both their consumer and
    /// their completer are done with them (see <see cref="Waiter{T}"/>); a waiter that is lost (an acquisition that
    /// is never awaited) is simply collected.
    /// </summary>
    private sealed class LockWaiterPool : IWaiterPool<Waiter<Releaser>>
    {
        private const int Capacity = 16;

        private readonly SyncLock _sync = new();
        private readonly LockWaiter?[] _items = new LockWaiter?[Capacity];
        private int _count;

        public LockWaiter? TryRent()
        {
            lock (_sync)
            {
                if (_count == 0)
                {
                    return null;
                }

                var waiter = _items[--_count];
                _items[_count] = null;
                return waiter;
            }
        }

        public void Return(Waiter<Releaser> waiter)
        {
            lock (_sync)
            {
                if (_count < Capacity)
                {
                    _items[_count++] = (LockWaiter)waiter;
                }
            }
        }
    }
#endif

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
