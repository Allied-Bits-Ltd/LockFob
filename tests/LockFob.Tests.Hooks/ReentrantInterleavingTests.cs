// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.Internal;

// These tests choose their tokens deliberately (none, or a specific CTS): passing TestContext's token
// would change which path (armed or not) a wait takes.
#pragma warning disable xUnit1051

namespace LockFob.Tests.Hooks;

/// <summary>
/// Deterministic interleavings of <see cref="ReentrantAsyncLock"/> forced through the hooked build's
/// <see cref="TestHooks"/>. Every hook action runs synchronously on the thread that hit the hook.
/// </summary>
[Collection(NonParallelHookTests.Name)]
public class ReentrantInterleavingTests
{
    [Fact]
    public async Task DisposeParentWhileChildGrantInFlight()
    {
        var l = new ReentrantAsyncLock();
        var parent = await l.LockAsync();
        var first = await parent.LockNestedAsync();
        var queued = parent.LockNestedAsync().AsTask();
        var stranger = l.LockAsync().AsTask();
        Assert.Equal(1, parent.QueuedCount);

        using (var hook = HookScope.On(HookPoint.BeforeComplete, IsWaiterOf(queued), parent.Dispose))
        {
            // Releasing `first` dequeues `queued` and makes it the parent's active child; before that grant is
            // delivered the parent is disposed, so its release is deferred until the new child is done.
            first.Dispose();
            Assert.True(hook.Fired);
        }

        Assert.True(queued.IsCompletedSuccessfully);
        var child = await queued;
        Assert.True(child.IsActive);
        Assert.False(parent.IsActive);
        Assert.Throws<ObjectDisposedException>(parent.EnsureActive);
        Assert.True(l.IsHeld);
        Assert.False(stranger.IsCompleted);
        Assert.Equal(1, l.QueuedCount);

        // The stranger is completed synchronously by the cascading release.
        child.Dispose();

        Assert.True(stranger.IsCompletedSuccessfully);
        var s = await stranger;
        Assert.True(s.IsActive);
        Assert.Equal(0, l.QueuedCount);
        s.Dispose();
        Assert.False(l.IsHeld);
    }

    private static Func<object?, bool> IsWaiterOf<T>(Task<T> task) =>
        subject => subject is TaskCompletionSource<T> tcs && ReferenceEquals(tcs.Task, task);
}
