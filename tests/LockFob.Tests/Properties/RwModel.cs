// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

#if NET
using System.Globalization;

namespace LockFob.Tests.Properties;

/// <summary>The mode of a request in <see cref="RwModel"/>.</summary>
internal enum RwKind
{
    /// <summary>Plain read.</summary>
    Read,

    /// <summary>Upgradeable read.</summary>
    Upgradeable,

    /// <summary>Plain write.</summary>
    Write,

    /// <summary>Upgrade of the upgradeable read holder (holds write access once granted).</summary>
    Upgrade,
}

/// <summary>
/// Sequential reference of <see cref="AsyncReaderWriterLock"/>: R/U/W compatibility table (none: R,U,W;
/// R only: R,U; U with or without R: R; W: none), one FIFO queue granted from the head while compatible
/// (stopping at the first incompatible request), Try*/fast paths only when nothing is queued, and an upgrade
/// that, while pending, blocks every request and ranks first (granted once the U holder is the only reader).
/// Disposing an upgraded write returns to U; disposing U abandons a pending upgrade and releases a granted
/// one; downgrade turns a plain W into R and grants compatible requests at the head.
/// </summary>
internal sealed class RwModel
{
    public HashSet<int> Readers { get; } = [];

    public int? Upgradeable { get; private set; }

    public int? Writer { get; private set; }

    /// <summary>Gets a value indicating whether <see cref="Writer"/> is the upgradeable holder's upgrade.</summary>
    public bool WriterIsUpgrade { get; private set; }

    public int? PendingUpgrade { get; private set; }

    public List<(int Id, RwKind Kind)> Queue { get; } = [];

    public bool IsReadHeld => Readers.Count > 0 || (Upgradeable is not null && !WriterIsUpgrade);

    public int ReadCount => Readers.Count + (Upgradeable is not null && !WriterIsUpgrade ? 1 : 0);

    public bool CanEnter(RwKind kind) =>
        PendingUpgrade is null && kind switch
        {
            RwKind.Read => Writer is null,
            RwKind.Upgradeable => Writer is null && Upgradeable is null,
            RwKind.Write => Writer is null && Upgradeable is null && Readers.Count == 0,
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

    /// <summary>Whether a new (not queued) request enters immediately: nothing queued and compatible.</summary>
    public bool CanEnterNew(RwKind kind) => Queue.Count == 0 && CanEnter(kind);

    public void Enter(int id, RwKind kind)
    {
        switch (kind)
        {
            case RwKind.Read:
                _ = Readers.Add(id);
                break;
            case RwKind.Upgradeable:
                Upgradeable = id;
                break;
            case RwKind.Write:
                Writer = id;
                WriterIsUpgrade = false;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    public void Enqueue(int id, RwKind kind) => Queue.Add((id, kind));

    /// <summary>Whether an upgrade by the current U holder would be granted now.</summary>
    public bool CanUpgradeNow => Readers.Count == 0;

    public void EnterUpgrade(int id)
    {
        Writer = id;
        WriterIsUpgrade = true;
    }

    public void SetPendingUpgrade(int id) => PendingUpgrade = id;

    /// <summary>Grants what has become grantable; returns the granted request ids in grant order.</summary>
    public List<int> Grant()
    {
        var granted = new List<int>();
        if (PendingUpgrade is { } up)
        {
            if (Readers.Count == 0)
            {
                PendingUpgrade = null;
                EnterUpgrade(up);
                granted.Add(up);
            }

            return granted;
        }

        while (Queue.Count > 0 && CanEnter(Queue[0].Kind))
        {
            (int id, RwKind kind) = Queue[0];
            Queue.RemoveAt(0);
            Enter(id, kind);
            granted.Add(id);
        }

        return granted;
    }

    public List<int> ReleaseRead(int id) => Readers.Remove(id) ? Grant() : [];

    public List<int> ReleaseWrite(int id)
    {
        if (Writer != id)
        {
            return [];
        }

        Writer = null;
        WriterIsUpgrade = false;
        return Grant();
    }

    /// <summary>Releases the U holder; reports the abandoned pending upgrade and the released upgraded write, if any.</summary>
    public List<int> ReleaseUpgradeable(int id, out int? abandonedUpgrade, out int? releasedUpgradeWrite)
    {
        abandonedUpgrade = null;
        releasedUpgradeWrite = null;
        if (Upgradeable != id)
        {
            return [];
        }

        abandonedUpgrade = PendingUpgrade;
        PendingUpgrade = null;
        if (WriterIsUpgrade)
        {
            releasedUpgradeWrite = Writer;
            Writer = null;
            WriterIsUpgrade = false;
        }

        Upgradeable = null;
        return Grant();
    }

    /// <summary>Converts the plain write <paramref name="writeId"/> into the read <paramref name="readId"/>.</summary>
    public List<int> Downgrade(int writeId, int readId)
    {
        if (Writer != writeId || WriterIsUpgrade)
        {
            throw new InvalidOperationException("Model: invalid downgrade.");
        }

        Writer = null;
        _ = Readers.Add(readId);
        return Grant();
    }

    /// <summary>Removes a queued request or the pending upgrade (cancel/timeout); returns what that grants.</summary>
    public List<int> Remove(int id)
    {
        if (PendingUpgrade == id)
        {
            PendingUpgrade = null;
            return Grant();
        }

        int index = Queue.FindIndex(q => q.Id == id);
        if (index < 0)
        {
            throw new InvalidOperationException("Model: removing a request that is not queued.");
        }

        Queue.RemoveAt(index);
        return Grant();
    }
}

/// <summary>Drives a real <see cref="AsyncReaderWriterLock"/> and an <see cref="RwModel"/> with the same ops.</summary>
internal sealed class RwDriver : DriverBase
{
    public const int AcquireRead = 0;
    public const int AcquireUpgradeable = 1;
    public const int AcquireWrite = 2;
    public const int ReleaseRead = 3;
    public const int ReleaseWrite = 4;
    public const int ReleaseUpgradeable = 5;
    public const int Downgrade = 6;
    public const int Upgrade = 7;
    public const int Cancel = 8;
    public const int Advance = 9;
    public const int StaleRelease = 10;

    private readonly RwModel _model = new();
    private readonly AsyncReaderWriterLock _lock;

    public RwDriver()
    {
        _lock = new AsyncReaderWriterLock(Time);
    }

    private static RwKind KindOf(Request r) => (RwKind)r.Slot;

    protected override void Apply(Op op)
    {
        switch (op.Kind)
        {
            case AcquireRead:
                DoAcquire(RwKind.Read, VariantOf(op.A), op.B);
                break;
            case AcquireUpgradeable:
                DoAcquire(RwKind.Upgradeable, VariantOf(op.A), op.B);
                break;
            case AcquireWrite:
                DoAcquire(RwKind.Write, VariantOf(op.A), op.B);
                break;
            case ReleaseRead:
                DoRelease(RwKind.Read, op.A);
                break;
            case ReleaseWrite:
                DoRelease(RwKind.Write, op.A);
                break;
            case ReleaseUpgradeable:
                DoRelease(RwKind.Upgradeable, op.A);
                break;
            case Downgrade:
                DoDowngrade(op.A);
                break;
            case Upgrade:
                DoUpgrade(op.A, VariantOf(op.B), op.B / 8);
                break;
            case Cancel:
                CancelOp(op.A);
                break;
            case Advance:
                AdvanceOp(op.A);
                break;
            case StaleRelease:
                DoStaleRelease(op.A);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(op));
        }
    }

    /// <summary>Gets the number of upgrade requests that had to wait (became pending).</summary>
    public int PendingUpgrades { get; private set; }

    protected override int CurrentMaxQueue => _model.Queue.Count;

    protected override void OnAborted(Request r) => MarkAllGranted(_model.Remove(r.Id));

    protected override void CheckSnapshot()
    {
        ExpectEqual(_model.IsReadHeld, _lock.IsReadHeld, "IsReadHeld");
        ExpectEqual(_model.Writer is not null, _lock.IsWriteHeld, "IsWriteHeld");
        ExpectEqual(_model.Upgradeable is not null, _lock.IsUpgradeableReadHeld, "IsUpgradeableReadHeld");
        ExpectEqual(_model.ReadCount, _lock.CurrentReadCount, "CurrentReadCount");
        ExpectEqual(_model.Queue.Count, _lock.QueuedCount, "QueuedCount");
    }

    private void MarkAllGranted(List<int> ids)
    {
        foreach (int id in ids)
        {
            MarkGranted(Requests[id]);
        }
    }

    private void DoAcquire(RwKind kind, Variant variant, int b)
    {
        Request r = NewRequest(kind.ToString(), variant, b);
        r.Slot = (int)kind;
        Admit(r, _model.CanEnterNew(kind), () => _model.Enter(r.Id, kind), () => _model.Enqueue(r.Id, kind));
        switch (kind)
        {
            case RwKind.Read when variant == Variant.Sync:
                r.BindSync(_lock.TryReadLock(out AsyncReaderWriterLock.ReadReleaser read), read);
                break;
            case RwKind.Read:
                r.Bind(Invoke<AsyncReaderWriterLock.ReadReleaser>(r, _lock.ReadLockAsync, _lock.ReadLockAsync, _lock.TryReadLockAsync), x => x.IsAcquired);
                break;
            case RwKind.Upgradeable when variant == Variant.Sync:
                r.BindSync(_lock.TryUpgradeableReadLock(out AsyncReaderWriterLock.UpgradeableReadReleaser upgradeable), upgradeable);
                break;
            case RwKind.Upgradeable:
                r.Bind(Invoke<AsyncReaderWriterLock.UpgradeableReadReleaser>(r, _lock.UpgradeableReadLockAsync, _lock.UpgradeableReadLockAsync, _lock.TryUpgradeableReadLockAsync), x => x.IsAcquired);
                break;
            case RwKind.Write when variant == Variant.Sync:
                r.BindSync(_lock.TryWriteLock(out AsyncReaderWriterLock.WriteReleaser write), write);
                break;
            default:
                r.Bind(Invoke<AsyncReaderWriterLock.WriteReleaser>(r, _lock.WriteLockAsync, _lock.WriteLockAsync, _lock.TryWriteLockAsync), x => x.IsAcquired);
                break;
        }
    }

    private void DoRelease(RwKind kind, int a)
    {
        // Write releases cover plain writes and upgrades.
        Request? r = Pick(a, x => x.Expected == Outcome.Granted && (KindOf(x) == kind || (kind == RwKind.Write && KindOf(x) == RwKind.Upgrade)));
        if (r is null)
        {
            return;
        }

        Note("release " + r);
        r.Expected = Outcome.Released;
        switch (kind)
        {
            case RwKind.Read:
                MarkAllGranted(_model.ReleaseRead(r.Id));
                break;
            case RwKind.Write:
                MarkAllGranted(_model.ReleaseWrite(r.Id));
                break;
            default:
                List<int> granted = _model.ReleaseUpgradeable(r.Id, out int? abandoned, out int? upgradeWrite);
                if (abandoned is { } ab)
                {
                    Expect(Requests[ab].Expected == Outcome.Pending, "abandoned upgrade not pending");
                    Requests[ab].Expected = Outcome.Disposed;
                }

                if (upgradeWrite is { } uw)
                {
                    // Its write releaser becomes stale.
                    Requests[uw].Expected = Outcome.Released;
                }

                MarkAllGranted(granted);
                break;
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

    private void DoDowngrade(int a)
    {
        // Granted or stale write releasers, plain or upgraded: only an active plain write may downgrade.
        Request? w = PickBiased(
            a,
            x => KindOf(x) == RwKind.Write && x.Expected == Outcome.Granted,
            x => (KindOf(x) is RwKind.Write or RwKind.Upgrade) && x.Expected is Outcome.Granted or Outcome.Released);
        if (w is null)
        {
            return;
        }

        Note("downgrade " + w);
        var handle = (AsyncReaderWriterLock.WriteReleaser)w.Handle!;
        bool valid = w.Expected == Outcome.Granted && KindOf(w) == RwKind.Write;
        if (!valid)
        {
            ExpectThrows<InvalidOperationException>(() => handle.DowngradeToRead(), "downgrade of " + w);
            return;
        }

        Request read = NewRequest("Read(downgraded)", Variant.Sync, 0);
        read.Slot = (int)RwKind.Read;
        w.Expected = Outcome.Released;
        read.Expected = Outcome.Granted;
        List<int> granted = _model.Downgrade(w.Id, read.Id);
        MarkAllGranted(granted);
        read.BindSync(true, handle.DowngradeToRead());
    }

    private void DoUpgrade(int a, Variant variant, int b)
    {
        // Current or stale upgradeable releasers; only the current holder without an upgrade may upgrade.
        Request? u = PickBiased(
            a,
            x => KindOf(x) == RwKind.Upgradeable && x.Expected == Outcome.Granted && _model.PendingUpgrade is null && !_model.WriterIsUpgrade,
            x => KindOf(x) == RwKind.Upgradeable && x.Expected is Outcome.Granted or Outcome.Released);
        if (u is null)
        {
            return;
        }

        var handle = (AsyncReaderWriterLock.UpgradeableReadReleaser)u.Handle!;
        bool valid = u.Expected == Outcome.Granted && _model.PendingUpgrade is null && !_model.WriterIsUpgrade;
        if (!valid)
        {
            // Same variant and token as a valid upgrade would use: the check precedes cancellation and timeouts.
            Note(string.Create(CultureInfo.InvariantCulture, $"invalid upgrade of {u} ({variant})"));
            Request probe = Detached(-1, "invalid upgrade", variant, b);
            try
            {
                ExpectThrows<InvalidOperationException>(
                    () =>
                    {
                        if (variant == Variant.Sync)
                        {
                            _ = handle.TryUpgrade(out _);
                        }
                        else
                        {
                            _ = Invoke<AsyncReaderWriterLock.WriteReleaser>(probe, handle.UpgradeAsync, handle.UpgradeAsync, handle.TryUpgradeAsync).Observe();
                        }
                    },
                    "upgrade of " + u);
            }
            finally
            {
                probe.Cts?.Dispose();
            }

            return;
        }

        Request r = NewRequest("Upgrade of #" + u.Id, variant, b);
        r.Slot = (int)RwKind.Upgrade;
        Admit(
            r,
            _model.CanUpgradeNow,
            () => _model.EnterUpgrade(r.Id),
            () =>
            {
                _model.SetPendingUpgrade(r.Id);
                PendingUpgrades++;
            });
        if (variant == Variant.Sync)
        {
            r.BindSync(handle.TryUpgrade(out AsyncReaderWriterLock.WriteReleaser write), write);
        }
        else
        {
            r.Bind(Invoke<AsyncReaderWriterLock.WriteReleaser>(r, handle.UpgradeAsync, handle.UpgradeAsync, handle.TryUpgradeAsync), x => x.IsAcquired);
        }
    }

    private static void ExpectThrows<TException>(Action action, string what)
        where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }

        throw new InvalidOperationException("Model mismatch: expected " + typeof(TException).Name + " from " + what);
    }
}
#endif
