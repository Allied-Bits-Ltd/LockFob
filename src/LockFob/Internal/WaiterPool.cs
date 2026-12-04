// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

#if NET
namespace LockFob.Internal;

/// <summary>
/// Up to <see cref="Capacity"/> idle waiters of one lock (and one waiter type). Waiters come back only when both their
/// consumer and their completer are done with them and nothing else can reach them (see <see cref="Waiter{T}"/>); a
/// waiter that never comes back (an acquisition that is never awaited, or one that must not be reused) is simply
/// collected. The pool has its own small lock, separate from the lock state it serves.
/// </summary>
/// <remarks>
/// Owners create their pool lazily (<c>_pool ??= new()</c>) on the path that queues a waiter. Where that path runs under
/// different locks (one per key or node), two threads can each create a pool; one is then orphaned, its waiters return
/// to it and are collected with it. That is harmless, and plain lazy creation keeps the code inside what Coyote's
/// controlled scheduling handles (a lock-free compare-exchange creation made its scenarios report a hang).
/// </remarks>
/// <typeparam name="TWaiter">The waiter type.</typeparam>
/// <typeparam name="T">The handle type of the waiter.</typeparam>
internal sealed class WaiterPool<TWaiter, T> : IWaiterPool<Waiter<T>>
    where TWaiter : Waiter<T>
{
    /// <summary>
    /// Idle waiters kept per pool. Waiters return at the rate they are rented, so the pool only buffers the difference;
    /// a waiter beyond this is dropped (collected).
    /// </summary>
    internal const int Capacity = 16;

    private readonly SyncLock _sync = new();
    private readonly TWaiter?[] _items = new TWaiter?[Capacity];
    private int _count;

    /// <summary>An idle waiter, already reset, or null.</summary>
    internal TWaiter? TryRent()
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

    public void Return(Waiter<T> waiter)
    {
        lock (_sync)
        {
            if (_count < Capacity)
            {
                _items[_count++] = (TWaiter)waiter;
            }
        }
    }
}
#endif
