// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.Internal;

namespace LockFob.Stress;

/// <summary>One stress scenario: workers hammering one or more primitives, guarded by oracles.</summary>
internal abstract class Scenario
{
    private static readonly TimeSpan[] s_shortTimeouts =
        [TimeSpan.Zero, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(3)];

    private bool _finished;

    protected Scenario(string name, RunContext ctx)
    {
        Name = name;
        Ctx = ctx;
    }

    public static IReadOnlyList<string> All { get; } =
        ["mutex-forkjoin", "keyed-churn", "rw-mixed", "rw-upgrade", "reentrant-tree", "cancel-storm"];

    public string Name { get; }

    public ScenarioStats Stats { get; } = new();

    /// <summary>Longest observed interval without progress (written by the watchdog thread only).</summary>
    public TimeSpan MaxStall { get; set; }

    /// <summary>Set once every worker has finished (the watchdog stops watching the scenario).</summary>
    public bool Finished => Volatile.Read(ref _finished);

    /// <summary>Code currently inside protected sections (sum of the oracles' counters).</summary>
    public abstract int Inside { get; }

    protected RunContext Ctx { get; }

    protected virtual int Workers => 8;

    protected static TimeSpan ShortTimeout => s_shortTimeouts[Random.Shared.Next(s_shortTimeouts.Length)];

    public static Scenario Create(string name, RunContext ctx) => name switch
    {
        "mutex-forkjoin" => new MutexForkJoin(ctx),
        "keyed-churn" => new KeyedChurn(ctx),
        "rw-mixed" => new RwMixed(ctx),
        "rw-upgrade" => new RwUpgrade(ctx),
        "reentrant-tree" => new ReentrantTree(ctx),
        "cancel-storm" => new CancelStorm(ctx),
        _ => throw new ArgumentException($"Unknown scenario '{name}'.", nameof(name)),
    };

    /// <summary>Internal state dumps of every primitive the scenario uses.</summary>
    public abstract IEnumerable<StateDump> Dump();

    /// <summary>Checks the quiescent state after every worker finished; returns the failures.</summary>
    public abstract IEnumerable<string> CheckQuiescence();

    public async Task RunAsync(CancellationToken stop)
    {
        try
        {
            var workers = new Task[Workers];
            for (int i = 0; i < workers.Length; i++)
            {
                workers[i] = Ctx.Start(() => GuardedAsync(stop));
            }

            await Task.WhenAll(workers);
        }
        finally
        {
            Volatile.Write(ref _finished, true);
        }
    }

    protected abstract Task WorkerAsync(CancellationToken stop);

    /// <summary>Starts a fork in the scenario's context; unexpected exceptions become violations.</summary>
    protected Task Fork(Func<Task> body) => Ctx.Start(() => GuardAsync(body));

    /// <summary>Releases, sometimes from another (thread-pool) thread and execution context.</summary>
    protected static async ValueTask ReleaseAsync(Action dispose)
    {
        if (Random.Shared.Next(8) == 0)
        {
            await Task.Run(dispose);
        }
        else
        {
            dispose();
        }
    }

    protected static IEnumerable<string> Expect(bool condition, string failure) =>
        condition ? [] : [failure];

    private Task GuardedAsync(CancellationToken stop) => GuardAsync(() => WorkerAsync(stop));

    private async Task GuardAsync(Func<Task> body)
    {
        try
        {
            await body();
        }
        catch (Exception ex)
        {
            Stats.Violation($"{Name}: unexpected {ex.GetType().Name}: {ex.Message}");
        }
    }
}

/// <summary>AsyncLock: workers fork 1-4 children that each take the lock once (all acquisition flavours), then join.</summary>
internal sealed class MutexForkJoin : Scenario
{
    private readonly AsyncLock _lock = new();
    private readonly ExclusiveOracle _oracle;

    public MutexForkJoin(RunContext ctx)
        : base("mutex-forkjoin", ctx)
    {
        _oracle = new ExclusiveOracle("AsyncLock", Stats);
    }

    public override int Inside => Oracle.Inside;

    private ExclusiveOracle Oracle => _oracle;

    public override IEnumerable<StateDump> Dump() => [_lock.Describe()];

    public override IEnumerable<string> CheckQuiescence() =>
    [
        .. Expect(_lock.QueuedCount == 0, $"AsyncLock QueuedCount={_lock.QueuedCount}"),
        .. Expect(!_lock.IsHeld, "AsyncLock still held"),
    ];

    protected override async Task WorkerAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            var forks = new Task[Random.Shared.Next(1, 5)];
            for (int i = 0; i < forks.Length; i++)
            {
                forks[i] = Fork(OneAsync);
            }

            await Task.WhenAll(forks);
        }
    }

    private async Task OneAsync()
    {
        AsyncLock.Releaser r;
        switch (Random.Shared.Next(6))
        {
            case 0:
                if (!_lock.TryLock(out r))
                {
                    Stats.Abandon();
                    return;
                }

                break;
            case 1:
                r = await _lock.TryLockAsync(ShortTimeout);
                if (!r.IsAcquired)
                {
                    Stats.Abandon();
                    return;
                }

                break;
            default:
                r = await _lock.LockAsync();
                break;
        }

        Oracle.Enter();
        await Work.DoAsync();
        Oracle.Exit();
        await ReleaseAsync(r.Dispose);
        Stats.Op();
    }
}

/// <summary>AsyncKeyedLock: hot and cold keys, entries constantly created and retired, some waits cancelled.</summary>
internal sealed class KeyedChurn : Scenario
{
    private const int Keys = 64;
    private readonly AsyncKeyedLock<int> _lock = new();
    private readonly ExclusiveOracle[] _oracles = new ExclusiveOracle[Keys];

    public KeyedChurn(RunContext ctx)
        : base("keyed-churn", ctx)
    {
        for (int i = 0; i < Keys; i++)
        {
            _oracles[i] = new ExclusiveOracle($"AsyncKeyedLock[{i}]", Stats);
        }
    }

    public override int Inside => _oracles.Sum(o => o.Inside);

    protected override int Workers => 16;

    public override IEnumerable<StateDump> Dump() => [_lock.Describe()];

    public override IEnumerable<string> CheckQuiescence() =>
    [
        .. Expect(_lock.Count == 0, $"AsyncKeyedLock Count={_lock.Count}"),
        .. Expect(!_lock.Describe().HasGrantableWaiter, "AsyncKeyedLock has a grantable waiter"),
    ];

    protected override async Task WorkerAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            int key = Random.Shared.Next(2) == 0 ? Random.Shared.Next(4) : Random.Shared.Next(Keys);
            AsyncKeyedLock<int>.Releaser r;
            try
            {
                switch (Random.Shared.Next(8))
                {
                    case 0:
                        if (!_lock.TryLock(key, out r))
                        {
                            Stats.Abandon();
                            continue;
                        }

                        break;
                    case 1:
                        r = await _lock.TryLockAsync(key, ShortTimeout, CancellationToken.None);
                        if (!r.IsAcquired)
                        {
                            Stats.Abandon();
                            continue;
                        }

                        break;
                    case 2:
                        using (var cts = new CancellationTokenSource(Random.Shared.Next(0, 3)))
                        {
                            r = await _lock.LockAsync(key, cts.Token);
                        }

                        break;
                    default:
                        r = await _lock.LockAsync(key, CancellationToken.None);
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                Stats.Abandon();
                continue;
            }

            _oracles[key].Enter();
            await Work.DoAsync();
            _oracles[key].Exit();
            await ReleaseAsync(r.Dispose);
            Stats.Op();
        }
    }
}

/// <summary>AsyncReaderWriterLock: mostly readers, some writers, some writers that downgrade to read.</summary>
internal sealed class RwMixed : Scenario
{
    private readonly AsyncReaderWriterLock _lock = new();
    private readonly RwOracle _oracle;

    public RwMixed(RunContext ctx)
        : base("rw-mixed", ctx)
    {
        _oracle = new RwOracle("AsyncReaderWriterLock(mixed)", Stats);
    }

    public override int Inside => Oracle.Inside;

    protected override int Workers => 16;

    private RwOracle Oracle => _oracle;

    public override IEnumerable<StateDump> Dump() => [_lock.Describe()];

    public override IEnumerable<string> CheckQuiescence() => RwQuiescence(_lock);

    internal static IEnumerable<string> RwQuiescence(AsyncReaderWriterLock l) =>
    [
        .. Expect(l.QueuedCount == 0, $"AsyncReaderWriterLock QueuedCount={l.QueuedCount}"),
        .. Expect(!l.IsReadHeld && !l.IsWriteHeld && !l.IsUpgradeableReadHeld, "AsyncReaderWriterLock still held"),
    ];

    protected override async Task WorkerAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            int choice = Random.Shared.Next(10);
            if (choice < 6)
            {
                await ReadAsync();
            }
            else if (choice < 9)
            {
                await WriteAsync(downgrade: false);
            }
            else
            {
                await WriteAsync(downgrade: true);
            }
        }
    }

    private async Task ReadAsync()
    {
        AsyncReaderWriterLock.ReadReleaser r;
        switch (Random.Shared.Next(5))
        {
            case 0:
                if (!_lock.TryReadLock(out r))
                {
                    Stats.Abandon();
                    return;
                }

                break;
            case 1:
                r = await _lock.TryReadLockAsync(ShortTimeout);
                if (!r.IsAcquired)
                {
                    Stats.Abandon();
                    return;
                }

                break;
            default:
                r = await _lock.ReadLockAsync();
                break;
        }

        Oracle.EnterRead();
        await Work.DoAsync();
        Oracle.ExitRead();
        await ReleaseAsync(r.Dispose);
        Stats.Op();
    }

    private async Task WriteAsync(bool downgrade)
    {
        AsyncReaderWriterLock.WriteReleaser w;
        switch (Random.Shared.Next(5))
        {
            case 0:
                if (!_lock.TryWriteLock(out w))
                {
                    Stats.Abandon();
                    return;
                }

                break;
            case 1:
                w = await _lock.TryWriteLockAsync(ShortTimeout);
                if (!w.IsAcquired)
                {
                    Stats.Abandon();
                    return;
                }

                break;
            default:
                w = await _lock.WriteLockAsync();
                break;
        }

        Oracle.EnterWrite();
        await Work.DoAsync();
        Oracle.ExitWrite();
        if (downgrade)
        {
            var r = w.DowngradeToRead();
            Oracle.EnterRead();
            await Work.DoAsync();
            Oracle.ExitRead();
            await ReleaseAsync(r.Dispose);
        }
        else
        {
            await ReleaseAsync(w.Dispose);
        }

        Stats.Op();
    }
}

/// <summary>AsyncReaderWriterLock: upgradeable readers that upgrade (blocking or with timeouts) amid readers and writers.</summary>
internal sealed class RwUpgrade : Scenario
{
    private readonly AsyncReaderWriterLock _lock = new();
    private readonly RwOracle _oracle;
    private int _nextWorker;

    public RwUpgrade(RunContext ctx)
        : base("rw-upgrade", ctx)
    {
        _oracle = new RwOracle("AsyncReaderWriterLock(upgrade)", Stats);
    }

    public override int Inside => Oracle.Inside;

    protected override int Workers => 12;

    private RwOracle Oracle => _oracle;

    public override IEnumerable<StateDump> Dump() => [_lock.Describe()];

    public override IEnumerable<string> CheckQuiescence() => RwMixed.RwQuiescence(_lock);

    protected override async Task WorkerAsync(CancellationToken stop)
    {
        // A third of the workers are upgraders; the rest mix readers (2/3) and writers (1/3).
        bool upgrader = Interlocked.Increment(ref _nextWorker) % 3 == 0;
        while (!stop.IsCancellationRequested)
        {
            if (upgrader)
            {
                await UpgradeableAsync();
            }
            else if (Random.Shared.Next(3) == 0)
            {
                using var w = await _lock.WriteLockAsync(CancellationToken.None);
                Oracle.EnterWrite();
                await Work.DoAsync();
                Oracle.ExitWrite();
                Stats.Op();
            }
            else
            {
                using var r = await _lock.ReadLockAsync(CancellationToken.None);
                Oracle.EnterRead();
                await Work.DoAsync();
                Oracle.ExitRead();
                Stats.Op();
            }
        }
    }

    private async Task UpgradeableAsync()
    {
        var u = Random.Shared.Next(4) == 0
            ? await _lock.TryUpgradeableReadLockAsync(ShortTimeout)
            : await _lock.UpgradeableReadLockAsync();
        if (!u.IsAcquired)
        {
            Stats.Abandon();
            return;
        }

        Oracle.EnterRead();
        await Work.DoAsync();
        Oracle.ExitRead();

        if (Random.Shared.Next(4) != 0)
        {
            AsyncReaderWriterLock.WriteReleaser w;
            switch (Random.Shared.Next(4))
            {
                case 0:
                    _ = u.TryUpgrade(out w);
                    break;
                case 1:
                    w = await u.TryUpgradeAsync(ShortTimeout);
                    break;
                default:
                    w = await u.UpgradeAsync();
                    break;
            }

            if (w.IsAcquired)
            {
                Oracle.EnterWrite();
                await Work.DoAsync();
                Oracle.ExitWrite();
                await ReleaseAsync(w.Dispose);

                // Back in upgradeable read mode.
                Oracle.EnterRead();
                await Work.DoAsync();
                Oracle.ExitRead();
            }
            else
            {
                Stats.Abandon();
            }
        }

        await ReleaseAsync(u.Dispose);
        Stats.Op();
    }
}

/// <summary>
/// ReentrantAsyncLock: 8 roots, each building a random scope tree up to depth 5 with sequential children and
/// forked children (forks queue on the parent and are served one at a time). A scope does protected work only
/// while it is the active leaf (the ancestor-lent contract), so the exclusive oracle covers leaf work only.
/// Some parents dispose right after queuing their forks (deferred release).
/// </summary>
internal sealed class ReentrantTree : Scenario
{
    private const int MaxDepth = 5;
    private readonly ReentrantAsyncLock _lock = new();
    private readonly ExclusiveOracle _oracle;

    public ReentrantTree(RunContext ctx)
        : base("reentrant-tree", ctx)
    {
        _oracle = new ExclusiveOracle("ReentrantAsyncLock(leaf)", Stats);
    }

    public override int Inside => Oracle.Inside;

    private ExclusiveOracle Oracle => _oracle;

    public override IEnumerable<StateDump> Dump() => [_lock.Describe()];

    public override IEnumerable<string> CheckQuiescence() =>
    [
        .. Expect(_lock.QueuedCount == 0, $"ReentrantAsyncLock QueuedCount={_lock.QueuedCount}"),
        .. Expect(!_lock.IsHeld, "ReentrantAsyncLock still held"),
        .. Expect(!_lock.Describe().HasGrantableWaiter, "ReentrantAsyncLock has a grantable waiter"),
    ];

    protected override async Task WorkerAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            ReentrantAsyncLock.Scope? root;
            if (Random.Shared.Next(6) == 0)
            {
                root = await _lock.TryLockAsync(ShortTimeout, CancellationToken.None);
                if (root is null)
                {
                    Stats.Abandon();
                    continue;
                }
            }
            else
            {
                root = await _lock.LockAsync(CancellationToken.None);
            }

            await RunNodeAsync(root, depth: 1);
        }
    }

    /// <summary>Works in <paramref name="scope"/>, runs its children, and disposes it (exactly once).</summary>
    private async Task RunNodeAsync(ReentrantAsyncLock.Scope scope, int depth)
    {
        bool disposed = false;
        try
        {
            await LeafWorkAsync(scope);
            if (depth >= MaxDepth)
            {
                return;
            }

            int shape = Random.Shared.Next(10);
            if (shape < 4)
            {
                // No children.
                return;
            }

            if (shape < 7)
            {
                // Sequential children.
                int n = Random.Shared.Next(1, 3);
                for (int i = 0; i < n; i++)
                {
                    var child = await AcquireChildAsync(scope);
                    if (child is not null)
                    {
                        await RunNodeAsync(child, depth + 1);
                    }
                }

                await LeafWorkAsync(scope);
                return;
            }

            // Forked children: queue all requests now (they are served FIFO, one at a time).
            int forks = Random.Shared.Next(2, 4);
            var requests = new Task<ReentrantAsyncLock.Scope>[forks];
            for (int i = 0; i < forks; i++)
            {
                requests[i] = scope.LockNestedAsync().AsTask();
            }

            bool earlyDispose = Random.Shared.Next(3) == 0;
            if (earlyDispose)
            {
                // Deferred release: queued children are still served; the lease returns after the last one.
                disposed = true;
                scope.Dispose();
            }

            var tasks = new Task[forks];
            for (int i = 0; i < forks; i++)
            {
                var request = requests[i];
                tasks[i] = Fork(async () => await RunNodeAsync(await request, depth + 1));
            }

            await Task.WhenAll(tasks);
            if (!earlyDispose)
            {
                await LeafWorkAsync(scope);
            }
        }
        finally
        {
            if (!disposed)
            {
                await ReleaseAsync(scope.Dispose);
            }

            Stats.Op();
        }
    }

    private async Task<ReentrantAsyncLock.Scope?> AcquireChildAsync(ReentrantAsyncLock.Scope parent)
    {
        switch (Random.Shared.Next(4))
        {
            case 0:
                return parent.TryLockNested(out var s) ? s : Abandoned();
            case 1:
                return await parent.TryLockNestedAsync(ShortTimeout) ?? Abandoned();
            default:
                return await parent.LockNestedAsync();
        }
    }

    private ReentrantAsyncLock.Scope? Abandoned()
    {
        Stats.Abandon();
        return null;
    }

    private async Task LeafWorkAsync(ReentrantAsyncLock.Scope scope)
    {
        if (!scope.IsActive)
        {
            Stats.Violation("ReentrantAsyncLock: protected work attempted in a scope that is not the active leaf");
        }

        Oracle.Enter();
        await Work.DoAsync();
        Oracle.Exit();
    }
}

/// <summary>
/// Every primitive under bursts of waiters that are cancelled together (immediately, after a delay, or by a
/// short CancelAfter) or time out, occasionally 1000 at once; about 1 in 10 waits is uncancellable.
/// </summary>
internal sealed class CancelStorm : Scenario
{
    private readonly AsyncLock _mutex = new();
    private readonly AsyncReaderWriterLock _rw = new();
    private readonly AsyncKeyedLock<int> _keyed = new();
    private readonly ReentrantAsyncLock _reentrant = new();
    private readonly ExclusiveOracle _mutexOracle;
    private readonly RwOracle _rwOracle;
    private readonly ExclusiveOracle[] _keyedOracles;
    private readonly ExclusiveOracle _reentrantOracle;

    public CancelStorm(RunContext ctx)
        : base("cancel-storm", ctx)
    {
        _mutexOracle = new ExclusiveOracle("storm AsyncLock", Stats);
        _rwOracle = new RwOracle("storm AsyncReaderWriterLock", Stats);
        _keyedOracles = [.. Enumerable.Range(0, 4).Select(i => new ExclusiveOracle($"storm AsyncKeyedLock[{i}]", Stats))];
        _reentrantOracle = new ExclusiveOracle("storm ReentrantAsyncLock", Stats);
    }

    public override int Inside =>
        _mutexOracle.Inside + _rwOracle.Inside + _keyedOracles.Sum(o => o.Inside) + _reentrantOracle.Inside;

    public override IEnumerable<StateDump> Dump() =>
        [_mutex.Describe(), _rw.Describe(), _keyed.Describe(), _reentrant.Describe()];

    public override IEnumerable<string> CheckQuiescence() =>
    [
        .. Expect(_mutex.QueuedCount == 0 && !_mutex.IsHeld, $"storm AsyncLock not quiescent: {_mutex.Describe()}"),
        .. RwMixed.RwQuiescence(_rw),
        .. Expect(_keyed.Count == 0, $"storm AsyncKeyedLock Count={_keyed.Count}"),
        .. Expect(_reentrant.QueuedCount == 0 && !_reentrant.IsHeld, $"storm ReentrantAsyncLock not quiescent: {_reentrant.Describe()}"),
    ];

    protected override async Task WorkerAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            int n = Random.Shared.Next(20) == 0 ? 1000 : Random.Shared.Next(10, 60);
            using var cts = new CancellationTokenSource();
            var waits = new Task[n];
            for (int i = 0; i < n; i++)
            {
                waits[i] = OneAsync(cts.Token);
            }

            switch (Random.Shared.Next(3))
            {
                case 0:
                    await cts.CancelAsync();
                    break;
                case 1:
                    await Task.Delay(1, CancellationToken.None);
                    await cts.CancelAsync();
                    break;
                default:
                    cts.CancelAfter(Random.Shared.Next(0, 4));
                    break;
            }

            await Task.WhenAll(waits);
        }
    }

    private async Task OneAsync(CancellationToken ct)
    {
        try
        {
            TimeSpan timeout = Random.Shared.Next(4) == 0
                ? TimeSpan.FromMilliseconds(Random.Shared.Next(0, 5))
                : Timeout.InfiniteTimeSpan;
            if (Random.Shared.Next(10) == 0)
            {
                // Some waits cannot be abandoned: a lost wake-up then leaves a waiter stranded for the watchdog's
                // grant-predicate sampler to find, instead of being silently cleared by the next cancellation.
                ct = CancellationToken.None;
                timeout = Timeout.InfiniteTimeSpan;
            }

            switch (Random.Shared.Next(5))
            {
                case 0:
                {
                    using var r = await _mutex.LockAsync(timeout, ct);
                    _mutexOracle.Enter();
                    await Work.DoAsync();
                    _mutexOracle.Exit();
                    break;
                }

                case 1:
                {
                    using var r = await _rw.ReadLockAsync(timeout, ct);
                    _rwOracle.EnterRead();
                    await Work.DoAsync();
                    _rwOracle.ExitRead();
                    break;
                }

                case 2:
                {
                    using var w = await _rw.WriteLockAsync(timeout, ct);
                    _rwOracle.EnterWrite();
                    await Work.DoAsync();
                    _rwOracle.ExitWrite();
                    break;
                }

                case 3:
                {
                    int key = Random.Shared.Next(_keyedOracles.Length);
                    using var r = await _keyed.LockAsync(key, timeout, ct);
                    _keyedOracles[key].Enter();
                    await Work.DoAsync();
                    _keyedOracles[key].Exit();
                    break;
                }

                default:
                {
                    using var root = await _reentrant.LockAsync(timeout, ct);
                    using var child = await root.LockNestedAsync(timeout, ct);
                    _reentrantOracle.Enter();
                    await Work.DoAsync();
                    _reentrantOracle.Exit();
                    break;
                }
            }

            Stats.Op();
        }
        catch (OperationCanceledException)
        {
            Stats.Abandon();
        }
        catch (TimeoutException)
        {
            Stats.Abandon();
        }
    }
}
