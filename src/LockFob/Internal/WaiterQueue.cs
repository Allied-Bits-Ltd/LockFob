// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Diagnostics;

namespace LockFob.Internal;

/// <summary>
/// FIFO intrusive doubly-linked list of waiters; all operations O(1). Not thread-safe: every call is
/// made under the owner's <see cref="SyncLock"/>. Mutable struct — store it in a field, never copy it.
/// </summary>
internal struct WaiterQueue<TNode>
    where TNode : class, IWaiterNode
{
    private TNode? _head;
    private TNode? _tail;
    private int _count;

    public readonly int Count => _count;

    public readonly bool IsEmpty => _count == 0;

    public readonly TNode? Head => _head;

    public void Enqueue(TNode w)
    {
        Debug.Assert(!w.IsQueued && w.Prev is null && w.Next is null, "Waiter is already queued.");

        w.Prev = _tail;
        w.Next = null;
        if (_tail is null)
        {
            _head = w;
        }
        else
        {
            _tail.Next = w;
        }

        _tail = w;
        w.IsQueued = true;
        _count++;
    }

    /// <summary>Removes <paramref name="w"/>; returns false if it is not queued.</summary>
    /// <remarks>
    /// <see cref="IWaiterNode.IsQueued"/> is per node, not per queue: callers must only pass waiters
    /// that were enqueued into this queue (each waiter belongs to exactly one owner).
    /// </remarks>
    public bool Remove(TNode w)
    {
        if (!w.IsQueued)
        {
            return false;
        }

        var prev = (TNode?)w.Prev;
        var next = (TNode?)w.Next;

        if (prev is null)
        {
            _head = next;
        }
        else
        {
            prev.Next = next;
        }

        if (next is null)
        {
            _tail = prev;
        }
        else
        {
            next.Prev = prev;
        }

        w.Prev = null;
        w.Next = null;
        w.IsQueued = false;
        _count--;
        return true;
    }

    /// <summary>Removes and returns the head. Throws if the queue is empty.</summary>
    public TNode Dequeue()
    {
        var head = _head ?? throw new InvalidOperationException("The waiter queue is empty.");
        Remove(head);
        return head;
    }
}
