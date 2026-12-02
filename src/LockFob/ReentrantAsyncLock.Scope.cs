// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using LockFob.Internal;

namespace LockFob;

public sealed partial class ReentrantAsyncLock
{
    /// <summary>
    /// One held acquisition of a <see cref="ReentrantAsyncLock"/>. Acquire through it to reenter; dispose it
    /// to release it.
    /// </summary>
    /// <remarks>
    /// <para><b>Nested acquisitions borrow the parent's lease.</b> While a child acquired through this scope is
    /// active, this scope's own code must not access the protected state (normally it only awaits its
    /// children). Mutual exclusion holds among all leaf holders and against strangers; it is <b>not</b>
    /// enforced against an ancestor's own code. Use <see cref="IsActive"/> or <see cref="EnsureActive"/> to
    /// detect, but not prevent, access while the lease is lent.</para>
    /// <para>Each scope has at most one active child and its own FIFO queue of nested waiters. Acquiring through
    /// a scope that has no active child and no queued nested waiter enters immediately; otherwise the request
    /// waits in that scope's queue. Never acquire through an ancestor of a scope you are running under: the
    /// request queues behind your own scope and never completes.</para>
    /// <para><see cref="Dispose"/> is idempotent, never throws, and may be called on any thread. Releasing a scope
    /// hands the lease to the next waiter queued on its parent (or at the lock's root). Disposing a scope that
    /// still has an active child or queued nested waiters only requests the release and returns immediately: the
    /// waiters queued before the call are still granted in FIFO order, and the scope is released once it has
    /// neither, after which a parent whose release was also requested is re-examined in the same way. After
    /// <see cref="Dispose"/> any new acquisition through the scope throws <see cref="ObjectDisposedException"/>.</para>
    /// </remarks>
    public sealed class Scope : IDisposable
    {
        // Node state: the root node (Parent == null) and every scope share this shape. All fields below are
        // read and written only under the owning lock's _sync.

        /// <summary>The node this scope was acquired through; <see langword="null"/> only for the lock's root node.</summary>
        internal readonly Scope? Parent;

        /// <summary>The child currently holding this node's lease, if any.</summary>
        internal Scope? ActiveChild;

        /// <summary>Waiters acquiring through this node, in arrival order. Mutable struct: never copy.</summary>
        internal WaiterQueue<NestedWaiter> Queue;

        /// <summary><see cref="Dispose"/> has been called.</summary>
        internal bool ReleaseRequested;

        /// <summary>The lease has been returned to <see cref="Parent"/>; no child can be granted any more.</summary>
        internal bool Released;

        private readonly ReentrantAsyncLock _owner;

        internal Scope(ReentrantAsyncLock owner, Scope? parent)
        {
            _owner = owner;
            Parent = parent;
        }

        /// <summary>
        /// Gets a value indicating whether this scope is the current leaf of the held chain: it has not been
        /// disposed and has no active child (its lease is not lent).
        /// </summary>
        /// <remarks>The value is a snapshot and may be stale as soon as it is returned.</remarks>
        public bool IsActive
        {
            get
            {
                lock (_owner._sync)
                {
                    return !ReleaseRequested && !Released && ActiveChild is null;
                }
            }
        }

        /// <summary>Gets the number of queued nested acquisitions (diagnostic snapshot, taken under the lock).</summary>
        internal int QueuedCount
        {
            get
            {
                lock (_owner._sync)
                {
                    return Queue.Count;
                }
            }
        }

        /// <summary>
        /// Throws if this scope may not access the protected state right now: it has been disposed, or its lease
        /// is lent to an active child.
        /// </summary>
        /// <remarks>
        /// This detects, but cannot prevent, a parent touching protected state while a child acquired through it
        /// is active. Exclusion is not enforced against an ancestor's own code.
        /// </remarks>
        /// <exception cref="ObjectDisposedException">The scope has been disposed.</exception>
        /// <exception cref="InvalidOperationException">The scope has an active child (its lease is lent).</exception>
        public void EnsureActive()
        {
            bool disposed;
            bool lent;
            lock (_owner._sync)
            {
                disposed = ReleaseRequested || Released;
                lent = ActiveChild is not null;
            }

#if NET
            ObjectDisposedException.ThrowIf(disposed, this);
#else
            if (disposed)
            {
                throw new ObjectDisposedException(nameof(Scope));
            }
#endif

            if (lent)
            {
                throw new InvalidOperationException(
                    "The scope has an active child scope; its lease is lent to that child until the child is disposed.");
            }
        }

        /// <summary>
        /// Acquires a child scope through this scope asynchronously (reentrant acquisition). Enters immediately when
        /// this scope has no active child and no queued nested waiter; otherwise waits in this scope's FIFO queue.
        /// </summary>
        /// <param name="cancellationToken">A token that cancels the wait.</param>
        /// <returns>
        /// A task that completes with the new child scope; dispose it to return the lease to this scope. Completes
        /// synchronously when the request enters immediately.
        /// </returns>
        /// <remarks>
        /// The child borrows this scope's lease: until the child is disposed, this scope's own code must not access
        /// the protected state. Acquiring through an ancestor of the scope you are running under never completes.
        /// </remarks>
        /// <exception cref="ObjectDisposedException">
        /// <see cref="Dispose"/> has been called on this scope (even if its release is still deferred). Thrown
        /// synchronously, after argument validation and before the cancellation check.
        /// </exception>
        /// <exception cref="OperationCanceledException">
        /// <paramref name="cancellationToken"/> was canceled before the child was acquired (also when it is
        /// already canceled on entry, even if the child could enter immediately).
        /// </exception>
        [SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "API shape fixed by the design; the overloads differ in their first required parameter (CancellationToken vs TimeSpan), so no call is ambiguous.")]
        public ValueTask<Scope> LockNestedAsync(CancellationToken cancellationToken = default) =>
            _owner.AcquireAsync(this, Timeout.InfiniteTimeSpan, throwOnTimeout: true, cancellationToken)!;

        /// <summary>
        /// Acquires a child scope through this scope asynchronously, and fails with <see cref="TimeoutException"/>
        /// if it is not acquired within <paramref name="timeout"/>.
        /// </summary>
        /// <param name="timeout">
        /// How long to wait: <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely, <see cref="TimeSpan.Zero"/>
        /// to try only once (failing immediately, without queuing, if the child cannot enter now), or a value up to
        /// 4294967294 milliseconds. Measured with the lock's <see cref="TimeProvider"/>.
        /// </param>
        /// <param name="cancellationToken">A token that cancels the wait.</param>
        /// <returns>
        /// A task that completes with the new child scope; dispose it to return the lease to this scope. Completes
        /// synchronously when the request enters immediately.
        /// </returns>
        /// <remarks>
        /// <para>The child borrows this scope's lease: until the child is disposed, this scope's own code must not
        /// access the protected state.</para>
        /// <para>If the child is granted at the same moment the timeout elapses or the token is canceled, exactly
        /// one outcome wins: either the task completes with a scope (which the caller then owns and must dispose)
        /// or it fails and no child was acquired. If the time provider throws while the timeout timer is created,
        /// the exception propagates synchronously from this call and no waiter is left queued.</para>
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="timeout"/> is negative (other than <see cref="Timeout.InfiniteTimeSpan"/>) or greater
        /// than 4294967294 milliseconds. Thrown synchronously, before any other check and without changing state.
        /// </exception>
        /// <exception cref="ObjectDisposedException">
        /// <see cref="Dispose"/> has been called on this scope (even if its release is still deferred). Thrown
        /// synchronously, after argument validation and before the cancellation check.
        /// </exception>
        /// <exception cref="TimeoutException">The child was not acquired within <paramref name="timeout"/>.</exception>
        /// <exception cref="OperationCanceledException">
        /// <paramref name="cancellationToken"/> was canceled before the child was acquired (also when it is
        /// already canceled on entry, even if the child could enter immediately).
        /// </exception>
        [SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "See LockNestedAsync(CancellationToken).")]
        public ValueTask<Scope> LockNestedAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Validation.ThrowIfInvalidTimeout(timeout, nameof(timeout));
            return _owner.AcquireAsync(this, timeout, throwOnTimeout: true, cancellationToken)!;
        }

        /// <summary>
        /// Tries to acquire a child scope through this scope asynchronously, waiting in this scope's FIFO queue for
        /// at most <paramref name="timeout"/>.
        /// </summary>
        /// <param name="timeout">
        /// How long to wait: <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely, <see cref="TimeSpan.Zero"/>
        /// to try only once (completing immediately, without queuing, if the child cannot enter now), or a value up
        /// to 4294967294 milliseconds. Measured with the lock's <see cref="TimeProvider"/>.
        /// </param>
        /// <param name="cancellationToken">A token that cancels the wait.</param>
        /// <returns>
        /// A task that completes with the new child scope, or with <see langword="null"/> if the timeout elapsed
        /// first. Completes synchronously when the request enters immediately.
        /// </returns>
        /// <remarks>
        /// <para>The child borrows this scope's lease: until the child is disposed, this scope's own code must not
        /// access the protected state.</para>
        /// <para>If the child is granted at the same moment the timeout elapses or the token is canceled, exactly
        /// one outcome wins: either the task completes with a scope (which the caller then owns and must dispose)
        /// or no child was acquired. If the time provider throws while the timeout timer is created, the exception
        /// propagates synchronously from this call and no waiter is left queued.</para>
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="timeout"/> is negative (other than <see cref="Timeout.InfiniteTimeSpan"/>) or greater
        /// than 4294967294 milliseconds. Thrown synchronously, before any other check and without changing state.
        /// </exception>
        /// <exception cref="ObjectDisposedException">
        /// <see cref="Dispose"/> has been called on this scope (even if its release is still deferred). Thrown
        /// synchronously, after argument validation and before the cancellation check.
        /// </exception>
        /// <exception cref="OperationCanceledException">
        /// <paramref name="cancellationToken"/> was canceled before the child was acquired (also when it is
        /// already canceled on entry, even if the child could enter immediately).
        /// </exception>
        public ValueTask<Scope?> TryLockNestedAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Validation.ThrowIfInvalidTimeout(timeout, nameof(timeout));
            return _owner.AcquireAsync(this, timeout, throwOnTimeout: false, cancellationToken);
        }

        /// <summary>
        /// Acquires a child scope through this scope only if it can enter immediately: this scope has no active
        /// child and no queued nested waiter.
        /// </summary>
        /// <param name="scope">On success, the new child scope; otherwise <see langword="null"/>.</param>
        /// <returns><see langword="true"/> if the child was acquired.</returns>
        /// <remarks>
        /// The child borrows this scope's lease: until the child is disposed, this scope's own code must not access
        /// the protected state.
        /// </remarks>
        /// <exception cref="ObjectDisposedException">
        /// <see cref="Dispose"/> has been called on this scope (even if its release is still deferred).
        /// </exception>
        public bool TryLockNested([NotNullWhen(true)] out Scope? scope) => _owner.TryAcquire(this, out scope);

        /// <summary>
        /// Releases this scope, handing its parent's lease to the next waiter queued on the parent (or at the
        /// lock's root). Calling it more than once does nothing; it never throws.
        /// </summary>
        /// <remarks>
        /// <para>If this scope still has an active child or nested waiters queued on it, the call only requests the
        /// release and returns immediately. The queued waiters are still granted in FIFO order; the scope is
        /// released when it has neither an active child nor a queued waiter, and then its parent, if its release
        /// was requested too, is re-examined in the same way (so disposing a chain outermost-first releases it
        /// when the leaf is disposed). Until the scope is released, its lease stays held and strangers waiting
        /// on the lock remain excluded.</para>
        /// <para>From this call on, <see cref="IsActive"/> is <see langword="false"/>, <see cref="EnsureActive"/>
        /// throws <see cref="ObjectDisposedException"/>, and so does any new acquisition through this scope.</para>
        /// </remarks>
        public void Dispose()
        {
            TestHooks.Hit(HookPoint.ScopeBeforeRelease, this);
            _owner.Release(this);
        }
    }
}
