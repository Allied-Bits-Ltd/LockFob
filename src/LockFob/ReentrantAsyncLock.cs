// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using LockFob.Internal;

namespace LockFob;

/// <summary>
/// A first-in-first-out asynchronous mutual-exclusion lock with hierarchical reentrancy through explicit
/// <see cref="Scope"/> handles.
/// </summary>
/// <remarks>
/// <para><b>Nested acquisitions borrow the parent's lease.</b> Reentrancy is expressed by acquiring through
/// a scope you already hold (<see cref="Scope.LockNestedAsync(CancellationToken)"/>), never by calling
/// <see cref="LockAsync(CancellationToken)"/> again. While a child scope is active, its parent has lent its
/// lease to the child: the parent's own code must not touch the protected state (normally it only awaits its
/// children). Mutual exclusion is guaranteed among all leaf holders and against strangers, but it is
/// <b>not</b> enforced against an ancestor's own code. <see cref="Scope.IsActive"/> and
/// <see cref="Scope.EnsureActive"/> detect, but cannot prevent, a parent touching protected state while its
/// lease is lent.</para>
/// <para>Held scopes always form a single chain from the lock to one leaf. <see cref="LockAsync(CancellationToken)"/>
/// acquires at the root and is granted only when no scope is held and no earlier caller is waiting there;
/// strangers therefore wait until the whole chain is released. Acquiring through a scope enters immediately
/// when that scope has no active child and no queued nested waiter (sequential recursion); otherwise the
/// request queues on that scope in FIFO order, so concurrent children acquiring through one scope are
/// serialized.</para>
/// <para>Ownership is the <see cref="Scope"/> object, not the calling thread or flow. Calls that wait forever
/// by construction: a scope holder calling <see cref="LockAsync(CancellationToken)"/> on the same lock; code
/// running under a scope (or any of its descendants) acquiring through one of that scope's ancestors; a child
/// awaiting something that needs a nested acquisition through a scope its sibling holds; and a scope that is
/// never disposed keeps the chain held forever.</para>
/// <para>Continuations of granted waits always run asynchronously, never inline on the thread that releases
/// a scope. A scope may be disposed on any thread.</para>
/// </remarks>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "_root is the internal root node, never handed out; disposing it would be meaningless (it is never released) and it owns no resources.")]
public sealed partial class ReentrantAsyncLock
{
    /// <summary>The single monitor guarding the whole scope tree of this lock.</summary>
    private readonly SyncLock _sync = new();

    private readonly TimeProvider _timeProvider;

    /// <summary>The root node: never handed out, never released; its queue is the root acquisition queue.</summary>
    private readonly Scope _root;

    /// <summary>Creates a lock that uses <see cref="TimeProvider.System"/> for timeouts.</summary>
    public ReentrantAsyncLock()
        : this(TimeProvider.System)
    {
    }

    /// <summary>Creates a lock that uses <paramref name="timeProvider"/> for timeouts.</summary>
    /// <param name="timeProvider">The time provider used to create timeout timers.</param>
    /// <exception cref="ArgumentNullException"><paramref name="timeProvider"/> is <see langword="null"/>.</exception>
    public ReentrantAsyncLock(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _root = new Scope(this, parent: null);
    }

    /// <summary>Gets a value indicating whether any scope of this lock is currently held.</summary>
    /// <remarks>The value is a snapshot and may be stale as soon as it is returned.</remarks>
    public bool IsHeld
    {
        get
        {
            lock (_sync)
            {
                return _root.ActiveChild is not null;
            }
        }
    }

    /// <summary>Gets the number of queued root acquisitions (diagnostic snapshot, taken under the lock).</summary>
    internal int QueuedCount
    {
        get
        {
            lock (_sync)
            {
                return _root.Queue.Count;
            }
        }
    }

    /// <summary>
    /// Acquires the lock at the root asynchronously, waiting in FIFO order while any scope is held or earlier
    /// callers are waiting.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns>
    /// A task that completes with a new top-level <see cref="Scope"/> once the lock is acquired; dispose it to
    /// release the lock. Completes synchronously when the lock is free and no one is waiting.
    /// </returns>
    /// <remarks>
    /// Every caller of this method is a stranger, including code that already holds a scope of this lock:
    /// such a caller waits for itself and never completes. Use <see cref="Scope.LockNestedAsync(CancellationToken)"/>
    /// to reenter.
    /// </remarks>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was canceled before the lock was acquired (also when it is already
    /// canceled on entry, even if the lock is free).
    /// </exception>
    [SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "API shape fixed by the design; the overloads differ in their first required parameter (CancellationToken vs TimeSpan), so no call is ambiguous.")]
    public ValueTask<Scope> LockAsync(CancellationToken cancellationToken = default) =>
        AcquireAsync(_root, Timeout.InfiniteTimeSpan, throwOnTimeout: true, cancellationToken)!;

    /// <summary>
    /// Acquires the lock at the root asynchronously, waiting in FIFO order, and fails with
    /// <see cref="TimeoutException"/> if it is not acquired within <paramref name="timeout"/>.
    /// </summary>
    /// <param name="timeout">
    /// How long to wait: <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely, <see cref="TimeSpan.Zero"/>
    /// to try only once (failing immediately, without queuing, if the lock is not free), or a value up to
    /// 4294967294 milliseconds. Measured with the lock's <see cref="TimeProvider"/>.
    /// </param>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns>
    /// A task that completes with a new top-level <see cref="Scope"/> once the lock is acquired; dispose it to
    /// release the lock. Completes synchronously when the lock is free and no one is waiting.
    /// </returns>
    /// <remarks>
    /// <para>If the lock is handed to this caller at the same moment the timeout elapses or the token is
    /// canceled, exactly one outcome wins: either the task completes with a scope (which the caller then owns
    /// and must dispose) or it fails and the caller never held the lock.</para>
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
    public ValueTask<Scope> LockAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Validation.ThrowIfInvalidTimeout(timeout, nameof(timeout));
        return AcquireAsync(_root, timeout, throwOnTimeout: true, cancellationToken)!;
    }

    /// <summary>
    /// Tries to acquire the lock at the root asynchronously, waiting in FIFO order for at most
    /// <paramref name="timeout"/>.
    /// </summary>
    /// <param name="timeout">
    /// How long to wait: <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely, <see cref="TimeSpan.Zero"/>
    /// to try only once (completing immediately, without queuing, if the lock is not free), or a value up to
    /// 4294967294 milliseconds. Measured with the lock's <see cref="TimeProvider"/>.
    /// </param>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns>
    /// A task that completes with a new top-level <see cref="Scope"/> once the lock is acquired, or with
    /// <see langword="null"/> if the timeout elapsed first. Completes synchronously when the lock is free and no
    /// one is waiting.
    /// </returns>
    /// <remarks>
    /// <para>If the lock is handed to this caller at the same moment the timeout elapses or the token is
    /// canceled, exactly one outcome wins: either the task completes with a scope (which the caller then owns
    /// and must dispose) or the caller never held the lock.</para>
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
    public ValueTask<Scope?> TryLockAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Validation.ThrowIfInvalidTimeout(timeout, nameof(timeout));
        return AcquireAsync(_root, timeout, throwOnTimeout: false, cancellationToken);
    }

    /// <summary>Acquires the lock at the root only if no scope is held and no one is waiting for it.</summary>
    /// <param name="scope">On success, the new top-level scope to dispose to release the lock; otherwise <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if the lock was acquired.</returns>
    public bool TryLock([NotNullWhen(true)] out Scope? scope) => TryAcquire(_root, out scope);

    /// <summary>Immediate acquisition through <paramref name="parent"/> (the root or a scope).</summary>
    private bool TryAcquire(Scope parent, [NotNullWhen(true)] out Scope? scope)
    {
        lock (_sync)
        {
            scope = TryAcquireLocked(parent);
        }

        return scope is not null;
    }

    /// <summary>
    /// Creates a child of <paramref name="parent"/> iff it has no active child, no queued waiter (no barging)
    /// and is not released. Caller holds <see cref="_sync"/>.
    /// </summary>
    private Scope? TryAcquireLocked(Scope parent) =>
        parent.ActiveChild is null && parent.Queue.IsEmpty && !parent.Released
            ? CreateChildLocked(parent)
            : null;

    private Scope CreateChildLocked(Scope parent)
    {
        var child = new Scope(this, parent);
        parent.ActiveChild = child;
        return child;
    }

    /// <summary>
    /// Grant rule for node <paramref name="parent"/>: if it has no active child and is not released, dequeues
    /// the head of its queue and makes a new child for it. The returned waiter must be completed with
    /// <paramref name="child"/> by the caller after leaving <see cref="_sync"/> (see <see cref="CompleteGrant"/>).
    /// Caller holds <see cref="_sync"/>.
    /// </summary>
    private NestedWaiter? GrantLocked(Scope parent, out Scope? child, out bool armed)
    {
        child = null;
        armed = false;
        if (parent.ActiveChild is not null || parent.Released || parent.Queue.IsEmpty)
        {
            return null;
        }

        var granted = parent.Queue.Dequeue();
        armed = granted.Armed;
        child = CreateChildLocked(parent);
        return granted;
    }

    /// <summary>Delivers a grant made by <see cref="GrantLocked"/>. Called outside <see cref="_sync"/>.</summary>
    private static void CompleteGrant(NestedWaiter granted, Scope child, bool armed)
    {
        TestHooks.Hit(HookPoint.BeforeComplete, granted);

        // Complete first, then disarm: ownership is delivered even if disarming misbehaves. A cancellation or
        // timeout callback that fires in between finds the waiter dequeued and does nothing.
        granted.TrySetResult(child);

        if (armed)
        {
            WaitArming.Disarm(granted, fromCancellationCallback: false);
        }
    }

    /// <summary>
    /// Shared acquisition path through <paramref name="parent"/> (the root or a scope); <paramref name="timeout"/>
    /// is already validated. Order of checks: canceled token, fast path, zero timeout (fails without a waiter or
    /// timer), then enqueue and arm.
    /// </summary>
    private ValueTask<Scope?> AcquireAsync(Scope parent, TimeSpan timeout, bool throwOnTimeout, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new ValueTask<Scope?>(Task.FromCanceled<Scope?>(cancellationToken));
        }

        NestedWaiter? waiter = null;
        lock (_sync)
        {
            var scope = TryAcquireLocked(parent);
            if (scope is not null)
            {
                return new ValueTask<Scope?>(scope);
            }

            if (timeout != TimeSpan.Zero)
            {
                waiter = new NestedWaiter(this, parent) { ThrowOnTimeout = throwOnTimeout };
                parent.Queue.Enqueue(waiter);
            }
        }

        if (waiter is null)
        {
            // Zero timeout and no immediate grant: fail immediately.
            return throwOnTimeout
                ? new ValueTask<Scope?>(Task.FromException<Scope?>(new TimeoutException()))
                : default;
        }

        TestHooks.Hit(HookPoint.AfterEnqueue, waiter);

        if (cancellationToken.CanBeCanceled || timeout != Timeout.InfiniteTimeSpan)
        {
            Arm(waiter, timeout, cancellationToken);
        }

        return new ValueTask<Scope?>(waiter.Task);
    }

    /// <summary>
    /// Attaches cancellation/timeout to an enqueued waiter. If arming throws, the waiter is withdrawn
    /// before the exception propagates.
    /// </summary>
    private void Arm(NestedWaiter waiter, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            WaitArming.Arm(waiter, _sync, cancellationToken, timeout, _timeProvider);
        }
        catch
        {
            // Not armed. Withdraw the waiter; a synchronous cancellation callback may already have removed
            // (and cancelled) it, or a concurrent release may already have granted it.
            // Keep in sync with AsyncLock.Arm.
            bool removed;
            NestedWaiter? next = null;
            Scope? nextChild = null;
            bool nextArmed = false;
            lock (_sync)
            {
                removed = waiter.Parent.Queue.Remove(waiter);
                if (removed)
                {
                    // Removing a waiter may make the node grantable again.
                    next = GrantLocked(waiter.Parent, out nextChild, out nextArmed);
                }
            }

            if (next is not null)
            {
                CompleteGrant(next, nextChild!, nextArmed);
            }

            if (!removed)
            {
                // If it was granted, nobody will ever see the scope: release it once it is delivered.
                _ = waiter.Task.ContinueWith(
                    static t => t.Result?.Dispose(),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            throw;
        }
    }

    /// <summary>
    /// Releases <paramref name="scope"/> (called by <see cref="Scope.Dispose"/>). Idempotent: only the first
    /// call has an effect.
    /// </summary>
    private void Release(Scope scope)
    {
        NestedWaiter? granted;
        Scope? child;
        bool armed;
        lock (_sync)
        {
            if (scope.ReleaseRequested || scope.Released)
            {
                return;
            }

            scope.ReleaseRequested = true;

            // A scope with an active child or queued nested waiters stays held (and so does the whole chain
            // above it): strangers remain excluded. Deferred release that completes when the last descendant
            // is done, cascading up release-requested ancestors, is added in a later step.
            if (scope.ActiveChild is not null || !scope.Queue.IsEmpty)
            {
                return;
            }

            scope.Released = true;
            var parent = scope.Parent!;
            parent.ActiveChild = null;
            granted = GrantLocked(parent, out child, out armed);
        }

        if (granted is not null)
        {
            CompleteGrant(granted, child!, armed);
        }
    }

    /// <summary>A pending acquisition queued on one node (the root or a scope).</summary>
    internal sealed class NestedWaiter : Waiter<Scope?>
    {
        private readonly ReentrantAsyncLock _owner;

        internal NestedWaiter(ReentrantAsyncLock owner, Scope parent)
        {
            _owner = owner;
            Parent = parent;
        }

        /// <summary>The node whose queue holds this waiter and whose child it becomes when granted.</summary>
        internal Scope Parent { get; }

        // Keep in sync with AsyncLock.LockWaiter.Abort.
        internal override void Abort(AbortReason reason, bool fromCancellationCallback)
        {
            bool removed;
            bool armed;
            NestedWaiter? next = null;
            Scope? nextChild = null;
            bool nextArmed = false;
            lock (_owner._sync)
            {
                removed = Parent.Queue.Remove(this);
                armed = removed && Armed;
                if (removed)
                {
                    // Removing a waiter may make the node grantable again.
                    next = _owner.GrantLocked(Parent, out nextChild, out nextArmed);
                }
            }

            if (!removed)
            {
                // Already granted or aborted by someone else.
                return;
            }

            TestHooks.Hit(HookPoint.BeforeAbortComplete, this);

            // Complete first, then disarm (same order as a grant).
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
                TrySetResult(null);
            }

            if (armed)
            {
                WaitArming.Disarm(this, fromCancellationCallback);
            }

            if (next is not null)
            {
                CompleteGrant(next, nextChild!, nextArmed);
            }
        }
    }
}
