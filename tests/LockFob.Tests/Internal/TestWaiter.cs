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
    private int _disarmCount;
    private int _completionCount;

    public TestWaiter(TestOwner owner, int id = 0)
    {
        _owner = owner;
        Id = id;
    }

    public int Id { get; }

    public int AbortCount => Volatile.Read(ref _abortCount);

    public int DisarmCount => Volatile.Read(ref _disarmCount);

    public int CompletionCount => Volatile.Read(ref _completionCount);

    public AbortReason? LastReason { get; private set; }

    /// <summary>Optional interleaving point: runs inside Abort before the owner's lock is taken.</summary>
    public Action<AbortReason>? BeforeLock { get; set; }

    internal override void Abort(AbortReason reason, bool fromCancellationCallback)
    {
        Interlocked.Increment(ref _abortCount);
        LastReason = reason;
        BeforeLock?.Invoke(reason);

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
            Interlocked.Increment(ref _disarmCount);
            WaitArming.Disarm(this, fromCancellationCallback);
        }

        bool completed = reason == AbortReason.Canceled ? TrySetCanceled(Token) : TrySetResult(-1);
        if (completed)
        {
            Interlocked.Increment(ref _completionCount);
        }
    }
}
