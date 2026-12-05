// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using Microsoft.Extensions.Time.Testing;

// These tests choose their tokens deliberately (none, or a specific CTS): passing TestContext's token
// would change which path (armed or not) a wait takes.
#pragma warning disable xUnit1051

namespace LockFob.Tests;

public class AsyncLockCancellationTests
{
    private static readonly TimeSpan s_generous = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task LockAsync_Timeout_ThrowsTimeoutException()
    {
        var time = new HookedTimeProvider();
        var l = new AsyncLock(time);
        var holder = await l.LockAsync();

        var waiter = l.LockAsync(TimeSpan.FromSeconds(1)).Observe();
        Assert.False(waiter.IsCompleted);
        Assert.Equal(1, l.QueuedCount);

        time.Inner.Advance(TimeSpan.FromSeconds(1));

        await Assert.ThrowsAsync<TimeoutException>(() => waiter);
        Assert.Equal(0, l.QueuedCount);
        Assert.Equal(1, time.TimersCreated);
        Assert.Equal(1, time.TimerDisposeCalls);
        Assert.True(l.IsHeld);
        holder.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task TryLockAsync_Timeout_ReturnsUnacquired()
    {
        var time = new FakeTimeProvider();
        var l = new AsyncLock(time);
        var holder = await l.LockAsync();

        var waiter = l.TryLockAsync(TimeSpan.FromSeconds(1)).Observe();
        Assert.False(waiter.IsCompleted);

        time.Advance(TimeSpan.FromSeconds(1));

        var r = await waiter;
        Assert.False(r.IsAcquired);
        Assert.Equal(0, l.QueuedCount);
        holder.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task TryLockAsync_GrantedBeforeTimeout_ReturnsAcquired()
    {
        var time = new HookedTimeProvider();
        var l = new AsyncLock(time);
        var holder = await l.LockAsync();

        var waiter = l.TryLockAsync(TimeSpan.FromSeconds(1)).Observe();
        holder.Dispose();

        var r = await waiter;
        Assert.True(r.IsAcquired);
        Assert.Equal(1, time.TimersCreated);
        Assert.Equal(1, time.TimerDisposeCalls);

        // The timer was disarmed on hand-off: firing time later changes nothing.
        time.Inner.Advance(TimeSpan.FromSeconds(5));
        Assert.True(l.IsHeld);
        r.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task ZeroTimeout_WhenHeld_FailsImmediately_NoTimer()
    {
        var time = new HookedTimeProvider();
        var l = new AsyncLock(time);
        var holder = await l.LockAsync();

        var tryTask = l.TryLockAsync(TimeSpan.Zero);
        Assert.True(tryTask.IsCompletedSuccessfully);
        Assert.False((await tryTask).IsAcquired);

        var lockTask = l.LockAsync(TimeSpan.Zero);
        Assert.True(lockTask.IsCompleted);
        await Assert.ThrowsAsync<TimeoutException>(async () => await lockTask);

        Assert.Equal(0, time.TimersCreated);
        Assert.Equal(0, l.QueuedCount);
        holder.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task ZeroTimeout_WhenFree_Acquires()
    {
        var time = new HookedTimeProvider();
        var l = new AsyncLock(time);

        var t = l.LockAsync(TimeSpan.Zero);
        Assert.True(t.IsCompletedSuccessfully);
        var r = await t;
        Assert.True(r.IsAcquired);
        r.Dispose();

        var t2 = l.TryLockAsync(TimeSpan.Zero);
        Assert.True(t2.IsCompletedSuccessfully);
        var r2 = await t2;
        Assert.True(r2.IsAcquired);
        r2.Dispose();

        Assert.Equal(0, time.TimersCreated);
        Assert.False(l.IsHeld);
    }

    [Fact]
    public void LockAsync_InvalidTimeout_ThrowsWithoutStateChange()
    {
        var time = new HookedTimeProvider();
        var l = new AsyncLock(time);
        TimeSpan[] invalid =
        [
            TimeSpan.FromMilliseconds(-2),
            TimeSpan.MinValue,
            TimeSpan.FromMilliseconds(0xFFFFFFFF),
            TimeSpan.MaxValue,
        ];

        foreach (var timeout in invalid)
        {
            var ex1 = Assert.Throws<ArgumentOutOfRangeException>(() => { _ = l.LockAsync(timeout).Observe(); });
            Assert.Equal("timeout", ex1.ParamName);
            var ex2 = Assert.Throws<ArgumentOutOfRangeException>(() => { _ = l.TryLockAsync(timeout).Observe(); });
            Assert.Equal("timeout", ex2.ParamName);

            // Validation precedes the cancellation check.
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            Assert.Throws<ArgumentOutOfRangeException>(() => { _ = l.LockAsync(timeout, cts.Token).Observe(); });

            Assert.False(l.IsHeld);
            Assert.Equal(0, l.QueuedCount);
        }

        Assert.Equal(0, time.TimersCreated);
        Assert.True(l.TryLock(out var r));
        r.Dispose();
    }

    [Fact]
    public async Task ValidTimeoutBoundaries_AreAccepted()
    {
        var l = new AsyncLock(new FakeTimeProvider());

        var r1 = await l.LockAsync(Timeout.InfiniteTimeSpan);
        r1.Dispose();
        var r2 = await l.LockAsync(TimeSpan.FromMilliseconds(0xFFFFFFFE));
        r2.Dispose();

        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task PreCancelledToken_WithTimeout_Throws_EvenWhenFree()
    {
        var l = new AsyncLock(new FakeTimeProvider());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await l.LockAsync(TimeSpan.FromSeconds(1), cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await l.TryLockAsync(TimeSpan.Zero, cts.Token));

        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task Cancel_WhileQueued_ThrowsOce_WithCallersToken()
    {
        var l = new AsyncLock();
        var holder = await l.LockAsync();
        using var cts = new CancellationTokenSource();

        var waiter = l.LockAsync(cts.Token).Observe();
        Assert.Equal(1, l.QueuedCount);
        cts.Cancel();

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.Equal(0, l.QueuedCount);
        holder.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task Cancel_WhileQueuedWithTimeout_ThrowsOce_AndDisarmsTimer()
    {
        var time = new HookedTimeProvider();
        var l = new AsyncLock(time);
        var holder = await l.LockAsync();
        using var cts = new CancellationTokenSource();

        var waiter = l.TryLockAsync(TimeSpan.FromSeconds(1), cts.Token).Observe();
        cts.Cancel();

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.Equal(1, time.TimersCreated);
        Assert.Equal(1, time.TimerDisposeCalls);
        time.Inner.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, l.QueuedCount);
        holder.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task F3_CancelHead_NextWaiterGrantedOnRelease()
    {
        var l = new AsyncLock();
        var holder = await l.LockAsync();
        using var cts1 = new CancellationTokenSource();
        var w1 = l.LockAsync(cts1.Token).Observe();
        var w2 = l.LockAsync().Observe();

        cts1.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => w1);

        holder.Dispose();

        Assert.True(await TestUtil.CompletesWithin(w2, s_generous));
        var r2 = await w2;
        Assert.True(r2.IsAcquired);
        Assert.True(l.IsHeld);
        r2.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task F4_CancelledWaiterNeverAwaited_IsRemovedEagerly()
    {
        var l = new AsyncLock();
        var holder = await l.LockAsync();
        using var cts = new CancellationTokenSource();
        _ = l.LockAsync(cts.Token).Observe();

        Assert.Equal(1, l.QueuedCount);
        cts.Cancel();

        // Removed by the cancellation callback itself, before anyone awaits it or releases the lock.
        Assert.Equal(0, l.QueuedCount);

        holder.Dispose();
        Assert.False(l.IsHeld);
        Assert.True(l.TryLock(out var r));
        r.Dispose();
    }

    [Fact]
    public async Task F6_GrantWinsRace_CallerOwnsLock()
    {
        var l = new AsyncLock();
        var holder = await l.LockAsync();
        using var cts = new CancellationTokenSource();
        var waiter = l.LockAsync(cts.Token).Observe();

        holder.Dispose();
        cts.Cancel();

        Assert.True(await TestUtil.CompletesWithin(waiter, s_generous));
        var r = await waiter;
        Assert.True(r.IsAcquired);
        Assert.True(l.IsHeld);
        r.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task F5_CancelVsGrantStorm()
    {
        const int Iterations = 20_000;
        int seed = Environment.TickCount;
        var rng = new Random(seed);
        int acquired = 0, cancelled = 0;

        for (int i = 0; i < Iterations; i++)
        {
            var l = new AsyncLock();
            var holder = await l.LockAsync();
            using var cts = new CancellationTokenSource();
            var waiter = l.LockAsync(cts.Token).Observe();
            int spin = rng.Next(0, 64);
            bool releaseFirst = rng.Next(2) == 0;

            Task a, b;
            if (releaseFirst)
            {
                a = Task.Run(() => holder.Dispose());
                b = Task.Run(() => { Thread.SpinWait(spin); cts.Cancel(); });
            }
            else
            {
                a = Task.Run(() => { Thread.SpinWait(spin); cts.Cancel(); });
                b = Task.Run(() => holder.Dispose());
            }

            var all = Task.WhenAll(a, b, waiter.Task.ContinueWith(static _ => { }, TaskScheduler.Default));
            Assert.True(await TestUtil.CompletesWithin(all, s_generous), $"Hang: seed={seed} iteration={i}");

            if (waiter.Status == TaskStatus.RanToCompletion)
            {
                var r = await waiter;
                Assert.True(r.IsAcquired, $"seed={seed} iteration={i}");
                r.Dispose();
                acquired++;
            }
            else
            {
                Assert.True(waiter.IsCanceled, $"Unexpected {waiter.Status}: seed={seed} iteration={i}");
                cancelled++;
            }

            Assert.False(l.IsHeld, $"Still held: seed={seed} iteration={i}");
            Assert.Equal(0, l.QueuedCount);
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"seed={seed} acquired={acquired} cancelled={cancelled}");

        // Both outcomes must have occurred, or the race was never actually exercised.
        Assert.True(acquired > 0, $"No grant won: seed={seed} cancelled={cancelled}");
        Assert.True(cancelled > 0, $"No cancellation won: seed={seed} acquired={acquired}");
    }

    [Fact]
    public async Task TimeoutVsGrant_ExactlyOneOutcome()
    {
        const int Iterations = 5_000;
        int seed = Environment.TickCount;
        var rng = new Random(seed);
        int acquired = 0, timedOut = 0;

        for (int i = 0; i < Iterations; i++)
        {
            var time = new FakeTimeProvider();
            var l = new AsyncLock(time);
            var holder = await l.LockAsync();
            var waiter = l.LockAsync(TimeSpan.FromSeconds(1)).Observe();
            int spin = rng.Next(0, 64);
            bool releaseFirst = rng.Next(2) == 0;

            Task a, b;
            if (releaseFirst)
            {
                a = Task.Run(() => holder.Dispose());
                b = Task.Run(() => { Thread.SpinWait(spin); time.Advance(TimeSpan.FromSeconds(1)); });
            }
            else
            {
                a = Task.Run(() => { Thread.SpinWait(spin); time.Advance(TimeSpan.FromSeconds(1)); });
                b = Task.Run(() => holder.Dispose());
            }

            var all = Task.WhenAll(a, b, waiter.Task.ContinueWith(static _ => { }, TaskScheduler.Default));
            Assert.True(await TestUtil.CompletesWithin(all, s_generous), $"Hang: seed={seed} iteration={i}");

            if (waiter.Status == TaskStatus.RanToCompletion)
            {
                var r = await waiter;
                Assert.True(r.IsAcquired, $"seed={seed} iteration={i}");
                r.Dispose();
                acquired++;
            }
            else
            {
                Assert.True(waiter.IsFaulted, $"Unexpected {waiter.Status}: seed={seed} iteration={i}");
                Assert.IsType<TimeoutException>(waiter.Exception!.InnerException);
                timedOut++;
            }

            Assert.False(l.IsHeld, $"Still held: seed={seed} iteration={i}");
            Assert.Equal(0, l.QueuedCount);
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"seed={seed} acquired={acquired} timedOut={timedOut}");

        // Both outcomes must have occurred, or the race was never actually exercised.
        Assert.True(acquired > 0, $"No grant won: seed={seed} timedOut={timedOut}");
        Assert.True(timedOut > 0, $"No timeout won: seed={seed} acquired={acquired}");
    }

    [Fact]
    public async Task MassCancellation_LeavesNoWaiters()
    {
        const int Count = 100_000;
        var l = new AsyncLock();
        var holder = await l.LockAsync();
        using var cts = new CancellationTokenSource();

        var tasks = new Task<AsyncLock.Releaser>[Count];
        for (int i = 0; i < Count; i++)
        {
            tasks[i] = l.LockAsync(cts.Token).Observe();
        }

        Assert.Equal(Count, l.QueuedCount);
        cts.Cancel();

        Assert.True(await TestUtil.CompletesWithin(Task.WhenAll(tasks).ContinueWith(static _ => { }, TaskScheduler.Default), s_generous));
        Assert.All(tasks, t => Assert.True(t.IsCanceled));
        Assert.Equal(0, l.QueuedCount);

        holder.Dispose();
        Assert.True(l.TryLock(out var r));
        r.Dispose();
    }

    [Fact]
    public async Task F8_AbandonedAcquisition_LeaksLock_Documented()
    {
        var l = new AsyncLock();
        var holder = await l.LockAsync();

        // The caller gives up waiting, but the wait itself is still queued: it gets the lock on release
        // and nobody ever disposes that releaser. This is why native timeouts/cancellation exist.
        var abandoned = l.LockAsync().Observe();
#pragma warning disable CA2027 // The test demonstrates exactly this anti-pattern: racing the wait against a delay.
        var winner = await Task.WhenAny(abandoned, Task.Delay(10));
#pragma warning restore CA2027
        Assert.NotSame(abandoned, winner);

        holder.Dispose();

        Assert.True(l.IsHeld);
        Assert.False(l.TryLock(out _));
        (await abandoned).Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task Release_TimerDisposeThrows_StillHandsOff()
    {
        var time = new HookedTimeProvider { ThrowOnTimerDispose = true };
        var l = new AsyncLock(time);
        var holder = await l.LockAsync();
        var waiter = l.LockAsync(TimeSpan.FromHours(1)).Observe();
        Assert.Equal(1, time.TimersCreated);

        holder.Dispose();

        Assert.True(await TestUtil.CompletesWithin(waiter, s_generous));
        var r = await waiter;
        Assert.True(r.IsAcquired);
        Assert.Equal(1, time.TimerDisposeCalls);
        r.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task Timeout_TimerDisposeThrows_StillTimesOut()
    {
        var time = new HookedTimeProvider { ThrowOnTimerDispose = true };
        var l = new AsyncLock(time);
        var holder = await l.LockAsync();
        var waiter = l.LockAsync(TimeSpan.FromSeconds(1)).Observe();

        time.Inner.Advance(TimeSpan.FromSeconds(1));

        await Assert.ThrowsAsync<TimeoutException>(() => waiter);
        Assert.Equal(0, l.QueuedCount);
        Assert.Equal(1, time.TimerDisposeCalls);
        holder.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task H1_StaleDisposeAfterDirectHandOff_DoesNotReleaseWaiter()
    {
        var l = new AsyncLock();
        var holder = await l.LockAsync();
        var copy = holder;
        var waiter = l.LockAsync().Observe();

        holder.Dispose();
        holder.Dispose();
        copy.Dispose();

        Assert.True(await TestUtil.CompletesWithin(waiter, s_generous));
        var r = await waiter;
        Assert.True(r.IsAcquired);
        Assert.True(l.IsHeld);
        Assert.False(l.TryLock(out _));
        r.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task LockAsync_TimeProviderCreateTimerThrows_PropagatesAndLeavesNoWaiter()
    {
        var time = new HookedTimeProvider { ThrowOnCreateTimer = true };
        var l = new AsyncLock(time);
        var holder = await l.LockAsync();

        Assert.Throws<InvalidOperationException>(() => { _ = l.LockAsync(TimeSpan.FromSeconds(1)).Observe(); });
        Assert.Throws<InvalidOperationException>(() => { _ = l.TryLockAsync(TimeSpan.FromSeconds(1)).Observe(); });

        Assert.Equal(0, l.QueuedCount);
        holder.Dispose();
        Assert.False(l.IsHeld);
        Assert.True(l.TryLock(out var r));
        r.Dispose();
    }

    /// <summary>
    /// Wraps a <see cref="FakeTimeProvider"/>: counts timers and can make <c>CreateTimer</c> or the
    /// timers' <c>Dispose</c> throw.
    /// </summary>
    private sealed class HookedTimeProvider : TimeProvider
    {
        private int _timersCreated;
        private int _timerDisposeCalls;

        internal FakeTimeProvider Inner { get; } = new();

        internal bool ThrowOnCreateTimer { get; set; }

        internal bool ThrowOnTimerDispose { get; set; }

        internal int TimersCreated => Volatile.Read(ref _timersCreated);

        internal int TimerDisposeCalls => Volatile.Read(ref _timerDisposeCalls);

        public override DateTimeOffset GetUtcNow() => Inner.GetUtcNow();

        public override long GetTimestamp() => Inner.GetTimestamp();

        public override long TimestampFrequency => Inner.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (ThrowOnCreateTimer)
            {
                throw new InvalidOperationException("CreateTimer failed (test).");
            }

            Interlocked.Increment(ref _timersCreated);
            return new CountingTimer(Inner.CreateTimer(callback, state, dueTime, period), this);
        }

        /// <summary>Counts <c>Dispose</c> calls; throws from <c>Dispose</c> when the owner says so.</summary>
        private sealed class CountingTimer(ITimer inner, HookedTimeProvider owner) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

            public void Dispose()
            {
                Interlocked.Increment(ref owner._timerDisposeCalls);
                inner.Dispose();
                if (owner.ThrowOnTimerDispose)
                {
                    throw new InvalidOperationException("ITimer.Dispose failed (test).");
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return default;
            }
        }
    }
}
