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
/// <para><b>Deferred release.</b> Disposing a scope that still has an active child or queued nested waiters
/// returns immediately and only requests the release: waiters queued before the dispose are still granted in
/// FIFO order, and the scope is actually released once it has neither an active child nor a queued waiter.
/// Its parent is then re-examined, so a chain whose scopes were disposed outermost-first is released, level
/// by level, when its leaf is disposed. Strangers stay excluded until then. Any new acquisition through a
/// disposed scope throws <see cref="ObjectDisposedException"/>.</para>
/// <para>Continuations of granted waits always run asynchronously, never inline on the thread that releases
/// a scope. A scope may be disposed on any thread.</para>
/// </remarks>
/// <example>
/// <para>Reenter through the scope you hold:</para>
/// <code language="csharp">
/// var reentrant = new ReentrantAsyncLock();
///
/// using (var outer = await reentrant.LockAsync(cancellationToken))
/// {
///     // reenter through the scope you hold, never by calling reentrant.LockAsync() again
///     using (await outer.LockNestedAsync(cancellationToken))
///     {
///         // nested critical section
///     }
/// }
/// </code>
/// </example>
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
    /// Returns a diagnostic snapshot, taken under the lock: the chain of live scopes from the root (each with its
    /// queue length and release flags). Live scopes always form a single path, because every node lends its lease
    /// to at most one child.
    /// </summary>
    internal StateDump Describe()
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var sb = new System.Text.StringBuilder("ReentrantAsyncLock:");
        bool grantable = false;
        lock (_sync)
        {
            int depth = 0;
            for (Scope? node = _root; node is not null; node = node.ActiveChild, depth++)
            {
                _ = sb.AppendLine().Append("  depth=").Append(depth.ToString(inv)).Append(' ')
                    .Append(depth == 0 ? "root" : "scope" + StateDump.Id(node))
                    .Append(" queued=").Append(node.Queue.Count.ToString(inv))
                    .Append(node.ActiveChild is null ? " (leaf)" : " (lent)");
                if (node.ReleaseRequested)
                {
                    _ = sb.Append(" release-requested");
                }

                if (node.Released)
                {
                    _ = sb.Append(" RELEASED-BUT-LINKED");
                }

                // Grant rule: an idle, unreleased node with waiters grants its head; an idle node whose release
                // was requested and that has no waiters returns its lease. Either state persisting is a bug.
                bool idle = node.ActiveChild is null && !node.Released;
                bool stuck = (idle && !node.Queue.IsEmpty) ||
                             (idle && node.ReleaseRequested && node.Parent is not null) ||
                             node.Released;
                if (stuck)
                {
                    _ = sb.Append(" GRANTABLE-WAITER-NOT-GRANTED");
                    grantable = true;
                }

                if (depth > 4096)
                {
                    _ = sb.AppendLine().Append("  ... (chain too deep)");
                    break;
                }
            }
        }

        return new StateDump(sb.ToString(), grantable);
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
    /// <remarks>
    /// Never waits, never queues and never creates a timer. Every caller of this method is a stranger, including
    /// code that already holds a scope of this lock: it fails while any scope is held. To reenter, use
    /// <see cref="Scope.TryLockNested"/> on the scope you hold.
    /// </remarks>
    public bool TryLock([NotNullWhen(true)] out Scope? scope) => TryAcquire(_root, out scope);

    /// <summary>Immediate acquisition through <paramref name="parent"/> (the root or a scope).</summary>
    /// <exception cref="ObjectDisposedException"><paramref name="parent"/> is a scope that has been disposed.</exception>
    private bool TryAcquire(Scope parent, [NotNullWhen(true)] out Scope? scope)
    {
        lock (_sync)
        {
            ThrowIfDisposedLocked(parent);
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

    /// <summary>
    /// Throws <see cref="ObjectDisposedException"/> if <see cref="Scope.Dispose"/> has been called on
    /// <paramref name="node"/> (release requested or released); the root node never is. Checked under
    /// <see cref="_sync"/> so a concurrent <see cref="Scope.Dispose"/> can never strand a new waiter on a
    /// released node. Caller holds <see cref="_sync"/>.
    /// </summary>
    private static void ThrowIfDisposedLocked(Scope node)
    {
#if NET
        ObjectDisposedException.ThrowIf(node.ReleaseRequested || node.Released, node);
#else
        if (node.ReleaseRequested || node.Released)
        {
            throw new ObjectDisposedException(typeof(Scope).FullName);
        }
#endif
    }

    private Scope CreateChildLocked(Scope parent)
    {
        var child = new Scope(this, parent);
        parent.ActiveChild = child;
        return child;
    }

    /// <summary>
    /// Moves node <paramref name="node"/> forward after its active child or a queued waiter went away, or after
    /// its release was requested, applying the grant rule and the deferred-release cascade:
    /// <list type="bullet">
    /// <item>if the node has an active child (or is already released), nothing happens;</item>
    /// <item>otherwise, if waiters are queued on it, the head is dequeued and gets a new child (at most one
    /// grant per call; the cascade stops there);</item>
    /// <item>otherwise, if the node is a scope whose release was requested, it is released, its parent's lease
    /// is returned, and the parent is examined the same way.</item>
    /// </list>
    /// The returned waiter must be completed with <paramref name="child"/> by the caller after leaving
    /// <see cref="_sync"/> (see <see cref="CompleteGrant"/>). Caller holds <see cref="_sync"/>.
    /// </summary>
    private NestedWaiter? AdvanceLocked(Scope node, out Scope? child, out bool armed)
    {
        child = null;
        armed = false;
        while (true)
        {
            if (node.ActiveChild is not null || node.Released)
            {
                // Lease lent to a child, or already returned (a released node has no waiters and no child).
                return null;
            }

            if (!node.Queue.IsEmpty)
            {
                // Grant rule: no active child, not released, waiters queued -> the head becomes the new child.
                // Waiters queued before a Dispose are still served here, in FIFO order. For a node that was
                // just asked to release, this branch is also the defensive guard: by the grant rule a node with
                // queued waiters always has an active child, so a release request never finds an idle node
                // with waiters; if that invariant ever broke, granting the head (rather than releasing the
                // node over its waiters) keeps the queue moving and never strands a waiter.
                var granted = node.Queue.Dequeue();
                armed = granted.Armed;
                child = CreateChildLocked(node);
                return granted;
            }

            var parent = node.Parent;
            if (parent is null || !node.ReleaseRequested)
            {
                // The root (never released), or a live scope that simply has no work.
                return null;
            }

            // Deferred release completes: no child, no waiters, Dispose was called. Return the lease and
            // re-examine the parent (it may have waiters to grant or a pending release of its own).
            node.Released = true;
            parent.ActiveChild = null;
            node = parent;
        }
    }

    /// <summary>Delivers a grant made by <see cref="AdvanceLocked"/>. Called outside <see cref="_sync"/>.</summary>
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

        granted.CompleterDone();
    }

    /// <summary>
    /// Shared acquisition path through <paramref name="parent"/> (the root or a scope); <paramref name="timeout"/>
    /// is already validated. Order of checks: disposed parent scope (thrown synchronously), canceled token, fast
    /// path, zero timeout (fails without a waiter or timer), then enqueue and arm.
    /// </summary>
    /// <exception cref="ObjectDisposedException"><paramref name="parent"/> is a scope that has been disposed.</exception>
    private ValueTask<Scope?> AcquireAsync(Scope parent, TimeSpan timeout, bool throwOnTimeout, CancellationToken cancellationToken)
    {
        NestedWaiter? waiter = null;
        lock (_sync)
        {
            ThrowIfDisposedLocked(parent);

            if (cancellationToken.IsCancellationRequested)
            {
                return new ValueTask<Scope?>(Task.FromCanceled<Scope?>(cancellationToken));
            }

            var scope = TryAcquireLocked(parent);
            if (scope is not null)
            {
                return new ValueTask<Scope?>(scope);
            }

            if (timeout != TimeSpan.Zero)
            {
                waiter = RentWaiter(parent);
                waiter.ThrowOnTimeout = throwOnTimeout;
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

        return waiter.ValueTask;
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
                    next = AdvanceLocked(waiter.Parent, out nextChild, out nextArmed);
                }
            }

            if (next is not null)
            {
                CompleteGrant(next, nextChild!, nextArmed);
            }

            if (!removed)
            {
                // If it was granted, nobody will ever see the scope: release it once it is delivered.
                waiter.Poison();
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
    /// Requests the release of <paramref name="scope"/> (called by <see cref="Scope.Dispose"/>). Idempotent: only
    /// the first call has an effect. If the scope has an active child or queued nested waiters, it is only marked
    /// release-requested and the call returns; <see cref="AdvanceLocked"/> releases it once it has neither,
    /// cascading up through release-requested ancestors. Strangers stay excluded until the chain is released.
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
            granted = AdvanceLocked(scope, out child, out armed);
        }

        if (granted is not null)
        {
            CompleteGrant(granted, child!, armed);
        }
    }

#if NET
    // Idle waiters for reuse, shared by all nodes of this lock; created by the first wait that has to queue.
    private WaiterPool<NestedWaiter, Scope?>? _pool;
#endif

    /// <summary>A pooled waiter (.NET) or a new one, for a wait queued on <paramref name="parent"/>.</summary>
    private NestedWaiter RentWaiter(Scope parent)
    {
#if NET
        var pool = _pool ??= new WaiterPool<NestedWaiter, Scope?>();
        var waiter = pool.TryRent();
        if (waiter is not null)
        {
            waiter.Parent = parent;
            return waiter;
        }

        return new NestedWaiter(this, parent) { Pool = pool };
#else
        return new NestedWaiter(this, parent);
#endif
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

        /// <summary>
        /// The node whose queue holds this waiter and whose child it becomes when granted (per use; cleared when the
        /// waiter is pooled).
        /// </summary>
        internal Scope Parent { get; set; }

        // An idle waiter must not keep the parent scope, and through it the scope tree, reachable.
        protected override void ResetForReuse() => Parent = null!;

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
                    next = _owner.AdvanceLocked(Parent, out nextChild, out nextArmed);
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

            CompleterDone();

            if (next is not null)
            {
                CompleteGrant(next, nextChild!, nextArmed);
            }
        }
    }
}
