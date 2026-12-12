// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using Microsoft.Extensions.Time.Testing;
using Scope = LockFob.ReentrantAsyncLock.Scope;

// These tests choose their tokens deliberately (none, or a specific CTS): passing TestContext's token
// would change which path (armed or not) a wait takes.
#pragma warning disable xUnit1051

namespace LockFob.Tests;

public class ReentrantAsyncLockTests
{
    private static readonly TimeSpan s_bound = TimeSpan.FromSeconds(10);

    private int _inside;
    private int _maxInside;
    private int _bodiesDone;

    [Fact]
    public async Task Root_Uncontended_Synchronous()
    {
        var l = new ReentrantAsyncLock();

        var t = l.LockAsync();

        Assert.True(t.IsCompletedSuccessfully);
        Assert.True(l.IsHeld);
        var s = await t;
        Assert.True(s.IsActive);
        s.Dispose();
        Assert.False(l.IsHeld);
        Assert.False(s.IsActive);
    }

    [Fact]
    public async Task Stranger_WaitsUntilWholeChainReleased()
    {
        var l = new ReentrantAsyncLock();
        var root = await l.LockAsync();
        var mid = await root.LockNestedAsync();
        var leaf = await mid.LockNestedAsync();

        var stranger = l.LockAsync().Observe();
        Assert.False(stranger.IsCompleted);
        Assert.Equal(1, l.QueuedCount);

        leaf.Dispose();
        Assert.False(stranger.IsCompleted);
        mid.Dispose();
        Assert.False(stranger.IsCompleted);
        root.Dispose();

        Assert.True(await TestUtil.CompletesWithin(stranger, s_bound));
        var s = await stranger;
        Assert.True(s.IsActive);
        Assert.True(l.IsHeld);
        s.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task Nested_Sequential_EntersImmediately()
    {
        var l = new ReentrantAsyncLock();
        using var root = await l.LockAsync();

        Recurse(root, 200);

        Assert.True(root.IsActive);

        static void Recurse(Scope s, int depth)
        {
            if (depth == 0)
            {
                return;
            }

            var t = s.LockNestedAsync();
            Assert.True(t.IsCompletedSuccessfully);
            using var child = t.Result;
            Assert.False(s.IsActive);
            Assert.True(child.IsActive);
            Recurse(child, depth - 1);
        }
    }

    [Fact]
    public async Task R1_ConcurrentChildren_Serialized()
    {
        var l = new ReentrantAsyncLock();
        using var scope = await l.LockAsync();

        // Hold a first child so all 16 must queue on the scope: proves real contention.
        var first = await scope.LockNestedAsync();
        var all = Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            using var c = await scope.LockNestedAsync();
            EnterOracle();
            await Task.Yield();
            ExitOracle();
            _ = Interlocked.Increment(ref _bodiesDone);
        })));

        Assert.True(await TestUtil.BecomesTrueWithin(() => scope.QueuedCount == 16, s_bound));
        Assert.False(all.IsCompleted);
        first.Dispose();

        await AssertChildrenCompleteAsync(all, l, 16);
        await all;
        Assert.Equal(1, Volatile.Read(ref _maxInside));
        Assert.True(scope.IsActive);
    }

    [Fact]
    public async Task R6_ForkJoinWithWaitingStranger_NoLostWakeup()
    {
        var l = new ReentrantAsyncLock();
        var scope = await l.LockAsync();

        var stranger = l.LockAsync().Observe();
        Assert.False(stranger.IsCompleted);

        // Hold a first child so all 16 must queue on the scope: proves real contention.
        var first = await scope.LockNestedAsync();
        var all = Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            using var c = await scope.LockNestedAsync();
            EnterOracle();
            await Task.Yield();
            ExitOracle();
            _ = Interlocked.Increment(ref _bodiesDone);
        })));

        Assert.True(await TestUtil.BecomesTrueWithin(() => scope.QueuedCount == 16, s_bound));
        Assert.False(all.IsCompleted);
        first.Dispose();

        await AssertChildrenCompleteAsync(all, l, 16);
        await all;
        Assert.Equal(1, Volatile.Read(ref _maxInside));
        Assert.False(stranger.IsCompleted);

        scope.Dispose();

        Assert.True(await TestUtil.CompletesWithin(stranger, s_bound));
        using var s = await stranger;
        Assert.True(s.IsActive);
    }

    [Fact]
    public async Task R8_SuppressFlowChild_UsesScope_NoDeadlock()
    {
        var l = new ReentrantAsyncLock();
        using var root = await l.LockAsync();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        Task child;
        using (ExecutionContext.SuppressFlow())
        {
            child = Task.Run(async () =>
            {
                using var c = await root.LockNestedAsync();
                EnterOracle();
                Assert.False(root.IsActive);
                await gate.Task;
                ExitOracle();
            });
        }

        Assert.True(await TestUtil.BecomesTrueWithin(() => !root.IsActive, s_bound));

        // A second non-flowing child queues behind the first on the same scope: serialization comes from
        // the scope object, not from any ambient flow.
        Task second;
        using (ExecutionContext.SuppressFlow())
        {
            second = Task.Run(async () =>
            {
                using var c = await root.LockNestedAsync();
                EnterOracle();
                await Task.Yield();
                ExitOracle();
            });
        }

        Assert.True(await TestUtil.BecomesTrueWithin(() => root.QueuedCount == 1, s_bound));
        Assert.False(second.IsCompleted);
        gate.SetResult(true);

        var both = Task.WhenAll(child, second);
        Assert.True(await TestUtil.CompletesWithin(both, s_bound));
        await both;
        Assert.Equal(1, Volatile.Read(ref _maxInside));
        Assert.True(root.IsActive);
    }

    [Fact]
    public async Task R9_WrappedAcquisitionHelper_Works()
    {
        var l = new ReentrantAsyncLock();
        using var root = await l.LockAsync();

        var t = Helper(root);
        Assert.True(await TestUtil.CompletesWithin(t, s_bound));
        var c = await t;
        Assert.True(c.IsActive);
        Assert.False(root.IsActive);

        var inner = Helper(c);
        Assert.True(await TestUtil.CompletesWithin(inner, s_bound));
        (await inner).Dispose();
        c.Dispose();
        Assert.True(root.IsActive);

        static async Task<Scope> Helper(Scope s) => await s.LockNestedAsync();
    }

    [Fact]
    public async Task R7_EnsureActive_ThrowsInLentParent_PassesAfter()
    {
        var l = new ReentrantAsyncLock();
        using var parent = await l.LockAsync();
        Assert.True(parent.IsActive);
        parent.EnsureActive();

        var child = await parent.LockNestedAsync();

        Assert.False(parent.IsActive);
        Assert.Throws<InvalidOperationException>(parent.EnsureActive);
        Assert.True(child.IsActive);
        child.EnsureActive();

        child.Dispose();

        Assert.True(parent.IsActive);
        parent.EnsureActive();
    }

    [Fact]
    public async Task TryLockNested_WhenChildActive_ReturnsFalse()
    {
        var l = new ReentrantAsyncLock();
        using var parent = await l.LockAsync();

        Assert.True(parent.TryLockNested(out var child));
        Assert.NotNull(child);

        Assert.False(parent.TryLockNested(out var second));
        Assert.Null(second);
        Assert.Null(await parent.TryLockNestedAsync(TimeSpan.Zero));
        Assert.Equal(0, parent.QueuedCount);

        // Recursion through the active child still enters immediately.
        Assert.True(child.TryLockNested(out var grandchild));
        grandchild.Dispose();

        child.Dispose();
        Assert.True(parent.TryLockNested(out var third));
        third.Dispose();
    }

    [Fact]
    public async Task TryLock_WhenHeld_ReturnsFalseAndNull()
    {
        var l = new ReentrantAsyncLock();
        Assert.True(l.TryLock(out var holder));
        Assert.NotNull(holder);

        Assert.False(l.TryLock(out var s));
        Assert.Null(s);
        Assert.Null(await l.TryLockAsync(TimeSpan.Zero));
        await Assert.ThrowsAsync<TimeoutException>(() => l.LockAsync(TimeSpan.Zero).Observe());
        Assert.Equal(0, l.QueuedCount);

        holder.Dispose();
        Assert.True(l.TryLock(out var again));
        again.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task Nested_Cancellation_And_Timeout()
    {
        var time = new FakeTimeProvider();
        var l = new ReentrantAsyncLock(time);
        using var parent = await l.LockAsync();
        var first = await parent.LockNestedAsync();

        using var cts = new CancellationTokenSource();
        var canceled = parent.LockNestedAsync(cts.Token).Observe();
        var timedOut = parent.LockNestedAsync(TimeSpan.FromSeconds(1)).Observe();
        var tryTimedOut = parent.TryLockNestedAsync(TimeSpan.FromSeconds(1)).Observe();
        var next = parent.LockNestedAsync().Observe();
        Assert.Equal(4, parent.QueuedCount);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        Assert.Equal(3, parent.QueuedCount);

        time.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<TimeoutException>(() => timedOut);
        Assert.Null(await tryTimedOut);
        Assert.Equal(1, parent.QueuedCount);
        Assert.False(next.IsCompleted);

        first.Dispose();

        Assert.True(await TestUtil.CompletesWithin(next, s_bound));
        var granted = await next;
        Assert.True(granted.IsActive);
        Assert.False(parent.IsActive);
        Assert.Equal(0, parent.QueuedCount);
        granted.Dispose();
        Assert.True(parent.IsActive);
    }

    [Fact]
    public async Task Root_Cancellation_And_Timeout()
    {
        var time = new FakeTimeProvider();
        var l = new ReentrantAsyncLock(time);
        var holder = await l.LockAsync();

        using var cts = new CancellationTokenSource();
        var canceled = l.LockAsync(cts.Token).Observe();
        var timedOut = l.TryLockAsync(TimeSpan.FromSeconds(1)).Observe();
        var next = l.LockAsync().Observe();

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(await timedOut);
        Assert.Equal(1, l.QueuedCount);

        holder.Dispose();
        Assert.True(await TestUtil.CompletesWithin(next, s_bound));
        (await next).Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task PreCancelled_Nested_Throws()
    {
        var l = new ReentrantAsyncLock();
        using var parent = await l.LockAsync();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Free (parent has no active child), yet a canceled token still fails the call.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => parent.LockNestedAsync(cts.Token).Observe());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => parent.TryLockNestedAsync(TimeSpan.FromSeconds(1), cts.Token).Observe());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => l.LockAsync(cts.Token).Observe());

        Assert.True(parent.IsActive);
        Assert.Equal(0, parent.QueuedCount);
    }

    [Fact]
    public async Task InvalidTimeout_ThrowsWithoutStateChange()
    {
        var l = new ReentrantAsyncLock();
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = l.LockAsync(TimeSpan.FromMilliseconds(-2)).Observe(); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = l.TryLockAsync(TimeSpan.MaxValue).Observe(); });
        Assert.False(l.IsHeld);

        using var parent = await l.LockAsync();
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = parent.LockNestedAsync(TimeSpan.MinValue).Observe(); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = parent.TryLockNestedAsync(TimeSpan.FromMilliseconds(0xFFFFFFFFL)).Observe(); });
        Assert.True(parent.IsActive);
    }

    [Fact]
    public void Constructor_NullTimeProvider_Throws() =>
        Assert.Throws<ArgumentNullException>(() => new ReentrantAsyncLock(null!));

    /// <summary>
    /// Waits for the queued children of a fan-out test. If they are not done within <see cref="s_bound"/>, fails
    /// with evidence instead of a bare <c>Assert.True</c>: the lock's state at the timeout (an idle node with queued
    /// waiters is a lost wakeup), how many child bodies had finished, and whether the rest finish within a further
    /// minute (slow, for example a starved thread pool) or not (stuck).
    /// </summary>
    private async Task AssertChildrenCompleteAsync(Task all, ReentrantAsyncLock l, int total)
    {
        if (await TestUtil.CompletesWithin(all, s_bound))
        {
            return;
        }

        var dump = l.Describe();
        int doneAtTimeout = Volatile.Read(ref _bodiesDone);
        var extra = System.Diagnostics.Stopwatch.StartNew();
        bool finishedLater = await TestUtil.CompletesWithin(all, TimeSpan.FromMinutes(1));
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        Assert.Fail(string.Format(
            inv,
            "Children not done within {0} s: {1}/{2} bodies finished, grantable waiter at the timeout (lost wakeup): {3}; {4}.{5}{6}",
            s_bound.TotalSeconds,
            doneAtTimeout,
            total,
            dump.HasGrantableWaiter ? "YES" : "no",
            finishedLater
                ? string.Format(inv, "all finished {0:F1} s later (slow, not stuck)", extra.Elapsed.TotalSeconds)
                : string.Format(inv, "still not done after a further {0:F0} s (stuck)", extra.Elapsed.TotalSeconds),
            Environment.NewLine,
            dump.Text));
    }

    private void EnterOracle()
    {
        int now = Interlocked.Increment(ref _inside);
        int seen;
        while (now > (seen = Volatile.Read(ref _maxInside)))
        {
            _ = Interlocked.CompareExchange(ref _maxInside, now, seen);
        }
    }

    private void ExitOracle() => Interlocked.Decrement(ref _inside);
}
