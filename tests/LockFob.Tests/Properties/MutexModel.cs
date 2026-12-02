// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

#if NET
namespace LockFob.Tests.Properties;

/// <summary>
/// Sequential reference of <see cref="AsyncLock"/> (and of one key of <see cref="AsyncKeyedLock{TKey}"/>): one
/// holder and a FIFO queue; release hands the lock directly to the oldest waiter; a newcomer enters only when
/// the lock is free and no one is queued; a canceled or timed-out waiter just leaves the queue.
/// </summary>
internal sealed class MutexModel
{
    public int? Holder { get; private set; }

    public List<int> Waiters { get; } = [];

    public bool CanEnter => Holder is null && Waiters.Count == 0;

    public bool IsIdle => Holder is null && Waiters.Count == 0;

    public void Enter(int id)
    {
        if (!CanEnter)
        {
            throw new InvalidOperationException("Model: enter while not enterable.");
        }

        Holder = id;
    }

    public void Enqueue(int id) => Waiters.Add(id);

    /// <summary>Releases <paramref name="id"/> if it holds the lock; returns the waiter it was handed to, if any.</summary>
    public int? Release(int id)
    {
        if (Holder != id)
        {
            return null;
        }

        if (Waiters.Count == 0)
        {
            Holder = null;
            return null;
        }

        Holder = Waiters[0];
        Waiters.RemoveAt(0);
        return Holder;
    }

    /// <summary>Removes a queued waiter. Removing a waiter never grants anything: a queue implies a holder.</summary>
    public bool Remove(int id) => Waiters.Remove(id);
}

/// <summary>Drives a real <see cref="AsyncLock"/> and a <see cref="MutexModel"/> with the same ops.</summary>
internal sealed class MutexDriver : DriverBase
{
    public const int Acquire = 0;
    public const int Release = 1;
    public const int StaleRelease = 2;
    public const int Cancel = 3;
    public const int Advance = 4;

    private readonly MutexModel _model = new();
    private readonly AsyncLock _lock;

    public MutexDriver()
    {
        _lock = new AsyncLock(Time);
    }

    protected override void Apply(Op op)
    {
        switch (op.Kind)
        {
            case Acquire:
                DoAcquire(VariantOf(op.A), op.B);
                break;
            case Release:
                DoRelease(op.A);
                break;
            case StaleRelease:
                DoStaleRelease(op.A);
                break;
            case Cancel:
                CancelOp(op.A);
                break;
            case Advance:
                AdvanceOp(op.A);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(op));
        }
    }

    protected override int CurrentMaxQueue => _model.Waiters.Count;

    protected override void OnAborted(Request r) => Expect(_model.Remove(r.Id), "aborted request not queued in model: " + r);

    protected override void CheckSnapshot()
    {
        ExpectEqual(_model.Holder is not null, _lock.IsHeld, "IsHeld");
        ExpectEqual(_model.Waiters.Count, _lock.QueuedCount, "QueuedCount");
    }

    private void DoAcquire(Variant variant, int b)
    {
        Request r = NewRequest("lock", variant, b);
        Admit(r, _model.CanEnter, () => _model.Enter(r.Id), () => _model.Enqueue(r.Id));
        if (variant == Variant.Sync)
        {
            bool acquired = _lock.TryLock(out AsyncLock.Releaser releaser);
            r.BindSync(acquired, releaser);
        }
        else
        {
            r.Bind(Invoke<AsyncLock.Releaser>(r, _lock.LockAsync, _lock.LockAsync, _lock.TryLockAsync), x => x.IsAcquired);
        }
    }

    private void DoRelease(int a)
    {
        Request? r = Pick(a, x => x.Expected == Outcome.Granted);
        if (r is null)
        {
            return;
        }

        Note("release " + r);
        r.Expected = Outcome.Released;
        int? next = _model.Release(r.Id);
        if (next is { } id)
        {
            MarkGranted(Requests[id]);
        }

        ((IDisposable)r.Handle!).Dispose();
    }

    private void DoStaleRelease(int a)
    {
        Request? r = Pick(a, x => x.Expected == Outcome.Released);
        if (r is null)
        {
            return;
        }

        Note("stale release " + r);
        ((IDisposable)r.Handle!).Dispose();
    }
}
#endif
