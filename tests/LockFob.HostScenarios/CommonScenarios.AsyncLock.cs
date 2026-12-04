// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

// The runner's watchdog token is deliberately not forwarded: waits without a token take the library's unarmed
// path, and the scenarios cancel through their own CancellationTokenSource where cancellation is the point.
#pragma warning disable CA2016

namespace LockFob.HostScenarios;

public static partial class CommonScenarios
{
    /// <summary>True on a thread while it is inside a releasing <c>Dispose()</c> of a cross-thread scenario.</summary>
    [ThreadStatic]
    private static bool t_releaseInProgress;

    private const string InlineResumption = "waiter resumed inline on the releasing thread, before the releaser's Dispose() returned";

    /// <summary>
    /// Runs <paramref name="release"/> on a thread-pool thread with the release-in-progress marker set. On a
    /// single-threaded environment Task.Run runs later on the same thread; awaiting it never blocks.
    /// </summary>
    private static Task ReleaseOnPoolAsync(Action release) =>
        Task.Run(() =>
        {
            t_releaseInProgress = true;
            try
            {
                release();
            }
            finally
            {
                t_releaseInProgress = false;
            }
        });

    private static async Task AsyncLockContentionAsync(ScenarioEnvironment env, CancellationToken cancellationToken)
    {
        var l = new AsyncLock();
        int inside = 0;
        await RunWorkers(async _ =>
        {
            for (int i = 0; i < Rounds; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using (await l.LockAsync())
                {
                    env.AssertContext();
                    Check.Equal(1, Interlocked.Increment(ref inside), "holders inside the lock");
                    await Task.Yield();
                    env.AssertContext();
                    Check.Equal(1, Volatile.Read(ref inside), "holders inside the lock after yield");
                    Interlocked.Decrement(ref inside);
                }
            }
        });
        env.AssertContext();
        CheckClean(l);
    }

    private static async Task AsyncLockCancelAndTimeoutAsync(ScenarioEnvironment env, CancellationToken cancellationToken)
    {
        var l = new AsyncLock();
        AsyncLock.Releaser holder = await l.LockAsync();
        env.AssertContext();
        Check.True(holder.IsAcquired, "holder acquired");

        using (var cts = new CancellationTokenSource())
        {
            Task cancelled = l.LockAsync(cts.Token).AsTask();
            Check.False(cancelled.IsCompleted, "queued wait is pending");
            cts.Cancel();
            await Check.CancelledAsync(() => cancelled, "cancelled queued wait");
            env.AssertContext();
        }

        AsyncLock.Releaser timedOut = await l.TryLockAsync(ShortTimeout);
        env.AssertContext();
        Check.False(timedOut.IsAcquired, "TryLockAsync timed out while held");

        await Check.ThrowsAsync<TimeoutException>(() => l.LockAsync(ShortTimeout).AsTask(), "LockAsync with timeout while held");
        env.AssertContext();

        // Direct hand-off: the released lock goes straight to the queued waiter.
        Task<AsyncLock.Releaser> next = l.LockAsync().AsTask();
        Check.False(next.IsCompleted, "waiter queued behind the holder");
        holder.Dispose();
        Check.True(l.IsHeld, "lock handed off to the waiter, not freed");
        using (AsyncLock.Releaser r = await next)
        {
            env.AssertContext();
            Check.True(r.IsAcquired, "waiter acquired after hand-off");
            Check.True(l.IsHeld, "held by the waiter");
        }
        CheckClean(l);
    }

    /// <summary>
    /// A waiter queued on the host context, released from a thread-pool thread, must resume on the host context and
    /// never inline inside the releaser's <c>Dispose()</c>. The release-in-progress marker is thread-static, so the
    /// check is exact: it fires only when the waiter's body runs on the releasing thread before its Dispose() returned.
    /// </summary>
    private static async Task AsyncLockCrossThreadReleaseAsync(ScenarioEnvironment env, CancellationToken cancellationToken)
    {
        var l = new AsyncLock();
        AsyncLock.Releaser holder = await l.LockAsync();
        env.AssertContext();
        int inside = 1;

        Task waiter = WaiterAsync();
        Check.False(waiter.IsCompleted, "waiter queued behind the holder");

        await ReleaseOnPoolAsync(() =>
        {
            Interlocked.Decrement(ref inside);
            holder.Dispose();
        });
        env.AssertContext();

        await waiter;
        env.AssertContext();
        CheckClean(l);

        async Task WaiterAsync()
        {
            using (await l.LockAsync())
            {
                env.AssertContext();
                Check.False(t_releaseInProgress, InlineResumption);
                Check.Equal(1, Interlocked.Increment(ref inside), "holders inside the lock");
                Interlocked.Decrement(ref inside);
            }
        }
    }

    private static async Task AsyncLockTryLockWhileHeldAsync(ScenarioEnvironment env, CancellationToken cancellationToken)
    {
        var l = new AsyncLock();
        AsyncLock.Releaser holder = await l.LockAsync();
        env.AssertContext();
        Check.True(l.IsHeld, "held");

        Check.False(l.TryLock(out AsyncLock.Releaser other), "TryLock while held");
        Check.False(other.IsAcquired, "failed TryLock yields an unacquired releaser");

        ValueTask<AsyncLock.Releaser> zero = l.TryLockAsync(TimeSpan.Zero);
        Check.True(zero.IsCompleted, "TryLockAsync(Zero) completes synchronously");
        AsyncLock.Releaser zeroResult = await zero; // already completed: does not yield
        env.AssertContext();
        Check.False(zeroResult.IsAcquired, "TryLockAsync(Zero) while held is not acquired");

        holder.Dispose();
        CheckClean(l);
    }

    private static void CheckClean(AsyncLock l)
    {
        Check.False(l.IsHeld, "AsyncLock released at the end");
        Check.True(l.TryLock(out AsyncLock.Releaser r), "TryLock succeeds at the end (no waiter left)");
        r.Dispose();
        Check.False(l.IsHeld, "AsyncLock released after the final TryLock");
    }
}
