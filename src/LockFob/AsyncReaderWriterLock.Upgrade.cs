// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using LockFob.Internal;

namespace LockFob;

public sealed partial class AsyncReaderWriterLock
{
    /// <summary>Gets a value indicating whether an upgradeable read holder exists (whether or not it has upgraded).</summary>
    /// <remarks>The value is a snapshot and may be stale as soon as it is returned.</remarks>
    public bool IsUpgradeableReadHeld
    {
        get
        {
            lock (_sync)
            {
                return _upgradeableToken != 0;
            }
        }
    }

    /// <summary>
    /// Acquires the lock in upgradeable read mode, waiting in FIFO order if necessary. An upgradeable read
    /// coexists with plain readers but not with another upgradeable read or a writer, and its holder may later
    /// upgrade it to write access atomically with <see cref="UpgradeableReadReleaser.UpgradeAsync(CancellationToken)"/>.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns>
    /// A task that completes with an <see cref="UpgradeableReadReleaser"/> once upgradeable read access is
    /// granted; dispose it to release. Completes synchronously when no writer and no upgradeable read holder
    /// holds the lock and no one is queued.
    /// </returns>
    /// <remarks>
    /// A holder of an upgradeable read lock must not call this method and await the result: the request waits
    /// for the caller's own acquisition and never completes (see the type remarks).
    /// </remarks>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was canceled before access was granted (also when it is already
    /// canceled on entry, even if the lock is available).
    /// </exception>
    [SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "See ReadLockAsync(CancellationToken).")]
    public ValueTask<UpgradeableReadReleaser> UpgradeableReadLockAsync(CancellationToken cancellationToken = default) =>
        AcquireUpgradeableAsync(Timeout.InfiniteTimeSpan, throwOnTimeout: true, cancellationToken);

    /// <summary>
    /// Acquires the lock in upgradeable read mode, waiting in FIFO order if necessary, and fails with
    /// <see cref="TimeoutException"/> if access is not granted within <paramref name="timeout"/>.
    /// </summary>
    /// <param name="timeout">
    /// How long to wait: <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely, <see cref="TimeSpan.Zero"/>
    /// to try only once (failing immediately, without queuing, if access is not available), or a value up to
    /// 4294967294 milliseconds. Measured with the lock's <see cref="TimeProvider"/>.
    /// </param>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns>
    /// A task that completes with an <see cref="UpgradeableReadReleaser"/> once access is granted; dispose it
    /// to release.
    /// </returns>
    /// <remarks>
    /// <para>If access is granted at the same moment the timeout elapses or the token is canceled, exactly one
    /// outcome wins: either the task completes with an acquired releaser (which the caller then owns and must
    /// dispose) or it fails and the caller never held the lock.</para>
    /// <para>A waiting call creates its timeout timer with the lock's <see cref="TimeProvider"/> before
    /// returning. If the time provider throws, the exception propagates synchronously from this call and no
    /// request is left queued.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="timeout"/> is negative (other than <see cref="Timeout.InfiniteTimeSpan"/>) or greater
    /// than 4294967294 milliseconds. Thrown synchronously, before any other check and without changing state.
    /// </exception>
    /// <exception cref="TimeoutException">Access was not granted within <paramref name="timeout"/>.</exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was canceled before access was granted (also when it is already
    /// canceled on entry, even if the lock is available).
    /// </exception>
    [SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "See ReadLockAsync(CancellationToken).")]
    public ValueTask<UpgradeableReadReleaser> UpgradeableReadLockAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Validation.ThrowIfInvalidTimeout(timeout, nameof(timeout));
        return AcquireUpgradeableAsync(timeout, throwOnTimeout: true, cancellationToken);
    }

    /// <summary>
    /// Tries to acquire the lock in upgradeable read mode, waiting in FIFO order for at most
    /// <paramref name="timeout"/>.
    /// </summary>
    /// <param name="timeout">
    /// How long to wait: <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely, <see cref="TimeSpan.Zero"/>
    /// to try only once (completing immediately, without queuing, if access is not available), or a value up to
    /// 4294967294 milliseconds. Measured with the lock's <see cref="TimeProvider"/>.
    /// </param>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns>
    /// A task that completes with an acquired <see cref="UpgradeableReadReleaser"/> once access is granted, or
    /// with a releaser whose <see cref="UpgradeableReadReleaser.IsAcquired"/> is <see langword="false"/> if the
    /// timeout elapsed first.
    /// </returns>
    /// <remarks>
    /// <para>If access is granted at the same moment the timeout elapses or the token is canceled, exactly one
    /// outcome wins: either the task completes with an acquired releaser (which the caller then owns and must
    /// dispose) or the caller never held the lock.</para>
    /// <para>A waiting call creates its timeout timer with the lock's <see cref="TimeProvider"/> before
    /// returning. If the time provider throws, the exception propagates synchronously from this call and no
    /// request is left queued.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="timeout"/> is negative (other than <see cref="Timeout.InfiniteTimeSpan"/>) or greater
    /// than 4294967294 milliseconds. Thrown synchronously, before any other check and without changing state.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was canceled before access was granted (also when it is already
    /// canceled on entry, even if the lock is available).
    /// </exception>
    public ValueTask<UpgradeableReadReleaser> TryUpgradeableReadLockAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Validation.ThrowIfInvalidTimeout(timeout, nameof(timeout));
        return AcquireUpgradeableAsync(timeout, throwOnTimeout: false, cancellationToken);
    }

    /// <summary>
    /// Acquires the lock in upgradeable read mode only if no writer and no upgradeable read holder holds it, no
    /// upgrade is pending and no one is queued.
    /// </summary>
    /// <param name="releaser">
    /// On success, the releaser to dispose to release upgradeable read access; otherwise a default releaser
    /// whose <see cref="UpgradeableReadReleaser.IsAcquired"/> is <see langword="false"/>.
    /// </param>
    /// <returns><see langword="true"/> if upgradeable read access was acquired.</returns>
    /// <remarks>Never waits, never queues and never creates a timer.</remarks>
    public bool TryUpgradeableReadLock(out UpgradeableReadReleaser releaser)
    {
        lock (_sync)
        {
            if (TryAcquireLocked(RwMode.Upgradeable, out ulong token))
            {
                releaser = new UpgradeableReadReleaser(this, token);
                return true;
            }
        }

        releaser = default;
        return false;
    }

    /// <summary>
    /// Number of readers: plain read acquisitions plus the upgradeable read holder while it has not upgraded.
    /// Caller holds <see cref="_sync"/>.
    /// </summary>
    private int ReaderCountLocked() =>
        _readTokens.Count + (_upgradeableToken != 0 && _upgradedWriteToken == 0 ? 1 : 0);

    /// <summary>
    /// Whether the pending upgrade (if any) can be granted now: its holder is the only reader. A pending upgrade
    /// implies an upgradeable read holder that has not upgraded, hence no writer. Caller holds <see cref="_sync"/>.
    /// </summary>
    private bool CanGrantUpgradeLocked() => _pendingUpgrade is not null && _readTokens.Count == 0;

    /// <summary>Clears the pending upgrade (it is no longer waiting). Caller holds <see cref="_sync"/>.</summary>
    private void DetachPendingUpgradeLocked()
    {
        _pendingUpgrade!.IsQueued = false;
        _pendingUpgrade = null;
    }

    /// <summary>
    /// Makes the upgradeable read holder the writer and returns the new write token. The holder keeps
    /// <see cref="_upgradeableToken"/>. Caller holds <see cref="_sync"/> and has checked compatibility.
    /// </summary>
    private ulong EnterUpgradedWriteLocked()
    {
        ulong token = EnterLocked(RwMode.Write);
        _upgradedWriteToken = token;
        return token;
    }

    /// <summary>
    /// Throws unless <paramref name="upgradeableToken"/> is the active upgradeable read acquisition and it has no
    /// pending or granted upgrade. Caller holds <see cref="_sync"/>.
    /// </summary>
    private void ThrowIfCannotUpgradeLocked(ulong upgradeableToken)
    {
        if (upgradeableToken == 0 || upgradeableToken != _upgradeableToken)
        {
            throw new InvalidOperationException("The upgradeable read releaser does not represent the active upgradeable read acquisition (it is default or released).");
        }

        if (_pendingUpgrade is not null || _upgradedWriteToken != 0)
        {
            throw new InvalidOperationException("The upgradeable read acquisition already has a pending or granted upgrade.");
        }
    }

    /// <summary>Shared upgradeable read acquisition path. Keep in sync with <see cref="AcquireReadAsync"/>.</summary>
    private ValueTask<UpgradeableReadReleaser> AcquireUpgradeableAsync(TimeSpan timeout, bool throwOnTimeout, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new ValueTask<UpgradeableReadReleaser>(Task.FromCanceled<UpgradeableReadReleaser>(cancellationToken));
        }

        UpgradeableWaiter? waiter = null;
        lock (_sync)
        {
            if (TryAcquireLocked(RwMode.Upgradeable, out ulong token))
            {
                return new ValueTask<UpgradeableReadReleaser>(new UpgradeableReadReleaser(this, token));
            }

            if (timeout != TimeSpan.Zero)
            {
                waiter = RentUpgradeableWaiter();
                waiter.ThrowOnTimeout = throwOnTimeout;
                _queue.Enqueue(waiter);
            }
        }

        return waiter is null
            ? FailImmediately<UpgradeableReadReleaser>(throwOnTimeout)
            : WaitAsync(waiter, timeout, cancellationToken);
    }

    /// <summary>
    /// Upgrades the upgradeable read acquisition <paramref name="upgradeableToken"/> to write access;
    /// <paramref name="timeout"/> is already validated. Order of checks as in AsyncLock (after the misuse
    /// check): canceled token, fast path (the holder is the only reader), zero timeout (fails without a waiter
    /// or timer), then become the pending upgrade and arm.
    /// </summary>
    /// <exception cref="InvalidOperationException">See <see cref="ThrowIfCannotUpgradeLocked"/>.</exception>
    private ValueTask<WriteReleaser> UpgradeAsync(ulong upgradeableToken, TimeSpan timeout, bool throwOnTimeout, CancellationToken cancellationToken)
    {
        UpgradeWaiter? waiter = null;
        lock (_sync)
        {
            ThrowIfCannotUpgradeLocked(upgradeableToken);

            if (cancellationToken.IsCancellationRequested)
            {
                return new ValueTask<WriteReleaser>(Task.FromCanceled<WriteReleaser>(cancellationToken));
            }

            // The holder never loses read access: it becomes the writer directly, ahead of every queued request.
            if (_readTokens.Count == 0)
            {
                return new ValueTask<WriteReleaser>(new WriteReleaser(this, EnterUpgradedWriteLocked()));
            }

            if (timeout != TimeSpan.Zero)
            {
                waiter = new UpgradeWaiter(this) { ThrowOnTimeout = throwOnTimeout, IsQueued = true };
                _pendingUpgrade = waiter;
            }
        }

        return waiter is null
            ? FailImmediately<WriteReleaser>(throwOnTimeout)
            : WaitAsync(waiter, timeout, cancellationToken);
    }

    /// <summary>Immediate upgrade: succeeds only if the holder is the only reader.</summary>
    /// <exception cref="InvalidOperationException">See <see cref="ThrowIfCannotUpgradeLocked"/>.</exception>
    private bool TryUpgrade(ulong upgradeableToken, out WriteReleaser releaser)
    {
        lock (_sync)
        {
            ThrowIfCannotUpgradeLocked(upgradeableToken);
            if (_readTokens.Count == 0)
            {
                releaser = new WriteReleaser(this, EnterUpgradedWriteLocked());
                return true;
            }
        }

        releaser = default;
        return false;
    }

    /// <summary>
    /// Releases an upgradeable read acquisition; a stale, repeated or zero token changes nothing. A pending
    /// upgrade is failed with <see cref="ObjectDisposedException"/>; a granted one is released with it (its
    /// write releaser becomes stale).
    /// </summary>
    private void ReleaseUpgradeable(ulong token)
    {
        UpgradeWaiter? abandoned = null;
        bool abandonedArmed = false;
        List<Grant>? granted;
        lock (_sync)
        {
            if (token == 0 || token != _upgradeableToken)
            {
                return;
            }

            if (_pendingUpgrade is { } pending)
            {
                abandoned = pending;
                abandonedArmed = pending.Armed;
                DetachPendingUpgradeLocked();
            }

            if (_upgradedWriteToken != 0)
            {
                _writeToken = 0;
                _upgradedWriteToken = 0;
            }

            _upgradeableToken = 0;
            granted = CollectGrantsLocked();
        }

        abandoned?.CompleteAbandoned(abandonedArmed);
        CompleteGrants(granted);
    }

    private sealed class UpgradeableWaiter(AsyncReaderWriterLock owner) : RwWaiter<UpgradeableReadReleaser>(owner)
    {
        public override RwMode Mode => RwMode.Upgradeable;

        protected override UpgradeableReadReleaser CreateHandle(AsyncReaderWriterLock owner, ulong token) => new(owner, token);
    }

    /// <summary>
    /// The pending upgrade of the upgradeable read holder. It is never in the queue: it waits in
    /// <see cref="_pendingUpgrade"/>, and <see cref="IWaiterNode.IsQueued"/> mirrors whether it is still pending
    /// (so arming sees it like a queued request). It is granted as a write acquisition (<see cref="Grant"/>).
    /// </summary>
    private sealed class UpgradeWaiter : RwWaiter<WriteReleaser>
    {
        private readonly AsyncReaderWriterLock _lock;

        public UpgradeWaiter(AsyncReaderWriterLock owner)
            : base(owner)
        {
            _lock = owner;
        }

        public override RwMode Mode => RwMode.Write;

        /// <summary>Withdraws the upgrade if it is still pending. Caller holds the owner's <see cref="_sync"/>.</summary>
        internal override bool RemoveLocked()
        {
            if (!ReferenceEquals(_lock._pendingUpgrade, this))
            {
                return false;
            }

            _lock.DetachPendingUpgradeLocked();
            return true;
        }

        /// <summary>
        /// Fails the upgrade because its upgradeable read acquisition was released while it was pending. The
        /// caller detached it under the lock and captured <paramref name="armed"/> there; call after leaving it.
        /// </summary>
        public void CompleteAbandoned(bool armed)
        {
            TestHooks.Hit(HookPoint.BeforeAbortComplete, this);

            // Complete first, then disarm (same order as a grant or abort).
            TrySetException(new ObjectDisposedException(
                nameof(UpgradeableReadReleaser),
                "The upgradeable read lock was released while its upgrade was pending."));

            if (armed)
            {
                WaitArming.Disarm(this, fromCancellationCallback: false);
            }

            CompleterDone();
        }

        protected override WriteReleaser CreateHandle(AsyncReaderWriterLock owner, ulong token) => new(owner, token);
    }
}
