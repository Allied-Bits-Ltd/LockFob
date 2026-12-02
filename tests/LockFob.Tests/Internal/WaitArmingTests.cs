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
}
