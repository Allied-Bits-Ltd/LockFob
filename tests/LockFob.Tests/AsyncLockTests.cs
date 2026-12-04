// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

// These tests deliberately call LockAsync() without a token: an uncancellable wait takes a different
// path (nothing is armed) from a cancellable one, and passing TestContext's token would change that.
#pragma warning disable xUnit1051

namespace LockFob.Tests;

public class AsyncLockTests
{
    private static readonly TimeSpan s_generous = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task LockAsync_Uncontended_CompletesSynchronously()
    {
        var l = new AsyncLock();

        var t = l.LockAsync();

        Assert.True(t.IsCompletedSuccessfully);
        Assert.True(l.IsHeld);
        using var r = await t;
        Assert.True(r.IsAcquired);
    }

    [Fact]
    public void TryLock_WhenFree_Succeeds_WhenHeld_Fails()
    {
        var l = new AsyncLock();

        Assert.True(l.TryLock(out var first));
        Assert.True(first.IsAcquired);
        Assert.True(l.IsHeld);

        Assert.False(l.TryLock(out var second));
        Assert.False(second.IsAcquired);

        first.Dispose();
        Assert.False(l.IsHeld);
        Assert.True(l.TryLock(out var third));
        third.Dispose();
    }

    [Fact]
    public async Task Waiters_GrantedInArrivalOrder()
    {
        var l = new AsyncLock();
        var order = new List<int>();
        var holder = await l.LockAsync();

        var tasks = new List<Task>();
        for (int i = 0; i < 50; i++)
        {
            tasks.Add(AcquireAndRecord(i));
        }

        holder.Dispose();
        Assert.True(await TestUtil.CompletesWithin(Task.WhenAll(tasks), s_generous));
        Assert.Equal(Enumerable.Range(0, 50), order);
        Assert.False(l.IsHeld);

        async Task AcquireAndRecord(int index)
        {
            // LockAsync is called synchronously before the first await, so enqueue order == index order.
            using var r = await l.LockAsync();
            lock (order)
            {
                order.Add(index);
            }
        }
    }

    [Fact]
    public async Task TryLock_WithQueuedWaiter_Fails_NoBarging()
    {
        var l = new AsyncLock();
        var holder = await l.LockAsync();
        var waiter = l.LockAsync().Observe();

        Assert.False(l.TryLock(out var before));
        Assert.False(before.IsAcquired);

        holder.Dispose();

        Assert.False(l.TryLock(out var after));
        Assert.False(after.IsAcquired);

        var granted = await waiter;
        Assert.True(granted.IsAcquired);
        Assert.True(l.IsHeld);
        granted.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task Release_HandsOffSynchronously()
    {
        var l = new AsyncLock();
        var holder = await l.LockAsync();
        var waiterTask = l.LockAsync().Observe();
        Assert.False(waiterTask.IsCompleted);

        holder.Dispose();

        // Ownership was transferred inside Dispose: the lock never became free in between.
        Assert.True(l.IsHeld);
        Assert.False(l.TryLock(out _));

        Assert.True(await TestUtil.CompletesWithin(waiterTask, s_generous));
        var granted = await waiterTask;
        Assert.True(granted.IsAcquired);
        granted.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task H1_DoubleDispose_DoesNotReleaseNextOwner()
    {
        var l = new AsyncLock();
        var a = await l.LockAsync();
        var copy = a;
        a.Dispose();
        var b = await l.LockAsync();

        a.Dispose();
        copy.Dispose();

        Assert.True(l.IsHeld);
        Assert.False(l.TryLock(out _));
        b.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public void DefaultReleaser_Dispose_IsNoOp()
    {
        var l = new AsyncLock();
        Assert.True(l.TryLock(out var held));

        default(AsyncLock.Releaser).Dispose();

        Assert.True(l.IsHeld);
        held.Dispose();
    }

    [Fact]
    public void DefaultReleaser_IsAcquired_False()
    {
        Assert.False(default(AsyncLock.Releaser).IsAcquired);
    }

    [Fact]
    public async Task PreCancelledToken_Throws_EvenWhenFree()
    {
        var l = new AsyncLock();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await l.LockAsync(cts.Token));

        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task Release_FromOtherThread_GrantsNextWaiter()
    {
        var l = new AsyncLock();
        var holder = await l.LockAsync();
        var waiterTask = l.LockAsync().Observe();

        Task releaseTask;
        using (ExecutionContext.SuppressFlow())
        {
            releaseTask = Task.Run(() => holder.Dispose());
        }

        await releaseTask;
        Assert.True(await TestUtil.CompletesWithin(waiterTask, s_generous));
        var granted = await waiterTask;
        Assert.True(granted.IsAcquired);
        Assert.True(l.IsHeld);
        granted.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task GrantedWaiter_DoesNotSeeReleasersAsyncLocal()
    {
        var l = new AsyncLock();
        var local = new AsyncLocal<int>();
        var holder = await l.LockAsync();

        var observed = WaitAndObserve();

        local.Value = 42;
        holder.Dispose();

        Assert.Equal(0, await observed);

        async Task<int> WaitAndObserve()
        {
            Assert.Equal(0, local.Value);
            using var r = await l.LockAsync();
            return local.Value;
        }
    }

    [Fact]
    public async Task F2_ManySynchronousWaiters_NoStackOverflow()
    {
        const int Count = 10_000;
        var l = new AsyncLock();
        var holder = await l.LockAsync();

        var tasks = new Task[Count];
        for (int i = 0; i < Count; i++)
        {
            tasks[i] = AcquireAndRelease();
        }

        holder.Dispose();

        Assert.True(await TestUtil.CompletesWithin(Task.WhenAll(tasks), s_generous));
        Assert.False(l.IsHeld);

        async Task AcquireAndRelease()
        {
            var r = await l.LockAsync();
            r.Dispose();
        }
    }

    [Fact]
    public async Task R2_SelfAcquisition_IsDocumentedDeadlock()
    {
        var l = new AsyncLock();
        var outer = await l.LockAsync();

        var inner = l.LockAsync().Observe();
        Assert.False(await TestUtil.CompletesWithin(inner, TimeSpan.FromMilliseconds(200)));

        outer.Dispose();
        var innerReleaser = await inner;
        innerReleaser.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public void Ctor_NullTimeProvider_Throws()
    {
        Assert.Throws<ArgumentNullException>("timeProvider", () => new AsyncLock(null!));
    }

    [Fact]
    public async Task H5_ReleaseInsideWaiterContinuation_CompletesSynchronously()
    {
        var l = new AsyncLock();
        var holder = await l.LockAsync();

        var first = AcquireAndReleaseInContinuation();
        var second = l.LockAsync().Observe();

        holder.Dispose();

        Assert.True(await TestUtil.CompletesWithin(first, s_generous));
        Assert.True(await first, "Dispose inside the continuation should have returned with the lock handed off.");
        Assert.True(await TestUtil.CompletesWithin(second, s_generous));
        var r2 = await second;
        Assert.True(r2.IsAcquired);
        r2.Dispose();
        Assert.False(l.IsHeld);

        async Task<bool> AcquireAndReleaseInContinuation()
        {
            var r = await l.LockAsync();
            r.Dispose();

            // Dispose returned (did not block on, or inline, the next waiter's continuation) and the lock was
            // handed off to the queued waiter, so it is still held.
            return l.IsHeld;
        }
    }
}
