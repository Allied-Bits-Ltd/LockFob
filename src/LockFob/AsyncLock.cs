// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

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
public sealed class AsyncLock
{
    private readonly MutexState<Releaser> _state = new();
    private readonly TimeProvider _timeProvider;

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
    public ValueTask<Releaser> LockAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new ValueTask<Releaser>(Task.FromCanceled<Releaser>(cancellationToken));
        }

        LockWaiter waiter;
        lock (_state.Sync)
        {
            if (_state.TryAcquireLocked(out ulong token))
            {
                return new ValueTask<Releaser>(new Releaser(this, token));
            }

            waiter = new LockWaiter(this);
            _state.Queue.Enqueue(waiter);
        }

        TestHooks.Hit(HookPoint.AfterEnqueue, waiter);

        if (cancellationToken.CanBeCanceled)
        {
            Arm(waiter, Timeout.InfiniteTimeSpan, cancellationToken);
        }

        return new ValueTask<Releaser>(waiter.Task);
    }

    /// <summary>Acquires the lock only if it is free and no one is waiting for it.</summary>
    /// <param name="releaser">
    /// On success, the releaser to dispose to release the lock; otherwise a default releaser whose
    /// <see cref="Releaser.IsAcquired"/> is <see langword="false"/>.
    /// </param>
    /// <returns><see langword="true"/> if the lock was acquired.</returns>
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
            bool removed;
            lock (_state.Sync)
            {
                removed = _state.Queue.Remove(waiter);
            }

            if (!removed)
            {
                // If it was granted, nobody will ever see the releaser: release it once it is delivered.
                _ = waiter.Task.ContinueWith(
                    static t => t.Result.Dispose(),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            throw;
        }
    }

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

        if (armed)
        {
            WaitArming.Disarm(granted, fromCancellationCallback: false);
        }

        granted.TrySetResult(new Releaser(this, grantedToken));
    }

    /// <summary>
    /// Releases a lock acquired through <see cref="LockAsync(CancellationToken)"/> or <see cref="TryLock"/>.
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

    private sealed class LockWaiter : Waiter<Releaser>
    {
        private readonly AsyncLock _owner;

        internal LockWaiter(AsyncLock owner)
        {
            _owner = owner;
        }

        internal override void Abort(AbortReason reason, bool fromCancellationCallback)
        {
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

            if (armed)
            {
                WaitArming.Disarm(this, fromCancellationCallback);
            }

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
        }
    }
}
