// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

#if NET
namespace LockFob.Tests.Properties;

/// <summary>
/// Sequential reference of <see cref="AsyncKeyedLock{TKey}"/>: an independent <see cref="MutexModel"/> per key;
/// <see cref="Count"/> is the number of keys that have a holder or a waiter (per-key state exists only then).
/// </summary>
internal sealed class KeyedModel
{
    public const int Keys = 4;

    public MutexModel[] PerKey { get; } = Enumerable.Range(0, Keys).Select(_ => new MutexModel()).ToArray();

    public int Count => PerKey.Count(m => !m.IsIdle);
}

/// <summary>Drives a real <see cref="AsyncKeyedLock{TKey}"/> (keys 0-3) and a <see cref="KeyedModel"/> with the same ops.</summary>
internal sealed class KeyedDriver : DriverBase
{
    public const int Acquire = 0;
    public const int Release = 1;
    public const int StaleRelease = 2;
    public const int Cancel = 3;
    public const int Advance = 4;

    private readonly KeyedModel _model = new();
    private readonly AsyncKeyedLock<int> _lock;

    public KeyedDriver()
    {
        _lock = new AsyncKeyedLock<int>(null, Time);
    }

    protected override void Apply(Op op)
    {
        switch (op.Kind)
        {
            case Acquire:
                // B carries both the key (low bits; key 0 half the time, so its queue grows) and the timeout choice.
                DoAcquire(VariantOf(op.A), (op.B % 8) < KeyedModel.Keys ? 0 : op.B % KeyedModel.Keys, op.B / 8);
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

    protected override int CurrentMaxQueue => _model.PerKey.Max(m => m.Waiters.Count);

    protected override void OnAborted(Request r) =>
        Expect(_model.PerKey[r.Slot].Remove(r.Id), "aborted request not queued in model: " + r);

    protected override void CheckSnapshot()
    {
        ExpectEqual(_model.Count, _lock.Count, "Count");
        for (int key = 0; key < KeyedModel.Keys; key++)
        {
            MutexModel m = _model.PerKey[key];
            ExpectEqual(m.Holder is not null, _lock.IsHeld(key), "IsHeld(" + key + ")");
            AsyncKeyedLock<int>.Entry? entry = TestUtil.PeekEntry(_lock, key);
            ExpectEqual(!m.IsIdle, entry is not null, "entry exists for key " + key);
            if (entry is not null)
            {
                ExpectEqual(m.Waiters.Count, entry.State.Queue.Count, "queued on key " + key);
                ExpectEqual(m.Waiters.Count + (m.Holder is null ? 0 : 1), entry.RefCount, "RefCount of key " + key);
            }
        }
    }

    private void DoAcquire(Variant variant, int key, int b)
    {
        Request r = NewRequest("lock k" + key, variant, b);
        r.Slot = key;
        MutexModel m = _model.PerKey[key];
        Admit(r, m.CanEnter, () => m.Enter(r.Id), () => m.Enqueue(r.Id));
        if (variant == Variant.Sync)
        {
            bool acquired = _lock.TryLock(key, out AsyncKeyedLock<int>.Releaser releaser);
            r.BindSync(acquired, releaser);
        }
        else
        {
            r.Bind(
                Invoke<AsyncKeyedLock<int>.Releaser>(
                    r,
                    ct => _lock.LockAsync(key, ct),
                    (t, ct) => _lock.LockAsync(key, t, ct),
                    (t, ct) => _lock.TryLockAsync(key, t, ct)),
                x => x.IsAcquired);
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
        int? next = _model.PerKey[r.Slot].Release(r.Id);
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
