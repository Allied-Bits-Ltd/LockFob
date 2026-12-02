// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.Internal;

namespace LockFob.Tests.Internal;

/// <summary>Minimal owner: a lock plus a queue, mirroring how lock primitives hold waiters.</summary>
internal sealed class TestOwner
{
    internal readonly SyncLock Lock = new();
    internal WaiterQueue<TestWaiter> Queue;
}

/// <summary>Test-only waiter that counts <see cref="Abort"/> calls and follows the exactly-once disarm rule.</summary>
internal sealed class TestWaiter : Waiter<int>
{
    private readonly TestOwner _owner;
    private int _abortCount;

    public TestWaiter(TestOwner owner, int id = 0)
    {
        _owner = owner;
        Id = id;
    }

    public int Id { get; }

    public int AbortCount => Volatile.Read(ref _abortCount);

    public AbortReason? LastReason { get; private set; }

    internal override void Abort(AbortReason reason)
    {
        Interlocked.Increment(ref _abortCount);
        LastReason = reason;

        bool removed;
        bool armed;
        lock (_owner.Lock)
        {
            removed = _owner.Queue.Remove(this);
            armed = removed && Armed;
        }

        if (!removed)
        {
            return;
        }

        if (armed)
        {
            WaitArming.Disarm(this, fromCancellationCallback: reason == AbortReason.Canceled);
        }

        if (reason == AbortReason.Canceled)
        {
            TrySetCanceled(Token);
        }
        else
        {
            TrySetResult(-1);
        }
    }
}
