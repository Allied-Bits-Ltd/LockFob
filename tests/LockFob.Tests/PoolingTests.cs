// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

#if NET
using System.Runtime.CompilerServices;

// CA2012: these tests keep, copy and re-read value tasks on purpose, to check what pooling does with such misuse.
// xUnit1051: the waits deliberately take no token (or a test-owned one): a token arms the waiter, which changes
// whether it may be reused, i.e. what each test checks.
// xUnit1031: one test blocks on a pending value task on purpose (pooling must keep that working).
#pragma warning disable CA2012, xUnit1031, xUnit1051

namespace LockFob.Tests;

/// <summary>
/// The waiter pooling rules (.NET only; netstandard2.0 never pools). A waiter is reused only when both its consumer and
/// its completer are done with it and nothing else can still reach it; reuse invalidates every handle of the earlier
/// use; an idle waiter keeps nothing of the earlier acquisition reachable. Each test makes one contended wait, lets it
/// finish, then checks with a second contended wait whether the same waiter object came back
/// (<see cref="ObservedExtensions.SourceOf{T}"/>).
/// </summary>
public class PoolingTests
{
    private static readonly TimeSpan s_generous = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task FinishedWait_WaiterIsReused()
    {
        var l = new AsyncLock();
        var holder = await l.LockAsync();
        var first = l.LockAsync();
        object? waiter = ObservedExtensions.SourceOf(first);
        Assert.NotNull(waiter);

        holder.Dispose();               // grant: the completer is done when Dispose returns
        var r = await first;            // the consumer is done: back to the pool

        var second = l.LockAsync();     // contended again (r holds the lock)
        Assert.Same(waiter, ObservedExtensions.SourceOf(second));

        r.Dispose();
        (await second).Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task StaleHandle_AfterReuse_Throws_AndDoesNotStealTheNewResult()
    {
        var l = new AsyncLock();
        var holder = await l.LockAsync();
        var first = l.LockAsync();
        var stale = first;              // a copy of the handle, kept past its use (ValueTask misuse)

        holder.Dispose();
        var r = await first;
        var second = l.LockAsync();     // reuses the waiter

        Assert.Throws<InvalidOperationException>(() => stale.Result);

        r.Dispose();
        var r2 = await second;          // the new acquisition still gets its own result
        Assert.True(l.IsHeld);
        r2.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task ReadingTheResultTwice_Throws()
    {
        var l = new AsyncLock();
        var holder = await l.LockAsync();
        var pending = l.LockAsync();
        holder.Dispose();

        var r = await pending;
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await pending);
        r.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task BlockingResult_OnPendingWait_Works_AndWaiterIsNotReused()
    {
        var l = new AsyncLock();
        var holder = await l.LockAsync();
        var pending = l.LockAsync();
        object? waiter = ObservedExtensions.SourceOf(pending);

        var release = Task.Run(async () =>
        {
            await Task.Delay(50);
            holder.Dispose();
        });
        var r = pending.Result;         // blocks until granted, as with a Task-backed value task
        await release.WaitAsync(s_generous);

        var next = l.LockAsync();
        Assert.NotSame(waiter, ObservedExtensions.SourceOf(next));
        r.Dispose();
        (await next).Dispose();
    }

    [Fact]
    public async Task WaitWithTimeout_WaiterIsNotReused()
    {
        // A timer callback can still be in flight after the timer is disposed.
        var l = new AsyncLock();
        var holder = await l.LockAsync();
        var first = l.LockAsync(TimeSpan.FromHours(1));
        object? waiter = ObservedExtensions.SourceOf(first);
        holder.Dispose();
        var r = await first;

        var next = l.LockAsync();
        Assert.NotSame(waiter, ObservedExtensions.SourceOf(next));
        r.Dispose();
        (await next).Dispose();
    }

    [Fact]
    public async Task GrantedWaitWithUnusedToken_WaiterIsReused()
    {
        // The registration is unregistered before its callback ever ran: nothing can reach the waiter afterwards.
        using var cts = new CancellationTokenSource();
        var l = new AsyncLock();
        var holder = await l.LockAsync();
        var first = l.LockAsync(cts.Token);
        object? waiter = ObservedExtensions.SourceOf(first);
        holder.Dispose();
        var r = await first;

        var next = l.LockAsync();
        Assert.Same(waiter, ObservedExtensions.SourceOf(next));
        r.Dispose();
        (await next).Dispose();
    }

    [Fact]
    public async Task CancelledWait_ThrowsTaskCanceledException_WithItsToken_AndWaiterIsReused()
    {
        // The cancellation callback itself completed the wait, and it touches the waiter no more once it returns.
        using var cts = new CancellationTokenSource();
        var l = new AsyncLock();
        var holder = await l.LockAsync();
        var first = l.LockAsync(cts.Token);
        object? waiter = ObservedExtensions.SourceOf(first);

        cts.Cancel();
        var ex = await Assert.ThrowsAsync<TaskCanceledException>(async () => await first);
        Assert.Equal(cts.Token, ex.CancellationToken);

        var next = l.LockAsync();
        Assert.Same(waiter, ObservedExtensions.SourceOf(next));
        holder.Dispose();
        (await next).Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task MoreConcurrentWaitersThanThePoolHolds_AllGrantedInOrder()
    {
        var l = new AsyncLock();
        for (int round = 0; round < 3; round++)
        {
            var holder = await l.LockAsync();
            var waits = Enumerable.Range(0, 100).Select(_ => l.LockAsync().Observe()).ToArray();
            holder.Dispose();
            for (int i = 0; i < waits.Length; i++)
            {
                Assert.True(waits[i].IsCompleted, $"waiter {i} not granted in order");
                Assert.False(waits.Skip(i + 1).Any(w => w.IsCompleted), $"a waiter behind {i} was granted early");
                (await waits[i]).Dispose();
            }
        }

        Assert.False(l.IsHeld);
        Assert.Equal(0, l.QueuedCount);
    }

    [Fact]
    public async Task KeyedLock_PooledWaiter_DoesNotKeepTheKeyReachable()
    {
        var l = new AsyncKeyedLock<object>();
        var weakKey = await WaitOnFreshKeyAndFinish(l);

        // The waiter is idle in the pool now; reusing it would overwrite its entry, so check before any reuse.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(weakKey.IsAlive, "an idle keyed waiter kept the key of its earlier use reachable");

        // And the idle waiter is reused for another key.
        var other = new object();
        var holder = await l.LockAsync(other);
        var next = l.LockAsync(other);

        holder.Dispose();
        (await next).Dispose();
        Assert.Equal(0, l.Count);
        GC.KeepAlive(l);
    }

    [Fact]
    public async Task ReentrantLock_PooledWaiter_DoesNotKeepTheParentScopeReachable()
    {
        var l = new ReentrantAsyncLock();
        var weakScope = await NestedWaitAndFinish(l);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(weakScope.IsAlive, "an idle reentrant waiter kept its parent scope reachable");
        Assert.False(l.IsHeld);
        GC.KeepAlive(l);
    }

    [Fact]
    public async Task ReaderWriterLock_ReadAndWriteWaiters_AreReused()
    {
        var l = new AsyncReaderWriterLock();
        var w = await l.WriteLockAsync();
        var read = l.ReadLockAsync();
        object? readWaiter = ObservedExtensions.SourceOf(read);
        w.Dispose();
        var r = await read;

        var write = l.WriteLockAsync();
        object? writeWaiter = ObservedExtensions.SourceOf(write);
        r.Dispose();
        w = await write;

        var read2 = l.ReadLockAsync();
        Assert.Same(readWaiter, ObservedExtensions.SourceOf(read2));
        w.Dispose();
        r = await read2;
        var write2 = l.WriteLockAsync();
        Assert.Same(writeWaiter, ObservedExtensions.SourceOf(write2));
        r.Dispose();
        (await write2).Dispose();
        Assert.False(l.IsReadHeld || l.IsWriteHeld);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> WaitOnFreshKeyAndFinish(AsyncKeyedLock<object> l)
    {
        var key = new object();
        var holder = await l.LockAsync(key);
        var pending = l.LockAsync(key);
        holder.Dispose();
        (await pending).Dispose();
        return new WeakReference(key);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> NestedWaitAndFinish(ReentrantAsyncLock l)
    {
        var scope = await l.LockAsync();
        var child = await scope.LockNestedAsync();
        var pending = scope.LockNestedAsync();      // queued on scope: the waiter's parent is scope
        child.Dispose();
        (await pending).Dispose();
        scope.Dispose();
        return new WeakReference(scope);
    }
}
#endif
