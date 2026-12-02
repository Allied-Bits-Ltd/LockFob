// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.Internal;
using Microsoft.Extensions.Time.Testing;

namespace LockFob.Tests.Internal;

public class WaitArmingTests
{
    private static (TestOwner Owner, TestWaiter Waiter) Enqueued()
    {
        var owner = new TestOwner();
        var w = new TestWaiter(owner);
        lock (owner.Lock)
        {
            owner.Queue.Enqueue(w);
        }

        return (owner, w);
    }

    [Fact]
    public void Arm_AfterRemoval_DisarmsItself()
    {
        var (owner, w) = Enqueued();
        lock (owner.Lock)
        {
            Assert.True(owner.Queue.Remove(w));
        }

        using var cts = new CancellationTokenSource();
        var time = new FakeTimeProvider();
        WaitArming.Arm(w, owner.Lock, cts.Token, TimeSpan.FromSeconds(1), time);

        Assert.False(w.Armed);
        cts.Cancel();
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(0, w.AbortCount);
    }

    [Fact]
    public void Arm_WhileQueued_SetsArmed()
    {
        var (owner, w) = Enqueued();
        using var cts = new CancellationTokenSource();

        WaitArming.Arm(w, owner.Lock, cts.Token, Timeout.InfiniteTimeSpan, TimeProvider.System);

        Assert.True(w.Armed);
        Assert.True(w.IsQueued);
        Assert.Equal(cts.Token, w.Token);
        Assert.Equal(0, w.AbortCount);
    }

    [Fact]
    public async Task Timer_Fires_CallsAbortTimedOut()
    {
        var (owner, w) = Enqueued();
        var time = new FakeTimeProvider();
        var timeout = TimeSpan.FromSeconds(5);

        WaitArming.Arm(w, owner.Lock, CancellationToken.None, timeout, time);
        Assert.True(w.Armed);
        Assert.Equal(0, w.AbortCount);

        time.Advance(timeout);

        Assert.Equal(1, w.AbortCount);
        Assert.Equal(AbortReason.TimedOut, w.LastReason);
        Assert.False(w.IsQueued);
        Assert.Null(w.Timer);
        Assert.Equal(TaskStatus.RanToCompletion, w.Task.Status);
        Assert.Equal(-1, await w.Task);

        time.Advance(timeout);
        Assert.Equal(1, w.AbortCount);
    }

    [Fact]
    public void Cancel_CallsAbortCanceled()
    {
        var (owner, w) = Enqueued();
        using var cts = new CancellationTokenSource();

        WaitArming.Arm(w, owner.Lock, cts.Token, Timeout.InfiniteTimeSpan, TimeProvider.System);
        cts.Cancel();

        Assert.Equal(1, w.AbortCount);
        Assert.Equal(AbortReason.Canceled, w.LastReason);
        Assert.False(w.IsQueued);
        Assert.True(w.Task.IsCanceled);
    }

    [Fact]
    public void PreCancelledDuringArm_AbortRunsOnce()
    {
        var (owner, w) = Enqueued();
        using var cts = new CancellationTokenSource();
        cts.Cancel(); // cancelled between enqueue and Arm

        WaitArming.Arm(w, owner.Lock, cts.Token, Timeout.InfiniteTimeSpan, TimeProvider.System);

        Assert.Equal(1, w.AbortCount);
        Assert.Equal(AbortReason.Canceled, w.LastReason);
        Assert.False(w.Armed);
        Assert.False(w.IsQueued);
        Assert.True(w.Task.IsCanceled);
    }

    [Fact]
    public void TokenAndTimer_BothFire_AbortCompletesOnce_DisarmOnce()
    {
        var (owner, w) = Enqueued();
        using var cts = new CancellationTokenSource();
        var time = new FakeTimeProvider();
        var timeout = TimeSpan.FromSeconds(1);

        // The timer fires first; before its Abort takes the lock, the token is cancelled, so the
        // token callback's Abort runs (and wins removal) while the timer's Abort is in flight.
        w.BeforeLock = reason =>
        {
            if (reason == AbortReason.TimedOut)
            {
                cts.Cancel();
            }
        };

        WaitArming.Arm(w, owner.Lock, cts.Token, timeout, time);
        Assert.True(w.Armed);

        time.Advance(timeout);

        Assert.Equal(2, w.AbortCount);
        Assert.Equal(1, w.DisarmCount);
        Assert.Equal(1, w.CompletionCount);
        Assert.True(w.Task.IsCanceled);
        Assert.False(w.IsQueued);
        Assert.Null(w.Timer);

        time.Advance(timeout);
        Assert.Equal(2, w.AbortCount);
    }

    [Fact]
    public async Task ArmedWaiter_RemovedByGrant_RemoverDisarms()
    {
        var (owner, w) = Enqueued();
        using var cts = new CancellationTokenSource();
        var time = new FakeTimeProvider();
        var timeout = TimeSpan.FromSeconds(1);
        WaitArming.Arm(w, owner.Lock, cts.Token, timeout, time);

        bool armed;
        lock (owner.Lock)
        {
            Assert.Same(w, owner.Queue.Dequeue());
            armed = w.Armed;
        }

        Assert.True(armed);
        WaitArming.Disarm(w, fromCancellationCallback: false);
        Assert.True(w.TrySetResult(1));

        cts.Cancel();
        time.Advance(timeout + timeout);

        Assert.Equal(0, w.AbortCount);
        Assert.Null(w.Timer);
        Assert.Equal(1, await w.Task);
    }

    [Fact]
    public void Arm_CreateTimerThrows_RegistrationDisposed_AndRethrows()
    {
        var (owner, w) = Enqueued();
        using var cts = new CancellationTokenSource();

        var ex = Assert.Throws<InvalidOperationException>(
            () => WaitArming.Arm(w, owner.Lock, cts.Token, TimeSpan.FromSeconds(1), new ThrowingTimeProvider()));
        Assert.Equal(ThrowingTimeProvider.Message, ex.Message);
        Assert.False(w.Armed);
        Assert.Null(w.Timer);

        // Owner's duty after a throwing Arm: remove the (unarmed) waiter itself.
        lock (owner.Lock)
        {
            Assert.True(owner.Queue.Remove(w));
        }

        cts.Cancel();
        Assert.Equal(0, w.AbortCount);
    }

    private sealed class ThrowingTimeProvider : TimeProvider
    {
        internal const string Message = "CreateTimer failed (test).";

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            throw new InvalidOperationException(Message);
    }
}
