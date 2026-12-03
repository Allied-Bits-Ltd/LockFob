// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

namespace LockFob.Benchmarks;

/// <summary>
/// Benchmark bodies, shared verbatim by the timed benchmarks (oracle == null) and the validation pass (oracle != null).
/// Every body includes the time to complete all work (all workers joined, all waiters resolved).
/// </summary>
internal static class Workloads
{
    public const int TotalOps = 16384;
    public const int UncontendedOps = 1000;
    public const int CancelWaiters = 256;
    public const int TimeoutWaiters = 64;
    public const int KeyedWorkers = 8;
    public const int KeyedOpsPerWorker = 2048;
    public const int UniformKeySpace = 1024;
    public const int RwWorkers = 8;
    public const int RwOpsPerWorker = 2048;
    public static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(10);
    public static readonly TimeSpan LongTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The critical-section body, identical in validation and timed runs. Long enough (a few hundred ns to ~1 us)
    /// that two holders inside at once would plausibly overlap and trip the oracle.</summary>
    private static void Work() => Thread.SpinWait(64);

    // Uncontended bodies are single-threaded and complete synchronously, so the oracle can only confirm that
    // enter/exit pair up; they validate postconditions (no throw, no hang), not concurrent exclusion. Their critical
    // section is deliberately empty because the timed result is the bare acquire/release cost.
    public static async Task MutexUncontended(IMutexAdapter l, Oracle? o)
    {
        for (int i = 0; i < UncontendedOps; i++)
        {
            var h = await l.LockAsync(default).ConfigureAwait(false);
            o?.Enter();
            o?.Exit();
            h.Dispose();
        }
    }

    public static Task MutexContention(IMutexAdapter l, int workers, Oracle? o)
    {
        int ops = TotalOps / workers;
        var tasks = new Task[workers];
        for (int w = 0; w < workers; w++)
        {
            tasks[w] = Task.Run(async () =>
            {
                for (int i = 0; i < ops; i++)
                {
                    var h = await l.LockAsync(default).ConfigureAwait(false);
                    o?.Enter();
                    Work();
                    o?.Exit();
                    h.Dispose();
                }
            });
        }

        return Task.WhenAll(tasks);
    }

    private sealed class Flag
    {
        public volatile bool HolderReleased;
    }

    /// <summary>
    /// A holder blocks CancelWaiters waiters; 3/4 of them carry a token that is then cancelled, 1/4 do not. The holder
    /// releases; the survivors must acquire in turn. Counts: cancelled, acquired after release, acquired while held.
    /// </summary>
    public static async Task<(int Cancelled, int Acquired, int AcquiredWhileHeld)> MutexCancelHeavy(IMutexAdapter l, Oracle? o)
    {
        // Acquire on a separate flow so that async-context-based (reentrant) libraries do not see the waiters as nested.
        var holder = await Task.Run(() => l.LockAsync(default).AsTask()).ConfigureAwait(false);
        var flag = new Flag();
        using var cts = new CancellationTokenSource();
        var waiters = new Task<int>[CancelWaiters];
        for (int i = 0; i < waiters.Length; i++)
        {
            waiters[i] = CancelWaiter(l, i % 4 == 0 ? CancellationToken.None : cts.Token, flag, o);
        }

        cts.Cancel();
        flag.HolderReleased = true;
        holder.Dispose();
        int[] r = await Task.WhenAll(waiters).ConfigureAwait(false);
        using (await l.LockAsync(default).ConfigureAwait(false))
        {
        }

        return (r.Count(x => x == 0), r.Count(x => x == 1), r.Count(x => x == 2));
    }

    private static async Task<int> CancelWaiter(IMutexAdapter l, CancellationToken ct, Flag flag, Oracle? o)
    {
        Handle h;
        try
        {
            h = await l.LockAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return 0;
        }

        int r = flag.HolderReleased ? 1 : 2;
        o?.Enter();
        Work();
        o?.Exit();
        h.Dispose();
        return r;
    }

    /// <summary>
    /// Phase A: a holder blocks TimeoutWaiters timed waiters (short timeout) - all must time out.
    /// Phase B: with a long timeout the waiters queue behind the holder, the holder releases, all must acquire in turn.
    /// </summary>
    public static async Task<(int AcquiredInPhaseA, int AcquiredInPhaseB)> MutexTimeoutHeavy(IMutexAdapter l, Oracle? o)
    {
        var holder = await Task.Run(() => l.LockAsync(default).AsTask()).ConfigureAwait(false);
        var a = new Task<bool>[TimeoutWaiters];
        for (int i = 0; i < a.Length; i++)
        {
            a[i] = TimedWaiter(l, ShortTimeout, o);
        }

        bool[] ra = await Task.WhenAll(a).ConfigureAwait(false);

        var b = new Task<bool>[TimeoutWaiters];
        for (int i = 0; i < b.Length; i++)
        {
            b[i] = TimedWaiter(l, LongTimeout, o);
        }

        holder.Dispose();
        bool[] rb = await Task.WhenAll(b).ConfigureAwait(false);
        return (ra.Count(x => x), rb.Count(x => x));
    }

    private static async Task<bool> TimedWaiter(IMutexAdapter l, TimeSpan timeout, Oracle? o)
    {
        var h = await l.TryLockAsync(timeout, default).ConfigureAwait(false);
        if (!h.Acquired)
        {
            return false;
        }

        o?.Enter();
        Work();
        o?.Exit();
        h.Dispose();
        return true;
    }

    public static Task KeyedHot(IKeyedAdapter l, Oracle? o) => KeyedRun(l, o, (_, _, _) => 0);

    public static Task KeyedUniform(IKeyedAdapter l, Oracle? o) => KeyedRun(l, o, (_, _, rng) => rng.Next(UniformKeySpace));

    /// <summary>High-cardinality churn: every operation uses a key that was never used before (entry create + remove per op).</summary>
    public static Task KeyedChurn(IKeyedAdapter l, Oracle? o) => KeyedRun(l, o, (w, i, _) => (w * KeyedOpsPerWorker) + i);

    /// <summary>
    /// Validation-only: churn with contention. All workers step through the same sequence of keys, so each key is
    /// created, contended by several workers at once, and removed - exercising the per-key oracle, which the
    /// never-reused-key <see cref="KeyedChurn"/> body cannot (there no two operations ever share a key).
    /// </summary>
    public static Task KeyedChurnContended(IKeyedAdapter l, Oracle? o) => KeyedRun(l, o, (_, i, _) => i);

    public static int KeyedOracleSpace(string scenario) => scenario switch
    {
        nameof(KeyedHot) => 1,
        nameof(KeyedUniform) => UniformKeySpace,
        nameof(KeyedChurnContended) => KeyedOpsPerWorker,
        _ => KeyedWorkers * KeyedOpsPerWorker,
    };

    private static Task KeyedRun(IKeyedAdapter l, Oracle? o, Func<int, int, Random, int> pick)
    {
        var tasks = new Task[KeyedWorkers];
        for (int w = 0; w < tasks.Length; w++)
        {
            int worker = w;
            tasks[w] = Task.Run(async () =>
            {
                var rng = new Random(worker + 1);
                for (int i = 0; i < KeyedOpsPerWorker; i++)
                {
                    int key = pick(worker, i, rng);
                    var h = await l.LockAsync(key, default).ConfigureAwait(false);
                    o?.EnterKey(key);
                    Work();
                    o?.ExitKey(key);
                    h.Dispose();
                }
            });
        }

        return Task.WhenAll(tasks);
    }

    /// <summary>Mixed read/write load; <paramref name="writeSlotsOutOf20"/> of every 20 operations (per worker, staggered) are writes.</summary>
    public static Task RwMixed(IRwAdapter l, int writeSlotsOutOf20, Oracle? o)
    {
        var tasks = new Task[RwWorkers];
        for (int w = 0; w < tasks.Length; w++)
        {
            int worker = w;
            tasks[w] = Task.Run(async () =>
            {
                for (int i = 0; i < RwOpsPerWorker; i++)
                {
                    if (((i + (worker * 3)) % 20) < writeSlotsOutOf20)
                    {
                        var h = await l.WriteAsync(default).ConfigureAwait(false);
                        o?.EnterWrite();
                        Work();
                        o?.ExitWrite();
                        h.Dispose();
                    }
                    else
                    {
                        var h = await l.ReadAsync(default).ConfigureAwait(false);
                        o?.EnterRead();
                        Work();
                        o?.ExitRead();
                        h.Dispose();
                    }
                }
            });
        }

        return Task.WhenAll(tasks);
    }

    public static async Task RwUncontended(IRwAdapter l, Oracle? o)
    {
        for (int i = 0; i < UncontendedOps; i++)
        {
            var h = await l.ReadAsync(default).ConfigureAwait(false);
            o?.EnterRead();
            o?.ExitRead();
            h.Dispose();
            h = await l.WriteAsync(default).ConfigureAwait(false);
            o?.EnterWrite();
            o?.ExitWrite();
            h.Dispose();
        }
    }
}
