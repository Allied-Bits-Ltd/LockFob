// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using LockFob.Internal;

namespace LockFob;

/// <summary>
/// An asynchronous reader/writer lock with task-fair, first-in-first-out ordering: any number of readers may
/// hold it together, a writer holds it exclusively.
/// </summary>
/// <remarks>
/// <para><b>Ordering policy.</b> Read and write requests wait in a single FIFO queue. Whenever the lock is
/// released or a queued request leaves (cancellation or timeout), the oldest queued requests are granted
/// for as long as they are compatible with the current holders, stopping at the first one that is not:
/// nothing behind it is granted. A run of readers at the head of the queue therefore enters together, a
/// reader never overtakes a queued writer, and neither readers nor writers can be starved by a continuous
/// stream of the other kind. <see cref="TryReadLock"/> and <see cref="TryWriteLock"/> succeed only when the
/// request is compatible with the current holders and no one is queued.</para>
/// <para><b>Modes.</b> Read (R): any number of holders. Upgradeable read (U): read access plus the right to
/// upgrade to write access atomically; at most one holder at a time. Write (W): exclusive. A request is compatible
/// with the current holders as follows:</para>
/// <list type="table">
/// <listheader><term>Current holders</term><description>Compatible requests</description></listheader>
/// <item><term>none</term><description>R, U, W</description></item>
/// <item><term>R only</term><description>R, U</description></item>
/// <item><term>U (with or without R)</term><description>R</description></item>
/// <item><term>W (including an upgraded U)</term><description>none</description></item>
/// </list>
/// <para>Upgradeable requests take part in the same FIFO policy: a U request at the head of the queue that waits
/// for the current U holder blocks everything behind it. The U holder counts as one reader in
/// <see cref="CurrentReadCount"/> and <see cref="IsReadHeld"/>. While the U holder's upgrade is pending it ranks
/// ahead of every queued request, and every new request is queued even if it would be compatible; see
/// <see cref="UpgradeableReadReleaser"/> for the upgrade rules. <see cref="TryUpgradeableReadLock"/> follows the
/// same no-barging rule as <see cref="TryReadLock"/>.</para>
/// <para>Continuations of granted waits always run asynchronously; they never run inline on the thread
/// that releases the lock, and they run in the execution context captured by the awaiting code.</para>
/// <para><b>No recursion.</b> The lock has no notion of owning thread or flow: a holder that requests the
/// lock again makes an ordinary new request. In particular, a reader that requests another read lock while
/// a writer is queued waits behind that writer, which in turn waits for the first read lock to be released;
/// awaiting such a nested request never completes. Likewise, an upgradeable read holder that also holds a
/// plain read lock waits forever for its own upgrade, and a holder of any mode that requests write access (other
/// than by upgrading) waits for itself. Do not acquire the lock recursively. Releasers may be
/// disposed on any thread.</para>
/// </remarks>
/// <example>
/// <para>Share read access, and upgrade atomically when a change turns out to be needed:</para>
/// <code language="csharp">
/// var rw = new AsyncReaderWriterLock();
///
/// using (await rw.ReadLockAsync(cancellationToken))
/// {
///     // any number of readers at once
/// }
///
/// using (var upgradeable = await rw.UpgradeableReadLockAsync(cancellationToken))
/// {
///     // read first, then upgrade atomically if a change is needed
///     using (await upgradeable.UpgradeAsync(cancellationToken))
///     {
///         // exclusive access
///     }
/// }
/// </code>
/// <para>Write, then keep reading without letting another writer in between:</para>
/// <code language="csharp">
/// using (var writer = await rw.WriteLockAsync(cancellationToken))
/// {
///     // update the shared state
///
///     using (writer.DowngradeToRead())
///     {
///         // keep reading; no other writer could have run in between
///     }
/// }
/// </code>
/// </example>
public sealed partial class AsyncReaderWriterLock
{
    private readonly SyncLock _sync = new();
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Tokens of the active plain read acquisitions (the upgradeable read holder is tracked separately in
    /// <see cref="_upgradeableToken"/>). Guarded by <see cref="_sync"/>.
    /// </summary>
    /// <remarks>
    /// The set never shrinks: its capacity stays at the peak number of concurrent plain readers for the lifetime
    /// of the lock (a deliberate trade-off; trimming would cost a rehash on the release path).
    /// </remarks>
    private readonly HashSet<ulong> _readTokens = [];

    /// <summary>Token of the active write acquisition; 0 when not write-held. Guarded by <see cref="_sync"/>.</summary>
    private ulong _writeToken;

    /// <summary>Pending requests in arrival order. Guarded by <see cref="_sync"/>. Mutable struct: never copy.</summary>
    private WaiterQueue<IRwWaiter> _queue;

    /// <summary>Last token handed out (all modes share the sequence; never 0). Guarded by <see cref="_sync"/>.</summary>
    private ulong _lastToken;

    /// <summary>
    /// Token of the active upgradeable read acquisition; 0 when there is none. It stays set while that holder
    /// has a pending or granted upgrade. Guarded by <see cref="_sync"/>.
    /// </summary>
    private ulong _upgradeableToken;

    /// <summary>
    /// The upgradeable read holder's pending upgrade; <see langword="null"/> when none is pending. While set,
    /// it ranks ahead of every queued request and no request is granted. Guarded by <see cref="_sync"/>.
    /// </summary>
    private UpgradeWaiter? _pendingUpgrade;

    /// <summary>
    /// Token of the active write acquisition when it was obtained by upgrading (then equal to
    /// <see cref="_writeToken"/>); 0 otherwise. Guarded by <see cref="_sync"/>.
    /// </summary>
    private ulong _upgradedWriteToken;

    /// <summary>Creates a lock that uses <see cref="TimeProvider.System"/> for timeouts.</summary>
    public AsyncReaderWriterLock()
        : this(TimeProvider.System)
    {
    }

    /// <summary>Creates a lock that uses <paramref name="timeProvider"/> for timeouts.</summary>
    /// <param name="timeProvider">The time provider used to create timeout timers.</param>
    /// <exception cref="ArgumentNullException"><paramref name="timeProvider"/> is <see langword="null"/>.</exception>
    public AsyncReaderWriterLock(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <summary>The access mode of a request.</summary>
    internal enum RwMode
    {
        Read,
        Write,
        Upgradeable,
    }

    /// <summary>A queued request of any mode; all modes share one FIFO queue.</summary>
    internal interface IRwWaiter : IWaiterNode
    {
        RwMode Mode { get; }

        /// <summary>
        /// Gets the waiter's <see cref="Waiter{T}.Armed"/> flag. Read only under the lock (the grantor captures
        /// it when dequeuing and passes it to <see cref="CompleteGranted"/>).
        /// </summary>
        bool IsArmed { get; }

        /// <summary>
        /// Completes a request that was dequeued and granted under the lock with <paramref name="token"/>.
        /// Called only after leaving the lock.
        /// </summary>
        /// <param name="token">The token of the acquisition the request now holds.</param>
        /// <param name="armed">
        /// The waiter's <see cref="Waiter{T}.Armed"/> flag, captured under the lock when it was dequeued: if
        /// set, this call disarms it.
        /// </param>
        void CompleteGranted(ulong token, bool armed);
    }

    /// <summary>A request dequeued and granted under the lock, to be completed after leaving it.</summary>
    internal readonly struct Grant(IRwWaiter waiter, ulong token, bool armed)
    {
        /// <summary>Gets the granted request.</summary>
        public IRwWaiter Waiter { get; } = waiter;

        /// <summary>Gets the token of its acquisition.</summary>
        public ulong Token { get; } = token;

        /// <summary>Gets its <see cref="Waiter{T}.Armed"/> flag, captured under the lock.</summary>
        public bool Armed { get; } = armed;
    }

    /// <summary>
    /// Gets a value indicating whether at least one reader holds the lock (an upgradeable read holder that has
    /// not upgraded counts as a reader).
    /// </summary>
    /// <remarks>The value is a snapshot and may be stale as soon as it is returned.</remarks>
    public bool IsReadHeld
    {
        get
        {
            lock (_sync)
            {
                return ReaderCountLocked() > 0;
            }
        }
    }

    /// <summary>Gets a value indicating whether a writer holds the lock.</summary>
    /// <remarks>The value is a snapshot and may be stale as soon as it is returned.</remarks>
    public bool IsWriteHeld
    {
        get
        {
            lock (_sync)
            {
                return _writeToken != 0;
            }
        }
    }

    /// <summary>
    /// Gets the number of active read acquisitions. The upgradeable read holder counts as exactly one reader,
    /// except while its upgrade is granted (the lock is then write-held and the holder is not counted).
    /// </summary>
    /// <remarks>The value is a snapshot and may be stale as soon as it is returned.</remarks>
    public int CurrentReadCount
    {
        get
        {
            lock (_sync)
            {
                return ReaderCountLocked();
            }
        }
    }

    /// <summary>Gets the number of queued requests (diagnostic snapshot, taken under the lock).</summary>
    internal int QueuedCount
    {
        get
        {
            lock (_sync)
            {
                return _queue.Count;
            }
        }
    }

    /// <summary>
    /// Returns a diagnostic snapshot, taken under the lock: writer token (and whether it was upgraded), plain
    /// reader tokens, upgradeable reader token, pending upgrade, and queued request modes in arrival order.
    /// </summary>
    internal StateDump Describe()
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var sb = new System.Text.StringBuilder("AsyncReaderWriterLock: ");
        bool grantable;
        lock (_sync)
        {
            _ = sb.Append("writer=").Append(StateDump.FormatToken(_writeToken));
            if (_upgradedWriteToken != 0)
            {
                _ = sb.Append("(upgraded)");
            }

            _ = sb.Append(" upgradeable=").Append(StateDump.FormatToken(_upgradeableToken))
                .Append(" pendingUpgrade=").Append(_pendingUpgrade is null ? "no" : "yes")
                .Append(" readers=").Append(_readTokens.Count.ToString(inv)).Append(" [");
            int i = 0;
            foreach (ulong t in _readTokens)
            {
                if (i++ == StateDump.MaxItems)
                {
                    _ = sb.Append(" ...");
                    break;
                }

                _ = sb.Append(i == 1 ? string.Empty : " ").Append(StateDump.FormatToken(t));
            }

            _ = sb.Append("] queued=").Append(_queue.Count.ToString(inv)).Append(" [");
            i = 0;
            for (var node = (IRwWaiter?)_queue.Head; node is not null; node = (IRwWaiter?)node.Next)
            {
                if (i++ == StateDump.MaxItems)
                {
                    _ = sb.Append(" ...");
                    break;
                }

                _ = sb.Append(i == 1 ? string.Empty : " ").Append(node.Mode switch
                {
                    RwMode.Read => "R",
                    RwMode.Write => "W",
                    _ => "U",
                });
            }

            _ = sb.Append(']');
            grantable = CanGrantUpgradeLocked() || (_queue.Head is { } head && CanEnterLocked(head.Mode));
        }

        if (grantable)
        {
            _ = sb.Append(" GRANTABLE-WAITER-NOT-GRANTED");
        }

        return new StateDump(sb.ToString(), grantable);
    }

    /// <summary>Acquires the lock for reading, waiting in FIFO order if necessary.</summary>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns>
    /// A task that completes with a <see cref="ReadReleaser"/> once read access is granted; dispose it to
    /// release. Completes synchronously when no writer holds the lock and no one is queued.
    /// </returns>
    /// <remarks>
    /// A holder of this lock must not call this method and await the result: if a writer is queued, the
    /// request waits behind it and never completes (see the type remarks).
    /// </remarks>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was canceled before read access was granted (also when it is
    /// already canceled on entry, even if the lock is available).
    /// </exception>
    [SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "API shape fixed by the design; the overloads differ in their first required parameter (CancellationToken vs TimeSpan), so no call is ambiguous.")]
    public ValueTask<ReadReleaser> ReadLockAsync(CancellationToken cancellationToken = default) =>
        AcquireReadAsync(Timeout.InfiniteTimeSpan, throwOnTimeout: true, cancellationToken);

    /// <summary>
    /// Acquires the lock for reading, waiting in FIFO order if necessary, and fails with
    /// <see cref="TimeoutException"/> if read access is not granted within <paramref name="timeout"/>.
    /// </summary>
    /// <param name="timeout">
    /// How long to wait: <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely, <see cref="TimeSpan.Zero"/>
    /// to try only once (failing immediately, without queuing, if read access is not available), or a value up
    /// to 4294967294 milliseconds. Measured with the lock's <see cref="TimeProvider"/>.
    /// </param>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns>
    /// A task that completes with a <see cref="ReadReleaser"/> once read access is granted; dispose it to
    /// release. Completes synchronously when no writer holds the lock and no one is queued.
    /// </returns>
    /// <remarks>
    /// <para>If read access is granted at the same moment the timeout elapses or the token is canceled, exactly
    /// one outcome wins: either the task completes with an acquired releaser (which the caller then owns and
    /// must dispose) or it fails and the caller never held the lock.</para>
    /// <para>A waiting call creates its timeout timer with the lock's <see cref="TimeProvider"/> before
    /// returning. If the time provider throws, the exception propagates synchronously from this call (not
    /// through the returned task) and no request is left queued.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="timeout"/> is negative (other than <see cref="Timeout.InfiniteTimeSpan"/>) or greater
    /// than 4294967294 milliseconds. Thrown synchronously, before any other check and without changing state.
    /// </exception>
    /// <exception cref="TimeoutException">Read access was not granted within <paramref name="timeout"/>.</exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was canceled before read access was granted (also when it is
    /// already canceled on entry, even if the lock is available).
    /// </exception>
    [SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "See ReadLockAsync(CancellationToken).")]
    public ValueTask<ReadReleaser> ReadLockAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Validation.ThrowIfInvalidTimeout(timeout, nameof(timeout));
        return AcquireReadAsync(timeout, throwOnTimeout: true, cancellationToken);
    }

    /// <summary>
    /// Tries to acquire the lock for reading, waiting in FIFO order for at most <paramref name="timeout"/>.
    /// </summary>
    /// <param name="timeout">
    /// How long to wait: <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely, <see cref="TimeSpan.Zero"/>
    /// to try only once (completing immediately, without queuing, if read access is not available), or a value
    /// up to 4294967294 milliseconds. Measured with the lock's <see cref="TimeProvider"/>.
    /// </param>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns>
    /// A task that completes with an acquired <see cref="ReadReleaser"/> once read access is granted, or with a
    /// releaser whose <see cref="ReadReleaser.IsAcquired"/> is <see langword="false"/> if the timeout elapsed
    /// first. Completes synchronously when no writer holds the lock and no one is queued.
    /// </returns>
    /// <remarks>
    /// <para>If read access is granted at the same moment the timeout elapses or the token is canceled, exactly
    /// one outcome wins: either the task completes with an acquired releaser (which the caller then owns and
    /// must dispose) or the caller never held the lock.</para>
    /// <para>A waiting call creates its timeout timer with the lock's <see cref="TimeProvider"/> before
    /// returning. If the time provider throws, the exception propagates synchronously from this call (not
    /// through the returned task) and no request is left queued.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="timeout"/> is negative (other than <see cref="Timeout.InfiniteTimeSpan"/>) or greater
    /// than 4294967294 milliseconds. Thrown synchronously, before any other check and without changing state.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was canceled before read access was granted (also when it is
    /// already canceled on entry, even if the lock is available).
    /// </exception>
    public ValueTask<ReadReleaser> TryReadLockAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Validation.ThrowIfInvalidTimeout(timeout, nameof(timeout));
        return AcquireReadAsync(timeout, throwOnTimeout: false, cancellationToken);
    }

    /// <summary>Acquires the lock for reading only if no writer holds it and no one is queued.</summary>
    /// <param name="releaser">
    /// On success, the releaser to dispose to release read access; otherwise a default releaser whose
    /// <see cref="ReadReleaser.IsAcquired"/> is <see langword="false"/>.
    /// </param>
    /// <returns><see langword="true"/> if read access was acquired.</returns>
    /// <remarks>
    /// Never waits, never queues and never creates a timer. Fails while anyone is queued or an upgrade is
    /// pending, even if the request would be compatible with the current holders.
    /// </remarks>
    public bool TryReadLock(out ReadReleaser releaser)
    {
        lock (_sync)
        {
            if (TryAcquireLocked(RwMode.Read, out ulong token))
            {
                releaser = new ReadReleaser(this, token);
                return true;
            }
        }

        releaser = default;
        return false;
    }

    /// <summary>Acquires the lock for writing (exclusively), waiting in FIFO order if necessary.</summary>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns>
    /// A task that completes with a <see cref="WriteReleaser"/> once write access is granted; dispose it to
    /// release. Completes synchronously when the lock is not held and no one is queued.
    /// </returns>
    /// <remarks>
    /// A holder of this lock (in any mode) must not call this method and await the result: the request waits
    /// for the caller's own acquisition and never completes.
    /// </remarks>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was canceled before write access was granted (also when it is
    /// already canceled on entry, even if the lock is available).
    /// </exception>
    [SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "See ReadLockAsync(CancellationToken).")]
    public ValueTask<WriteReleaser> WriteLockAsync(CancellationToken cancellationToken = default) =>
        AcquireWriteAsync(Timeout.InfiniteTimeSpan, throwOnTimeout: true, cancellationToken);

    /// <summary>
    /// Acquires the lock for writing (exclusively), waiting in FIFO order if necessary, and fails with
    /// <see cref="TimeoutException"/> if write access is not granted within <paramref name="timeout"/>.
    /// </summary>
    /// <param name="timeout">
    /// How long to wait: <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely, <see cref="TimeSpan.Zero"/>
    /// to try only once (failing immediately, without queuing, if write access is not available), or a value up
    /// to 4294967294 milliseconds. Measured with the lock's <see cref="TimeProvider"/>.
    /// </param>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns>
    /// A task that completes with a <see cref="WriteReleaser"/> once write access is granted; dispose it to
    /// release. Completes synchronously when the lock is not held and no one is queued.
    /// </returns>
    /// <remarks>
    /// <para>If write access is granted at the same moment the timeout elapses or the token is canceled,
    /// exactly one outcome wins: either the task completes with an acquired releaser (which the caller then
    /// owns and must dispose) or it fails and the caller never held the lock.</para>
    /// <para>A waiting call creates its timeout timer with the lock's <see cref="TimeProvider"/> before
    /// returning. If the time provider throws, the exception propagates synchronously from this call (not
    /// through the returned task) and no request is left queued.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="timeout"/> is negative (other than <see cref="Timeout.InfiniteTimeSpan"/>) or greater
    /// than 4294967294 milliseconds. Thrown synchronously, before any other check and without changing state.
    /// </exception>
    /// <exception cref="TimeoutException">Write access was not granted within <paramref name="timeout"/>.</exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was canceled before write access was granted (also when it is
    /// already canceled on entry, even if the lock is available).
    /// </exception>
    [SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "See ReadLockAsync(CancellationToken).")]
    public ValueTask<WriteReleaser> WriteLockAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Validation.ThrowIfInvalidTimeout(timeout, nameof(timeout));
        return AcquireWriteAsync(timeout, throwOnTimeout: true, cancellationToken);
    }

    /// <summary>
    /// Tries to acquire the lock for writing (exclusively), waiting in FIFO order for at most
    /// <paramref name="timeout"/>.
    /// </summary>
    /// <param name="timeout">
    /// How long to wait: <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely, <see cref="TimeSpan.Zero"/>
    /// to try only once (completing immediately, without queuing, if write access is not available), or a value
    /// up to 4294967294 milliseconds. Measured with the lock's <see cref="TimeProvider"/>.
    /// </param>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns>
    /// A task that completes with an acquired <see cref="WriteReleaser"/> once write access is granted, or with
    /// a releaser whose <see cref="WriteReleaser.IsAcquired"/> is <see langword="false"/> if the timeout elapsed
    /// first. Completes synchronously when the lock is not held and no one is queued.
    /// </returns>
    /// <remarks>
    /// <para>If write access is granted at the same moment the timeout elapses or the token is canceled,
    /// exactly one outcome wins: either the task completes with an acquired releaser (which the caller then
    /// owns and must dispose) or the caller never held the lock.</para>
    /// <para>A waiting call creates its timeout timer with the lock's <see cref="TimeProvider"/> before
    /// returning. If the time provider throws, the exception propagates synchronously from this call (not
    /// through the returned task) and no request is left queued.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="timeout"/> is negative (other than <see cref="Timeout.InfiniteTimeSpan"/>) or greater
    /// than 4294967294 milliseconds. Thrown synchronously, before any other check and without changing state.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was canceled before write access was granted (also when it is
    /// already canceled on entry, even if the lock is available).
    /// </exception>
    public ValueTask<WriteReleaser> TryWriteLockAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Validation.ThrowIfInvalidTimeout(timeout, nameof(timeout));
        return AcquireWriteAsync(timeout, throwOnTimeout: false, cancellationToken);
    }

    /// <summary>Acquires the lock for writing only if it is not held and no one is queued.</summary>
    /// <param name="releaser">
    /// On success, the releaser to dispose to release write access; otherwise a default releaser whose
    /// <see cref="WriteReleaser.IsAcquired"/> is <see langword="false"/>.
    /// </param>
    /// <returns><see langword="true"/> if write access was acquired.</returns>
    /// <remarks>Never waits, never queues and never creates a timer.</remarks>
    public bool TryWriteLock(out WriteReleaser releaser)
    {
        lock (_sync)
        {
            if (TryAcquireLocked(RwMode.Write, out ulong token))
            {
                releaser = new WriteReleaser(this, token);
                return true;
            }
        }

        releaser = default;
        return false;
    }

    /// <summary>
    /// Completes the grants collected under the lock, then keeps the emptied list for the next release. Call only after
    /// leaving the lock. Never throws.
    /// </summary>
    private void CompleteGrants(List<Grant>? granted)
    {
        if (granted is null)
        {
            return;
        }

        foreach (var grant in granted)
        {
            grant.Waiter.CompleteGranted(grant.Token, grant.Armed);
        }

        // Cleared first, so a spare list never keeps a waiter reachable; a list grown by a large reader batch is
        // dropped. The release write publishes the cleared list; a concurrent return may overwrite it (one is then
        // collected), and CollectGrantsLocked takes it under _sync, so no list is ever used by two releases at once.
        if (granted.Capacity <= MaxSpareGrantCapacity)
        {
            granted.Clear();
            Volatile.Write(ref _spareGrants, granted);
        }
    }

    private static ValueTask<THandle> FailImmediately<THandle>(bool throwOnTimeout) =>
        throwOnTimeout
            ? new ValueTask<THandle>(Task.FromException<THandle>(new TimeoutException()))
            : default;

    /// <summary>
    /// Shared read acquisition path; <paramref name="timeout"/> is already validated. Order of checks as in
    /// AsyncLock: canceled token, fast path, zero timeout (fails without a waiter or timer), then enqueue and arm.
    /// Keep in sync with <see cref="AcquireWriteAsync"/> and AsyncLock.AcquireAsync.
    /// </summary>
    private ValueTask<ReadReleaser> AcquireReadAsync(TimeSpan timeout, bool throwOnTimeout, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new ValueTask<ReadReleaser>(Task.FromCanceled<ReadReleaser>(cancellationToken));
        }

        ReadWaiter? waiter = null;
        lock (_sync)
        {
            if (TryAcquireLocked(RwMode.Read, out ulong token))
            {
                return new ValueTask<ReadReleaser>(new ReadReleaser(this, token));
            }

            if (timeout != TimeSpan.Zero)
            {
                waiter = RentReadWaiter();
                waiter.ThrowOnTimeout = throwOnTimeout;
                _queue.Enqueue(waiter);
            }
        }

        return waiter is null
            ? FailImmediately<ReadReleaser>(throwOnTimeout)
            : WaitAsync(waiter, timeout, cancellationToken);
    }

    /// <summary>Shared write acquisition path. Keep in sync with <see cref="AcquireReadAsync"/>.</summary>
    private ValueTask<WriteReleaser> AcquireWriteAsync(TimeSpan timeout, bool throwOnTimeout, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new ValueTask<WriteReleaser>(Task.FromCanceled<WriteReleaser>(cancellationToken));
        }

        WriteWaiter? waiter = null;
        lock (_sync)
        {
            if (TryAcquireLocked(RwMode.Write, out ulong token))
            {
                return new ValueTask<WriteReleaser>(new WriteReleaser(this, token));
            }

            if (timeout != TimeSpan.Zero)
            {
                waiter = RentWriteWaiter();
                waiter.ThrowOnTimeout = throwOnTimeout;
                _queue.Enqueue(waiter);
            }
        }

        return waiter is null
            ? FailImmediately<WriteReleaser>(throwOnTimeout)
            : WaitAsync(waiter, timeout, cancellationToken);
    }

    /// <summary>Hook, arm (when needed) and hand out the task of a freshly enqueued waiter.</summary>
    private ValueTask<THandle> WaitAsync<THandle>(RwWaiter<THandle> waiter, TimeSpan timeout, CancellationToken cancellationToken)
        where THandle : struct, IDisposable
    {
        TestHooks.Hit(HookPoint.AfterEnqueue, waiter);

        if (cancellationToken.CanBeCanceled || timeout != Timeout.InfiniteTimeSpan)
        {
            Arm(waiter, timeout, cancellationToken);
        }

        return waiter.ValueTask;
    }

    /// <summary>
    /// Attaches cancellation/timeout to an enqueued waiter. If arming throws, the waiter is withdrawn (which
    /// re-runs the grant computation) before the exception propagates. Keep in sync with AsyncLock.Arm.
    /// </summary>
    private void Arm<THandle>(RwWaiter<THandle> waiter, TimeSpan timeout, CancellationToken cancellationToken)
        where THandle : struct, IDisposable
    {
        try
        {
            WaitArming.Arm(waiter, _sync, cancellationToken, timeout, _timeProvider);
        }
        catch
        {
            // Not armed. Withdraw the waiter; a synchronous cancellation callback may already have removed
            // (and cancelled) it, or a concurrent release may already have granted it.
            bool removed;
            List<Grant>? granted = null;
            lock (_sync)
            {
                removed = waiter.RemoveLocked();
                if (removed)
                {
                    granted = CollectGrantsLocked();
                }
            }

            CompleteGrants(granted);

            if (!removed)
            {
                // If it was granted, nobody will ever see the releaser: release it once it is delivered.
                waiter.Poison();
                _ = waiter.Task.ContinueWith(
                    static t => t.Result.Dispose(),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);

                // A pending upgrade abandoned by a concurrent release of its upgradeable read acquisition is
                // faulted (ObjectDisposedException), and nobody will ever see that task either: observe the
                // exception so it is not reported as unobserved.
                waiter.Poison();
                _ = waiter.Task.ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            throw;
        }
    }

    /// <summary>Releases a read acquisition; a stale, repeated or zero token changes nothing.</summary>
    private void ReleaseRead(ulong token)
    {
        List<Grant>? granted;
        lock (_sync)
        {
            if (token == 0 || !_readTokens.Remove(token))
            {
                return;
            }

            granted = CollectGrantsLocked();
        }

        CompleteGrants(granted);
    }

    /// <summary>Releases a write acquisition; a stale, repeated or zero token changes nothing.</summary>
    private void ReleaseWrite(ulong token)
    {
        List<Grant>? granted;
        lock (_sync)
        {
            if (token == 0 || token != _writeToken)
            {
                return;
            }

            // A write obtained by upgrading returns its holder to upgradeable read (it keeps _upgradeableToken).
            _writeToken = 0;
            _upgradedWriteToken = 0;
            granted = CollectGrantsLocked();
        }

        CompleteGrants(granted);
    }

    /// <summary>
    /// Atomically converts the write acquisition <paramref name="token"/> into a new read acquisition, then
    /// grants the queue head while compatible (readers at the head enter; a writer stays queued).
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="token"/> is not the active write acquisition, or that acquisition was obtained by upgrading.
    /// </exception>
    private ReadReleaser DowngradeWrite(ulong token)
    {
        ulong readToken;
        List<Grant>? granted;
        lock (_sync)
        {
            if (token == 0 || token != _writeToken)
            {
                throw new InvalidOperationException("The write releaser does not represent the active write acquisition (it is default, released or already downgraded).");
            }

            if (token == _upgradedWriteToken)
            {
                throw new InvalidOperationException("A write acquisition obtained by upgrading cannot be downgraded; dispose it to return to upgradeable read.");
            }

            // No other holder can exist while write-held, so the new read token is compatible.
            _writeToken = 0;
            // Enter as a reader BEFORE the grant computation, so a queued head writer still sees a holder.
            readToken = EnterLocked(RwMode.Read);
            granted = CollectGrantsLocked();
        }

        // The ReadReleaser handoff below relies on CompleteGrants never throwing (I-5): otherwise the new read
        // acquisition would be held with no releaser to release it.
        CompleteGrants(granted);
        return new ReadReleaser(this, readToken);
    }

    /// <summary>
    /// Immediate acquisition: succeeds only if <paramref name="mode"/> is compatible with the current holders
    /// AND no request is queued (no barging). Caller holds <see cref="_sync"/>.
    /// </summary>
    private bool TryAcquireLocked(RwMode mode, out ulong token)
    {
        if (_queue.IsEmpty && CanEnterLocked(mode))
        {
            token = EnterLocked(mode);
            return true;
        }

        token = 0;
        return false;
    }

    /// <summary>
    /// Whether a request of <paramref name="mode"/> is compatible with the current holders. Caller holds
    /// <see cref="_sync"/>.
    /// </summary>
    private bool CanEnterLocked(RwMode mode)
    {
        // A pending upgrade ranks ahead of every request (queued or new) and blocks them all.
        if (_pendingUpgrade is not null)
        {
            return false;
        }

        return mode switch
        {
            RwMode.Read => _writeToken == 0,
            RwMode.Upgradeable => _writeToken == 0 && _upgradeableToken == 0,
            RwMode.Write => _writeToken == 0 && _readTokens.Count == 0 && _upgradeableToken == 0,
            _ => false,
        };
    }

    /// <summary>Records a new holder of <paramref name="mode"/> and returns its token. Caller holds <see cref="_sync"/>.</summary>
    private ulong EnterLocked(RwMode mode)
    {
        ulong token = ++_lastToken;
        switch (mode)
        {
            case RwMode.Write:
                _writeToken = token;
                break;
            case RwMode.Upgradeable:
                _upgradeableToken = token;
                break;
            default:
                _ = _readTokens.Add(token);
                break;
        }

        return token;
    }

    /// <summary>
    /// Grant computation. A pending upgrade comes first: it is granted once the upgradeable read holder is the
    /// only reader, and until then nothing else is granted. Otherwise, while the queue head is compatible with
    /// the current holders, dequeue it, make it a holder and add it to <paramref name="granted"/>; stop at the
    /// first incompatible head (nothing behind it is granted). Run after every release and every waiter
    /// removal. Caller holds <see cref="_sync"/> and completes <paramref name="granted"/> only after leaving it.
    /// </summary>
    private void GrantLocked(List<Grant> granted)
    {
        if (_pendingUpgrade is { } upgrade)
        {
            if (CanGrantUpgradeLocked())
            {
                DetachPendingUpgradeLocked();

                // Capture Armed under the lock, as for queued requests.
                granted.Add(new Grant(upgrade, EnterUpgradedWriteLocked(), upgrade.IsArmed));
            }

            // Either still pending (blocks everyone) or now write-held (excludes everyone).
            return;
        }

        while (_queue.Head is { } head && CanEnterLocked(head.Mode))
        {
            _ = _queue.Dequeue();

            // Capture Armed here, under the lock, so completion never depends on reading it later.
            granted.Add(new Grant(head, EnterLocked(head.Mode), head.IsArmed));
        }
    }

    /// <summary>
    /// Runs <see cref="GrantLocked"/>, taking a result list (the spare one, or a new one) only when the head can be
    /// granted. Returns <see langword="null"/> if nothing was granted. Caller holds <see cref="_sync"/>.
    /// </summary>
    private List<Grant>? CollectGrantsLocked()
    {
        if (!CanGrantUpgradeLocked() && (_queue.Head is not { } head || !CanEnterLocked(head.Mode)))
        {
            return null;
        }

        var granted = _spareGrants ?? new List<Grant>();
        _spareGrants = null;
        GrantLocked(granted);
        return granted;
    }

    /// <summary>The largest grant list kept for reuse (see <see cref="CompleteGrants"/>).</summary>
    private const int MaxSpareGrantCapacity = 64;

    // An emptied grant list for the next release to fill; taken under _sync, returned by CompleteGrants.
    private List<Grant>? _spareGrants;

#if NET
    // Idle waiters for reuse, one pool per waiter type; created by the first wait of that type that has to queue.
    // (Upgrade waiters are not pooled: they live outside the queue and can be abandoned when their U is released.)
    private WaiterPool<ReadWaiter, ReadReleaser>? _readPool;
    private WaiterPool<WriteWaiter, WriteReleaser>? _writePool;
    private WaiterPool<UpgradeableWaiter, UpgradeableReadReleaser>? _upgradeablePool;
#endif

    private ReadWaiter RentReadWaiter()
    {
#if NET
        var pool = _readPool ??= new WaiterPool<ReadWaiter, ReadReleaser>();
        return pool.TryRent() ?? new ReadWaiter(this) { Pool = pool };
#else
        return new ReadWaiter(this);
#endif
    }

    private WriteWaiter RentWriteWaiter()
    {
#if NET
        var pool = _writePool ??= new WaiterPool<WriteWaiter, WriteReleaser>();
        return pool.TryRent() ?? new WriteWaiter(this) { Pool = pool };
#else
        return new WriteWaiter(this);
#endif
    }

    private UpgradeableWaiter RentUpgradeableWaiter()
    {
#if NET
        var pool = _upgradeablePool ??= new WaiterPool<UpgradeableWaiter, UpgradeableReadReleaser>();
        return pool.TryRent() ?? new UpgradeableWaiter(this) { Pool = pool };
#else
        return new UpgradeableWaiter(this);
#endif
    }

    /// <summary>A queued request completing with <typeparamref name="THandle"/>.</summary>
    private abstract class RwWaiter<THandle> : Waiter<THandle>, IRwWaiter
        where THandle : struct, IDisposable
    {
        private readonly AsyncReaderWriterLock _owner;

        protected RwWaiter(AsyncReaderWriterLock owner)
        {
            _owner = owner;
        }

        public abstract RwMode Mode { get; }

        public bool IsArmed => Armed;

        /// <summary>
        /// Withdraws this request if it is still waiting and returns whether it was. Caller holds the owner's
        /// <see cref="_sync"/>.
        /// </summary>
        internal virtual bool RemoveLocked() => _owner._queue.Remove(this);

        /// <remarks>Keep in sync with AsyncLock.Release (complete first, then disarm).</remarks>
        public void CompleteGranted(ulong token, bool armed)
        {
            TestHooks.Hit(HookPoint.BeforeComplete, this);

            // Complete first, then disarm: ownership is delivered even if disarming misbehaves. A cancellation
            // or timeout callback that fires in between finds the waiter dequeued and does nothing.
            TrySetResult(CreateHandle(_owner, token));

            if (armed)
            {
                WaitArming.Disarm(this, fromCancellationCallback: false);
            }

            CompleterDone();
        }

        // Keep in sync with AsyncLock.LockWaiter.Abort; additionally re-runs the grant computation, because
        // removing a waiter (e.g. a writer at the head) can make the requests behind it grantable.
        internal override void Abort(AbortReason reason, bool fromCancellationCallback)
        {
            bool removed;
            bool armed;
            List<Grant>? granted = null;
            lock (_owner._sync)
            {
                removed = RemoveLocked();
                armed = removed && Armed;
                if (removed)
                {
                    granted = _owner.CollectGrantsLocked();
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
                TrySetResult(default);
            }

            if (armed)
            {
                WaitArming.Disarm(this, fromCancellationCallback);
            }

            CompleterDone();

            _owner.CompleteGrants(granted);
        }

        protected abstract THandle CreateHandle(AsyncReaderWriterLock owner, ulong token);
    }

    private sealed class ReadWaiter(AsyncReaderWriterLock owner) : RwWaiter<ReadReleaser>(owner)
    {
        public override RwMode Mode => RwMode.Read;

        protected override ReadReleaser CreateHandle(AsyncReaderWriterLock owner, ulong token) => new(owner, token);
    }

    private sealed class WriteWaiter(AsyncReaderWriterLock owner) : RwWaiter<WriteReleaser>(owner)
    {
        public override RwMode Mode => RwMode.Write;

        protected override WriteReleaser CreateHandle(AsyncReaderWriterLock owner, ulong token) => new(owner, token);
    }
}
