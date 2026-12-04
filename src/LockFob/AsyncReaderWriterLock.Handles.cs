// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using LockFob.Internal;

namespace LockFob;

public sealed partial class AsyncReaderWriterLock
{
    /// <summary>
    /// Releases a read acquisition obtained through <see cref="ReadLockAsync(CancellationToken)"/>,
    /// <see cref="ReadLockAsync(TimeSpan, CancellationToken)"/>,
    /// <see cref="TryReadLockAsync(TimeSpan, CancellationToken)"/> or <see cref="TryReadLock"/>.
    /// </summary>
    /// <remarks>
    /// Each read acquisition carries its own token. Disposing the releaser releases that acquisition only if it
    /// is still active, so disposing a releaser (or a copy of it) more than once never releases another reader.
    /// Disposing a default releaser does nothing. Disposal may happen on any thread and never throws.
    /// </remarks>
    public readonly struct ReadReleaser : IDisposable
    {
        private readonly AsyncReaderWriterLock? _owner;
        private readonly ulong _token;

        internal ReadReleaser(AsyncReaderWriterLock owner, ulong token)
        {
            _owner = owner;
            _token = token;
        }

        /// <summary>Gets a value indicating whether this releaser represents a read acquisition.</summary>
        public bool IsAcquired => _owner is not null;

        /// <summary>
        /// Releases the read acquisition if it is still active, granting queued requests that become
        /// compatible; otherwise does nothing.
        /// </summary>
        public void Dispose() => _owner?.ReleaseRead(_token);
    }

    /// <summary>
    /// Releases a write acquisition obtained through <see cref="WriteLockAsync(CancellationToken)"/>,
    /// <see cref="WriteLockAsync(TimeSpan, CancellationToken)"/>,
    /// <see cref="TryWriteLockAsync(TimeSpan, CancellationToken)"/> or <see cref="TryWriteLock"/>, or by upgrading an
    /// upgradeable read acquisition (<see cref="UpgradeableReadReleaser.UpgradeAsync(CancellationToken)"/> and related
    /// methods).
    /// </summary>
    /// <remarks>
    /// <para>The releaser carries the token of its acquisition. Disposing it releases the lock only if that
    /// acquisition still holds it, so disposing a releaser (or a copy of it) more than once never releases a later
    /// writer. Disposing a default releaser does nothing. Disposal may happen on any thread and never throws.</para>
    /// <para>For a write acquisition obtained by upgrading, disposing returns its holder to upgradeable read mode
    /// (it still holds the upgradeable read lock and may upgrade again). If the upgradeable read releaser is
    /// disposed first, the write access is released with it and this releaser becomes stale.</para>
    /// </remarks>
    public readonly struct WriteReleaser : IDisposable
    {
        private readonly AsyncReaderWriterLock? _owner;
        private readonly ulong _token;

        internal WriteReleaser(AsyncReaderWriterLock owner, ulong token)
        {
            _owner = owner;
            _token = token;
        }

        /// <summary>Gets a value indicating whether this releaser represents a write acquisition.</summary>
        public bool IsAcquired => _owner is not null;

        /// <summary>
        /// Releases the write acquisition if it still holds the lock (returning an upgraded holder to upgradeable
        /// read mode), granting queued requests in FIFO order; otherwise does nothing.
        /// </summary>
        public void Dispose() => _owner?.ReleaseWrite(_token);

        /// <summary>
        /// Atomically converts this write acquisition into a read acquisition: no other writer can acquire the
        /// lock in between. Queued read requests at the head of the queue are then granted together with it; a
        /// queued write request (and everything behind it) keeps waiting.
        /// </summary>
        /// <returns>
        /// A new <see cref="ReadReleaser"/> for the read acquisition; dispose it to release read access.
        /// </returns>
        /// <remarks>
        /// After a successful call this releaser (and every copy of it) is stale: disposing it does nothing, and
        /// calling this method on it again throws. Queued requests granted by the downgrade are completed before
        /// this method returns; their continuations run asynchronously.
        /// </remarks>
        /// <exception cref="InvalidOperationException">
        /// This releaser is a default releaser, its write acquisition was already released or downgraded, or it was
        /// obtained by upgrading an upgradeable read acquisition (dispose it instead to return to upgradeable read
        /// mode). The lock's state is not changed.
        /// </exception>
        public ReadReleaser DowngradeToRead() =>
            _owner is null
                ? throw new InvalidOperationException("A default write releaser does not represent a write acquisition.")
                : _owner.DowngradeWrite(_token);
    }

    /// <summary>
    /// Releases an upgradeable read acquisition obtained through
    /// <see cref="UpgradeableReadLockAsync(CancellationToken)"/>,
    /// <see cref="UpgradeableReadLockAsync(TimeSpan, CancellationToken)"/>,
    /// <see cref="TryUpgradeableReadLockAsync(TimeSpan, CancellationToken)"/> or
    /// <see cref="TryUpgradeableReadLock"/>, and upgrades it to write access.
    /// </summary>
    /// <remarks>
    /// <para><b>Upgrade rules.</b> Only the upgradeable read holder can upgrade, and the upgrade is atomic: the
    /// holder keeps its read access while it waits, so no writer can get in between its read and its write.
    /// While an upgrade is pending, every new request (read, upgradeable read or write) is queued even if it would
    /// be compatible, and the pending upgrade ranks ahead of every queued request; it is granted as soon as the
    /// holder is the only reader. Disposing the resulting <see cref="WriteReleaser"/> returns the holder to
    /// upgradeable read mode, after which it may upgrade again. At most one upgrade per acquisition can be pending
    /// or granted at a time, and a write acquisition obtained by upgrading cannot be downgraded with
    /// <see cref="WriteReleaser.DowngradeToRead"/>. Canceling a pending upgrade, or letting it time out, leaves the
    /// holder in upgradeable read mode.</para>
    /// <para><b>Disposal.</b> Disposing this releaser releases the upgradeable read acquisition if it is still
    /// active: a pending upgrade fails with <see cref="ObjectDisposedException"/>, and a granted upgrade's write
    /// access is released too (its <see cref="WriteReleaser"/> becomes stale). Disposing more than once, or
    /// disposing a default releaser, does nothing. Disposal may happen on any thread and never throws.</para>
    /// <para><b>Deadlocks.</b> The upgrade waits for every plain reader to leave. If the holder (or code it waits
    /// for) also holds a plain read lock, the upgrade never completes.</para>
    /// </remarks>
    public readonly struct UpgradeableReadReleaser : IDisposable
    {
        private readonly AsyncReaderWriterLock? _owner;
        private readonly ulong _token;

        internal UpgradeableReadReleaser(AsyncReaderWriterLock owner, ulong token)
        {
            _owner = owner;
            _token = token;
        }

        /// <summary>Gets a value indicating whether this releaser represents an upgradeable read acquisition.</summary>
        public bool IsAcquired => _owner is not null;

        /// <summary>
        /// Releases the upgradeable read acquisition (and its pending or granted upgrade, see the type remarks) if
        /// it is still active, granting queued requests that become compatible; otherwise does nothing.
        /// </summary>
        public void Dispose() => _owner?.ReleaseUpgradeable(_token);

        /// <summary>Upgrades this acquisition to write access, waiting for the other readers to leave.</summary>
        /// <param name="cancellationToken">A token that cancels the wait.</param>
        /// <returns>
        /// A task that completes with a <see cref="WriteReleaser"/> once write access is granted; dispose it to
        /// return to upgradeable read mode. Completes synchronously when this holder is the only reader.
        /// </returns>
        /// <remarks>See the type remarks for the upgrade rules and the deadlock to avoid.</remarks>
        /// <exception cref="InvalidOperationException">
        /// This releaser is a default releaser or its acquisition was released, or the acquisition already has a
        /// pending or granted upgrade. Thrown synchronously, without changing state.
        /// </exception>
        /// <exception cref="OperationCanceledException">
        /// <paramref name="cancellationToken"/> was canceled before write access was granted (also when it is
        /// already canceled on entry). The holder keeps upgradeable read access.
        /// </exception>
        /// <exception cref="ObjectDisposedException">
        /// This releaser was disposed while the upgrade was pending.
        /// </exception>
        [SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "See ReadLockAsync(CancellationToken).")]
        public ValueTask<WriteReleaser> UpgradeAsync(CancellationToken cancellationToken = default) =>
            Owner.UpgradeAsync(_token, Timeout.InfiniteTimeSpan, throwOnTimeout: true, cancellationToken);

        /// <summary>
        /// Upgrades this acquisition to write access, waiting for the other readers to leave, and fails with
        /// <see cref="TimeoutException"/> if write access is not granted within <paramref name="timeout"/>.
        /// </summary>
        /// <param name="timeout">
        /// How long to wait: <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely,
        /// <see cref="TimeSpan.Zero"/> to try only once, or a value up to 4294967294 milliseconds. Measured with the
        /// lock's <see cref="TimeProvider"/>.
        /// </param>
        /// <param name="cancellationToken">A token that cancels the wait.</param>
        /// <returns>
        /// A task that completes with a <see cref="WriteReleaser"/> once write access is granted; dispose it to
        /// return to upgradeable read mode.
        /// </returns>
        /// <remarks>
        /// If write access is granted at the same moment the timeout elapses or the token is canceled, exactly one
        /// outcome wins. On failure the holder keeps upgradeable read access. See the type remarks for the upgrade
        /// rules.
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="timeout"/> is out of range. Thrown synchronously, before any other check.
        /// </exception>
        /// <exception cref="InvalidOperationException">
        /// This releaser is a default releaser or its acquisition was released, or the acquisition already has a
        /// pending or granted upgrade. Thrown synchronously, without changing state.
        /// </exception>
        /// <exception cref="TimeoutException">Write access was not granted within <paramref name="timeout"/>.</exception>
        /// <exception cref="OperationCanceledException">
        /// <paramref name="cancellationToken"/> was canceled before write access was granted.
        /// </exception>
        /// <exception cref="ObjectDisposedException">
        /// This releaser was disposed while the upgrade was pending.
        /// </exception>
        [SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "See ReadLockAsync(CancellationToken).")]
        public ValueTask<WriteReleaser> UpgradeAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Validation.ThrowIfInvalidTimeout(timeout, nameof(timeout));
            return Owner.UpgradeAsync(_token, timeout, throwOnTimeout: true, cancellationToken);
        }

        /// <summary>
        /// Tries to upgrade this acquisition to write access, waiting for the other readers to leave for at most
        /// <paramref name="timeout"/>.
        /// </summary>
        /// <param name="timeout">
        /// How long to wait: <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely,
        /// <see cref="TimeSpan.Zero"/> to try only once, or a value up to 4294967294 milliseconds. Measured with the
        /// lock's <see cref="TimeProvider"/>.
        /// </param>
        /// <param name="cancellationToken">A token that cancels the wait.</param>
        /// <returns>
        /// A task that completes with an acquired <see cref="WriteReleaser"/> once write access is granted, or with
        /// a releaser whose <see cref="WriteReleaser.IsAcquired"/> is <see langword="false"/> if the timeout elapsed
        /// first (the holder keeps upgradeable read access).
        /// </returns>
        /// <remarks>See the type remarks for the upgrade rules and the deadlock to avoid.</remarks>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="timeout"/> is out of range. Thrown synchronously, before any other check.
        /// </exception>
        /// <exception cref="InvalidOperationException">
        /// This releaser is a default releaser or its acquisition was released, or the acquisition already has a
        /// pending or granted upgrade. Thrown synchronously, without changing state.
        /// </exception>
        /// <exception cref="OperationCanceledException">
        /// <paramref name="cancellationToken"/> was canceled before write access was granted.
        /// </exception>
        /// <exception cref="ObjectDisposedException">
        /// This releaser was disposed while the upgrade was pending.
        /// </exception>
        public ValueTask<WriteReleaser> TryUpgradeAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Validation.ThrowIfInvalidTimeout(timeout, nameof(timeout));
            return Owner.UpgradeAsync(_token, timeout, throwOnTimeout: false, cancellationToken);
        }

        /// <summary>Upgrades this acquisition to write access only if this holder is the only reader.</summary>
        /// <param name="releaser">
        /// On success, the releaser to dispose to return to upgradeable read mode; otherwise a default releaser.
        /// </param>
        /// <returns><see langword="true"/> if write access was acquired.</returns>
        /// <remarks>
        /// Never waits and never creates a timer. On failure the holder keeps upgradeable read access and no
        /// upgrade is left pending.
        /// </remarks>
        /// <exception cref="InvalidOperationException">
        /// This releaser is a default releaser or its acquisition was released, or the acquisition already has a
        /// pending or granted upgrade.
        /// </exception>
        public bool TryUpgrade(out WriteReleaser releaser) => Owner.TryUpgrade(_token, out releaser);

        private AsyncReaderWriterLock Owner =>
            _owner ?? throw new InvalidOperationException("A default upgradeable read releaser does not represent an upgradeable read acquisition.");
    }
}
