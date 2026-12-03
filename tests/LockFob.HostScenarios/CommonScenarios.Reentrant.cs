// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

// The runner's watchdog token is deliberately not forwarded: waits without a token take the library's unarmed
// path, and the scenarios cancel through their own CancellationTokenSource where cancellation is the point.
#pragma warning disable CA2016

namespace LockFob.HostScenarios;

public static partial class CommonScenarios
{
    private static async Task ReentrantNestingAsync(ScenarioEnvironment env, CancellationToken cancellationToken)
    {
        var l = new ReentrantAsyncLock();
        int inside = 0;
        await RunWorkers(_ => Worker());
        env.AssertContext();
        CheckClean(l);

        async Task Worker()
        {
            for (int i = 0; i < Rounds; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using ReentrantAsyncLock.Scope scope = await l.LockAsync();
                env.AssertContext();
                Check.Equal(1, Interlocked.Increment(ref inside), "top-level holders");
                using (ReentrantAsyncLock.Scope child = await scope.LockNestedAsync())
                {
                    env.AssertContext();
                    Check.True(child.IsActive, "nested scope active");
                    Check.False(scope.IsActive, "parent lends its lease to the nested scope");
                    await Task.Yield();
                    env.AssertContext();
                    Check.Equal(1, Volatile.Read(ref inside), "top-level holders inside nested scope");
                }

                Check.True(scope.IsActive, "parent active again after the nested scope");
                Check.True(scope.TryLockNested(out ReentrantAsyncLock.Scope? again), "TryLockNested after the nested scope ended");
                again!.Dispose();
                Check.Equal(1, Volatile.Read(ref inside), "top-level holders before leaving");
                Interlocked.Decrement(ref inside);
            }
        }
    }

    private static async Task ReentrantCancelAndTimeoutAsync(ScenarioEnvironment env, CancellationToken cancellationToken)
    {
        var l = new ReentrantAsyncLock();
        ReentrantAsyncLock.Scope parent = await l.LockAsync();
        env.AssertContext();
        ReentrantAsyncLock.Scope child = await parent.LockNestedAsync();
        env.AssertContext();
        Check.True(child.IsActive, "child active");

        // A stranger waits for the whole lock.
        Task<ReentrantAsyncLock.Scope> stranger = l.LockAsync().AsTask();
        Check.False(stranger.IsCompleted, "stranger waits while the lock is held");

        // A nested wait on the parent (whose lease is lent to the child) is cancelled; another times out.
        using (var cts = new CancellationTokenSource())
        {
            Task cancelled = parent.LockNestedAsync(cts.Token).AsTask();
            Check.False(cancelled.IsCompleted, "nested wait is pending while the child is active");
            cts.Cancel();
            await Check.CancelledAsync(() => cancelled, "cancelled nested wait");
            env.AssertContext();
        }

        ReentrantAsyncLock.Scope? timedOut = await parent.TryLockNestedAsync(ShortTimeout);
        env.AssertContext();
        Check.True(timedOut is null, "TryLockNestedAsync timed out while the child is active");

        ReentrantAsyncLock.Scope? strangerTry = await l.TryLockAsync(ShortTimeout);
        env.AssertContext();
        Check.True(strangerTry is null, "TryLockAsync timed out while held");

        // Deferred release: disposing the parent waits for its active child; then the stranger gets the lock.
        parent.Dispose();
        Check.False(stranger.IsCompleted, "stranger still waits for the active child");
        Check.True(l.IsHeld, "held while the child is active");
        child.Dispose();
        using (ReentrantAsyncLock.Scope s = await stranger)
        {
            env.AssertContext();
            Check.True(s.IsActive, "stranger acquired after the deferred release");
            Check.True(l.IsHeld, "held by the stranger");
        }
        CheckClean(l);
    }

    /// <summary>
    /// Cross-thread release (see AsyncLock.CrossThreadRelease) for the reentrant lock: a nested wait queued on the
    /// host context is released when the active child scope is disposed on a pool thread, and a stranger's wait when
    /// the top-level scope is. Each must resume on the host context, never inside the releasing <c>Dispose()</c>.
    /// </summary>
    private static async Task ReentrantCrossThreadReleaseAsync(ScenarioEnvironment env, CancellationToken cancellationToken)
    {
        var l = new ReentrantAsyncLock();
        ReentrantAsyncLock.Scope parent = await l.LockAsync();
        env.AssertContext();
        ReentrantAsyncLock.Scope child = await parent.LockNestedAsync();
        env.AssertContext();

        Task nested = NestedAsync();
        Check.False(nested.IsCompleted, "nested wait is pending while the child is active");
        await ReleaseOnPoolAsync(child.Dispose);
        env.AssertContext();
        await nested;
        env.AssertContext();

        Task stranger = StrangerAsync();
        Check.False(stranger.IsCompleted, "stranger waits while the lock is held");
        await ReleaseOnPoolAsync(parent.Dispose);
        env.AssertContext();
        await stranger;
        env.AssertContext();
        CheckClean(l);

        async Task NestedAsync()
        {
            using (ReentrantAsyncLock.Scope s = await parent.LockNestedAsync())
            {
                env.AssertContext();
                Check.False(t_releaseInProgress, InlineResumption);
                Check.True(s.IsActive, "nested scope active after the child ended");
            }
        }

        async Task StrangerAsync()
        {
            using (ReentrantAsyncLock.Scope s = await l.LockAsync())
            {
                env.AssertContext();
                Check.False(t_releaseInProgress, InlineResumption);
                Check.True(s.IsActive, "stranger acquired after the top-level scope ended");
            }
        }
    }

    private static void CheckClean(ReentrantAsyncLock l)
    {
        Check.False(l.IsHeld, "ReentrantAsyncLock released at the end");
        Check.True(l.TryLock(out ReentrantAsyncLock.Scope? scope), "TryLock succeeds at the end (no waiter left)");
        scope!.Dispose();
        Check.False(l.IsHeld, "ReentrantAsyncLock released after the final TryLock");
    }
}
