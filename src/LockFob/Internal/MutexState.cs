// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

namespace LockFob.Internal;

/// <summary>
/// State of a non-reentrant FIFO mutex: the current holder's token (0 = free) and the queue of pending
/// acquisitions. Shared by <see cref="AsyncLock"/> and the keyed lock's per-key entries.
/// </summary>
/// <remarks>
/// Not thread-safe by itself: every member whose name ends in <c>Locked</c>, as well as <see cref="Queue"/>
/// and <see cref="NextToken"/>, must be used while holding <see cref="Sync"/>. Waiters returned by
/// <see cref="ReleaseLocked"/> must be completed by the caller only AFTER leaving <see cref="Sync"/>.
/// </remarks>
/// <typeparam name="THandle">The handle type the waiters complete with.</typeparam>
internal sealed class MutexState<THandle>
{
    /// <summary>The monitor guarding this state.</summary>
    internal readonly SyncLock Sync;

    /// <summary>Token of the current holder; 0 when free.</summary>
    internal ulong HolderToken;

    /// <summary>Pending acquisitions in arrival order. Mutable struct: never copy.</summary>
    internal WaiterQueue<Waiter<THandle>> Queue;

    private ulong _lastToken;

    /// <summary>Creates a state guarded by its own new monitor.</summary>
    internal MutexState()
        : this(new SyncLock())
    {
    }

    /// <summary>Creates a state guarded by <paramref name="sync"/> (e.g. a monitor shared with an owning container).</summary>
    internal MutexState(SyncLock sync)
    {
        Sync = sync;
    }

    /// <summary>True when nobody holds the mutex. Caller holds <see cref="Sync"/>.</summary>
    internal bool IsFree => HolderToken == 0;

    /// <summary>
    /// Acquires immediately iff the mutex is free AND no waiter is queued (no barging past waiters).
    /// Caller holds <see cref="Sync"/>.
    /// </summary>
    internal bool TryAcquireLocked(out ulong token)
    {
        if (HolderToken == 0 && Queue.IsEmpty)
        {
            token = HolderToken = NextToken();
            return true;
        }

        token = 0;
        return false;
    }

    /// <summary>
    /// Releases iff <paramref name="token"/> is the current holder's token; returns false (and changes
    /// nothing) for a stale or zero token. If a waiter is queued, ownership is handed off: the head is
    /// dequeued, recorded as holder under a new token, and returned in <paramref name="granted"/> /
    /// <paramref name="grantedToken"/> for the caller to complete after leaving <see cref="Sync"/>.
    /// Caller holds <see cref="Sync"/>.
    /// </summary>
    internal bool ReleaseLocked(ulong token, out Waiter<THandle>? granted, out ulong grantedToken)
    {
        granted = null;
        grantedToken = 0;

        if (token == 0 || token != HolderToken)
        {
            return false;
        }

        if (Queue.IsEmpty)
        {
            HolderToken = 0;
            return true;
        }

        granted = Queue.Dequeue();
        grantedToken = HolderToken = NextToken();
        return true;
    }

    /// <summary>Returns the next holder token: monotonic, starting at 1 (never 0). Caller holds <see cref="Sync"/>.</summary>
    internal ulong NextToken() => ++_lastToken;
}
