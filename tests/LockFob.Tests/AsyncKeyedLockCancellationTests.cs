// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using Microsoft.Extensions.Time.Testing;

// These tests choose their tokens deliberately (none, or a specific CTS): passing TestContext's token
// would change which path (armed or not) a wait takes.
#pragma warning disable xUnit1051

namespace LockFob.Tests;

public class AsyncKeyedLockCancellationTests
{
    private static readonly TimeSpan s_generous = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task K7_CancelAndTimeoutStorm_CountReturnsToZero()
    {
        const int Keys = 100;
        const int Waiters = 10_000;
        var time = new FakeTimeProvider();
        var l = new AsyncKeyedLock<int>(null, time);
        using var cts = new CancellationTokenSource();

        var holders = new AsyncKeyedLock<int>.Releaser[Keys];
        for (int k = 0; k < Keys; k++)
        {
            holders[k] = await l.LockAsync(k);
        }

        var canceled = new List<Task<AsyncKeyedLock<int>.Releaser>>();
        var throwingTimeouts = new List<Task<AsyncKeyedLock<int>.Releaser>>();
        var tryTimeouts = new List<Task<AsyncKeyedLock<int>.Releaser>>();
        for (int i = 0; i < Waiters; i++)
        {
            int key = i % Keys;
            switch (i % 4)
            {
                case 0:
                    canceled.Add(l.LockAsync(key, cts.Token).Observe());
                    break;
                case 1:
                    canceled.Add(l.LockAsync(key, TimeSpan.FromMinutes(5), cts.Token).Observe());
                    break;
                case 2:
                    throwingTimeouts.Add(l.LockAsync(key, TimeSpan.FromSeconds(1)).Observe());
                    break;
                default:
                    tryTimeouts.Add(l.TryLockAsync(key, TimeSpan.FromSeconds(1)).Observe());
                    break;
            }
        }

        Assert.Equal(Keys, l.Count);
        cts.Cancel();
        time.Advance(TimeSpan.FromSeconds(1));

        var all = canceled.Concat(throwingTimeouts).Concat(tryTimeouts).ToArray();
        Assert.True(await TestUtil.CompletesWithin(Task.WhenAll(all).ContinueWith(static _ => { }, TaskScheduler.Default), s_generous));
        Assert.All(canceled, t => Assert.True(t.IsCanceled));
        Assert.All(throwingTimeouts, t => Assert.IsType<TimeoutException>(t.Exception?.InnerException));
        Assert.All(tryTimeouts, t => Assert.False(t.Result.IsAcquired));

        // Only the holders' references remain.
        Assert.Equal(Keys, l.Count);
        for (int k = 0; k < Keys; k++)
        {
            Assert.Equal(1, l.PeekEntryForTesting(k)!.RefCount);
            holders[k].Dispose();
        }

        // Immediately, without polling.
        Assert.Equal(0, l.Count);
    }

    /// <summary>
    /// A queued waiter is never the last reference to its entry when it is aborted (a key with queued waiters
    /// is always held), so "the only reference" is the waiter's own: its exit must already be accounted for
    /// when the cancellation is observed, leaving exactly the holder's reference, and the holder's release then
    /// empties the map.
    /// </summary>
    [Fact]
    public async Task CancelledWaiter_ReferenceExitedBeforeExceptionObserved()
    {
        var l = new AsyncKeyedLock<string>();
        using var cts = new CancellationTokenSource();
        var holder = await l.LockAsync("k");
        var entry = l.PeekEntryForTesting("k")!;
        int countInCatch = -1;
        int refCountInCatch = -1;

        var waiter = WaitAndObserve();
        Assert.Equal(2, entry.RefCount);
        cts.Cancel();
        Assert.True(await TestUtil.CompletesWithin(waiter, s_generous));
        await waiter;

        Assert.Equal(1, countInCatch);
        Assert.Equal(1, refCountInCatch);

        holder.Dispose();
        Assert.True(entry.Retired);
        Assert.Equal(0, l.Count);

        async Task WaitAndObserve()
        {
            try
            {
                using (await l.LockAsync("k", Timeout.InfiniteTimeSpan, cts.Token).ConfigureAwait(false))
                {
                    Assert.Fail("The wait should have been canceled.");
                }
            }
            catch (OperationCanceledException)
            {
                countInCatch = l.Count;
                refCountInCatch = Volatile.Read(ref entry.RefCount);
            }
        }
    }

    [Fact]
    public async Task CancelledOnlyWaiterOfKey_ThenHolderReleases_CountZero()
    {
        var l = new AsyncKeyedLock<string>();
        using var cts = new CancellationTokenSource();
        var holder = await l.LockAsync("k");
        var waiter = l.LockAsync("k", TimeSpan.FromMinutes(5), cts.Token).Observe();
        Assert.Equal(1, l.Count);

        cts.Cancel();
        var oce = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
        Assert.Equal(cts.Token, oce.CancellationToken);
        Assert.Equal(1, l.Count);

        holder.Dispose();
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task PreCancelled_Throws_NoEntryCreated()
    {
        var l = new AsyncKeyedLock<string>(null, new ThrowingTimeProvider());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var calls = new[]
        {
            l.LockAsync("k", Timeout.InfiniteTimeSpan, cts.Token).Observe(),
            l.LockAsync("k", TimeSpan.Zero, cts.Token).Observe(),
            l.LockAsync("k", TimeSpan.FromSeconds(1), cts.Token).Observe(),
            l.TryLockAsync("k", Timeout.InfiniteTimeSpan, cts.Token).Observe(),
            l.TryLockAsync("k", TimeSpan.Zero, cts.Token).Observe(),
            l.TryLockAsync("k", TimeSpan.FromSeconds(1), cts.Token).Observe(),
        };

        foreach (var call in calls)
        {
            Assert.True(call.IsCanceled);
            var oce = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await call);
            Assert.Equal(cts.Token, oce.CancellationToken);
            Assert.Equal(0, l.Count);
        }

        Assert.False(l.IsHeld("k"));
    }

    [Fact]
    public async Task F3_CancelHead_NextGranted()
    {
        var l = new AsyncKeyedLock<string>();
        using var cts = new CancellationTokenSource();
        var holderA = await l.LockAsync("a");
        var holderB = await l.LockAsync("b");

        var headA = l.LockAsync("a", TimeSpan.FromMinutes(5), cts.Token).Observe();
        var nextA = l.LockAsync("a").Observe();
        var headB = l.LockAsync("b").Observe();

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => headA);
        Assert.False(nextA.IsCompleted);
        Assert.Equal(2, l.PeekEntryForTesting("a")!.RefCount);

        holderA.Dispose();
        Assert.True(await TestUtil.CompletesWithin(nextA, s_generous));
        var ra = await nextA;
        Assert.True(ra.IsAcquired);
        Assert.True(l.IsHeld("a"));

        // Key "b" is unaffected by "a"'s cancellation.
        Assert.False(headB.IsCompleted);
        holderB.Dispose();
        Assert.True(await TestUtil.CompletesWithin(headB, s_generous));
        (await headB).Dispose();

        ra.Dispose();
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task LockAsync_Timeout_ThrowsTimeoutException_ExitsReference()
    {
        var time = new FakeTimeProvider();
        var l = new AsyncKeyedLock<string>(null, time);
        var holder = await l.LockAsync("k");

        var waiter = l.LockAsync("k", TimeSpan.FromSeconds(1)).Observe();
        Assert.False(waiter.IsCompleted);
        Assert.Equal(2, l.PeekEntryForTesting("k")!.RefCount);

        time.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<TimeoutException>(() => waiter);
        Assert.Equal(1, l.PeekEntryForTesting("k")!.RefCount);
        Assert.True(l.IsHeld("k"));

        holder.Dispose();
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task TryLockAsync_Timeout_ReturnsUnacquired_ExitsReference()
    {
        var time = new FakeTimeProvider();
        var l = new AsyncKeyedLock<string>(null, time);
        var holder = await l.LockAsync("k");

        var waiter = l.TryLockAsync("k", TimeSpan.FromSeconds(1)).Observe();
        time.Advance(TimeSpan.FromMilliseconds(999));
        Assert.False(waiter.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(1));

        Assert.True(await TestUtil.CompletesWithin(waiter, s_generous));
        var r = await waiter;
        Assert.False(r.IsAcquired);
        r.Dispose(); // no-op
        Assert.True(l.IsHeld("k"));
        Assert.Equal(1, l.PeekEntryForTesting("k")!.RefCount);

        holder.Dispose();
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task TryLockAsync_GrantedBeforeTimeout_ReturnsAcquired()
    {
        var time = new FakeTimeProvider();
        var l = new AsyncKeyedLock<string>(null, time);
        var holder = await l.LockAsync("k");

        var waiter = l.TryLockAsync("k", TimeSpan.FromSeconds(1)).Observe();
        holder.Dispose();
        Assert.True(await TestUtil.CompletesWithin(waiter, s_generous));
        var r = await waiter;
        Assert.True(r.IsAcquired);

        // The timer was disarmed: elapsing the timeout now changes nothing.
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.True(l.IsHeld("k"));
        Assert.Equal(1, l.Count);

        r.Dispose();
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task ZeroTimeout_WhenHeld_FailsImmediately_NoWaiterOrEntryLeft()
    {
        // Creating a timer would throw: a zero timeout must never create one.
        var l = new AsyncKeyedLock<string>(null, new ThrowingTimeProvider());
        var holder = await l.LockAsync("k");

        var locked = l.LockAsync("k", TimeSpan.Zero);
        Assert.True(locked.IsFaulted);
        await Assert.ThrowsAsync<TimeoutException>(async () => await locked);

        var tried = l.TryLockAsync("k", TimeSpan.Zero);
        Assert.True(tried.IsCompletedSuccessfully);
        Assert.False((await tried).IsAcquired);

        Assert.Equal(1, l.Count);
        Assert.Equal(1, l.PeekEntryForTesting("k")!.RefCount);

        holder.Dispose();
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task ZeroTimeout_WhenFree_Acquires()
    {
        var l = new AsyncKeyedLock<string>(null, new ThrowingTimeProvider());

        var locked = l.LockAsync("k", TimeSpan.Zero);
        Assert.True(locked.IsCompletedSuccessfully);
        var r1 = await locked;
        Assert.True(r1.IsAcquired);
        r1.Dispose();

        var tried = l.TryLockAsync("k", TimeSpan.Zero);
        Assert.True(tried.IsCompletedSuccessfully);
        var r2 = await tried;
        Assert.True(r2.IsAcquired);
        Assert.True(l.IsHeld("k"));
        r2.Dispose();
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public void InvalidTimeout_ThrowsWithoutStateChange()
    {
        var l = new AsyncKeyedLock<string>();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        TimeSpan[] invalid =
        [
            TimeSpan.FromMilliseconds(-2),
            TimeSpan.MinValue,
            TimeSpan.FromMilliseconds(0xFFFFFFFF),
            TimeSpan.MaxValue,
        ];

        foreach (var timeout in invalid)
        {
            // Validated before the cancellation check and before any lookup.
            Assert.Throws<ArgumentOutOfRangeException>("timeout", () => { _ = l.LockAsync("k", timeout, cts.Token).Observe(); });
            Assert.Throws<ArgumentOutOfRangeException>("timeout", () => { _ = l.TryLockAsync("k", timeout, cts.Token).Observe(); });
            Assert.Equal(0, l.Count);
        }

        // A null key is reported first.
        Assert.Throws<ArgumentNullException>("key", () => { _ = l.LockAsync(null!, TimeSpan.MinValue).Observe(); });
        Assert.Throws<ArgumentNullException>("key", () => { _ = l.TryLockAsync(null!, TimeSpan.MinValue).Observe(); });
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task ValidTimeoutBoundaries_AreAccepted()
    {
        var l = new AsyncKeyedLock<string>(null, new FakeTimeProvider());
        foreach (var timeout in new[] { Timeout.InfiniteTimeSpan, TimeSpan.Zero, TimeSpan.FromMilliseconds(0xFFFFFFFE) })
        {
            (await l.LockAsync("k", timeout)).Dispose();
            (await l.TryLockAsync("k", timeout)).Dispose();
        }

        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task TimeProviderCreateTimerThrows_PropagatesAndExitsReference()
    {
        var l = new AsyncKeyedLock<string>(null, new ThrowingTimeProvider());
        var holder = await l.LockAsync("k");

        Assert.Throws<NotSupportedException>(() => { _ = l.LockAsync("k", TimeSpan.FromSeconds(1)).Observe(); });
        Assert.Throws<NotSupportedException>(() => { _ = l.TryLockAsync("k", TimeSpan.FromSeconds(1)).Observe(); });
        Assert.Equal(1, l.PeekEntryForTesting("k")!.RefCount);

        // No waiter was left queued: a waiter queued now is next in line.
        var next = l.LockAsync("k").Observe();
        holder.Dispose();
        Assert.True(await TestUtil.CompletesWithin(next, s_generous));
        (await next).Dispose();
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task CancelVsGrantStorm_PerKey_ExactlyOneOutcome()
    {
        var l = new AsyncKeyedLock<int>();
        const int Rounds = 2_000;
        int acquired = 0;
        int canceled = 0;
        for (int i = 0; i < Rounds; i++)
        {
            int key = i % 7;
            var holder = await l.LockAsync(key);
            using var cts = new CancellationTokenSource();
            var waiter = l.LockAsync(key, TimeSpan.FromMinutes(5), cts.Token).Observe();

            var release = Task.Run(holder.Dispose);
            var cancel = Task.Run(cts.Cancel);
            await Task.WhenAll(release, cancel);

            Assert.True(await TestUtil.CompletesWithin(waiter, s_generous));
            if (waiter.IsCanceled)
            {
                canceled++;
            }
            else
            {
                var r = await waiter;
                Assert.True(r.IsAcquired);
                Assert.True(l.IsHeld(key));
                acquired++;
                r.Dispose();
            }

            Assert.Equal(0, l.Count);
        }

        Assert.Equal(Rounds, acquired + canceled);
    }

    /// <summary>A time provider whose <c>CreateTimer</c> always throws.</summary>
    private sealed class ThrowingTimeProvider : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            throw new NotSupportedException("CreateTimer");
    }
}
