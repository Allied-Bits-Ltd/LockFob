// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

// The runner's watchdog token is deliberately not forwarded: waits without a token take the library's unarmed
// path, and the scenarios cancel through their own CancellationTokenSource where cancellation is the point.
#pragma warning disable CA2016

namespace LockFob.HostScenarios;

public static partial class CommonScenarios
{
    private static async Task KeyedContentionAsync(ScenarioEnvironment env, CancellationToken cancellationToken)
    {
        var l = new AsyncKeyedLock<int>();
        int[] inside = new int[2];
        await RunWorkers(i => Worker(i % 2));
        env.AssertContext();
        CheckClean(l, 0);
        CheckClean(l, 1);

        async Task Worker(int key)
        {
            for (int i = 0; i < Rounds; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using (await l.LockAsync(key))
                {
                    env.AssertContext();
                    Check.Equal(1, Interlocked.Increment(ref inside[key]), "holders of the key");
                    Check.True(l.IsHeld(key), "key held inside its critical section");
                    await Task.Yield();
                    env.AssertContext();
                    Check.Equal(1, Volatile.Read(ref inside[key]), "holders of the key after yield");
                    Interlocked.Decrement(ref inside[key]);
                }
            }
        }
    }

    private static async Task KeyedCancelAndTimeoutAsync(ScenarioEnvironment env, CancellationToken cancellationToken)
    {
        var l = new AsyncKeyedLock<int>();
        AsyncKeyedLock<int>.Releaser holder = await l.LockAsync(1);
        env.AssertContext();
        Check.True(l.IsHeld(1), "key 1 held");

        // Another key is independent.
        Check.True(l.TryLock(2, out AsyncKeyedLock<int>.Releaser other), "TryLock of another key while key 1 held");
        other.Dispose();

        using (var cts = new CancellationTokenSource())
        {
            Task cancelled = l.LockAsync(1, cts.Token).AsTask();
            Check.False(cancelled.IsCompleted, "queued wait is pending");
            cts.Cancel();
            await Check.CancelledAsync(() => cancelled, "cancelled queued wait");
            env.AssertContext();
        }

        AsyncKeyedLock<int>.Releaser timedOut = await l.TryLockAsync(1, ShortTimeout);
        env.AssertContext();
        Check.False(timedOut.IsAcquired, "TryLockAsync timed out while key held");
        await Check.ThrowsAsync<TimeoutException>(() => l.LockAsync(1, ShortTimeout).AsTask(), "LockAsync with timeout");
        env.AssertContext();

        // Direct hand-off to a queued waiter.
        Task<AsyncKeyedLock<int>.Releaser> next = l.LockAsync(1).AsTask();
        Check.False(next.IsCompleted, "waiter queued behind the holder");
        holder.Dispose();
        Check.True(l.IsHeld(1), "key handed off to the waiter, not freed");
        using (AsyncKeyedLock<int>.Releaser r = await next)
        {
            env.AssertContext();
            Check.True(r.IsAcquired, "waiter acquired after hand-off");
            Check.Equal(1, l.Count, "one key in use");
        }
        CheckClean(l, 1);
        CheckClean(l, 2);
    }

    /// <summary>
    /// Cross-thread release (see AsyncLock.CrossThreadRelease) for the keyed lock: a waiter for a key, queued on the
    /// host context and released on a pool thread, must resume on the host context, never inside the releasing
    /// <c>Dispose()</c>.
    /// </summary>
    private static async Task KeyedCrossThreadReleaseAsync(ScenarioEnvironment env, CancellationToken cancellationToken)
    {
        var l = new AsyncKeyedLock<int>();
        AsyncKeyedLock<int>.Releaser holder = await l.LockAsync(1);
        env.AssertContext();
        int inside = 1;

        Task waiter = WaiterAsync();
        Check.False(waiter.IsCompleted, "waiter queued behind the holder of the key");
        await ReleaseOnPoolAsync(() =>
        {
            Interlocked.Decrement(ref inside);
            holder.Dispose();
        });
        env.AssertContext();

        await waiter;
        env.AssertContext();
        CheckClean(l, 1);

        async Task WaiterAsync()
        {
            using (await l.LockAsync(1))
            {
                env.AssertContext();
                Check.False(t_releaseInProgress, InlineResumption);
                Check.Equal(1, Interlocked.Increment(ref inside), "holders of the key");
                Interlocked.Decrement(ref inside);
            }
        }
    }

    private static void CheckClean(AsyncKeyedLock<int> l, int key)
    {
        Check.Equal(0, l.Count, "keyed Count at the end");
        Check.False(l.IsHeld(key), "key released at the end");
        Check.True(l.TryLock(key, out AsyncKeyedLock<int>.Releaser r), "TryLock succeeds at the end (no waiter left)");
        r.Dispose();
        Check.Equal(0, l.Count, "keyed Count after the final TryLock");
    }
}
