// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using Scope = LockFob.ReentrantAsyncLock.Scope;

// These tests choose their tokens deliberately (none, or a specific CTS): passing TestContext's token
// would change which path (armed or not) a wait takes.
#pragma warning disable xUnit1051

namespace LockFob.Tests;

/// <summary>Deferred release of <see cref="Scope"/>, disposed-scope checks and documented misuse.</summary>
public class ReentrantAsyncLockReleaseTests
{
    private static readonly TimeSpan s_bound = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_deadlockProbe = TimeSpan.FromMilliseconds(200);

    [Fact]
    public async Task R5_ParentDisposedWhileChildActive_StrangerBlockedUntilChildDisposed()
    {
        var l = new ReentrantAsyncLock();
        var parent = await l.LockAsync();
        var child = await parent.LockNestedAsync();
        var stranger = l.LockAsync().AsTask();

        // Returns immediately; the release is deferred until the child is done.
        parent.Dispose();

        Assert.False(parent.IsActive);
        Assert.True(child.IsActive);
        Assert.True(l.IsHeld);
        Assert.False(stranger.IsCompleted);
        Assert.Equal(1, l.QueuedCount);

        child.Dispose();

        Assert.True(await TestUtil.CompletesWithin(stranger, s_bound));
        var s = await stranger;
        Assert.True(s.IsActive);
        s.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task DeferredRelease_CascadesThroughChain()
    {
        var l = new ReentrantAsyncLock();
        var a = await l.LockAsync();
        var b = await a.LockNestedAsync();
        var c = await b.LockNestedAsync();
        var stranger = l.LockAsync().AsTask();

        a.Dispose();
        Assert.True(l.IsHeld);
        Assert.False(stranger.IsCompleted);

        b.Dispose();
        Assert.True(l.IsHeld);
        Assert.False(stranger.IsCompleted);
        Assert.True(c.IsActive);

        // The leaf's release cascades through both release-requested ancestors to the root.
        c.Dispose();

        Assert.True(await TestUtil.CompletesWithin(stranger, s_bound));
        var s = await stranger;
        Assert.True(s.IsActive);
        Assert.Equal(0, l.QueuedCount);
        s.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task QueuedNestedWaiters_BeforeDispose_StillGrantedInOrder()
    {
        var l = new ReentrantAsyncLock();
        var parent = await l.LockAsync();
        var first = await parent.LockNestedAsync();
        var w1 = parent.LockNestedAsync().AsTask();
        var w2 = parent.LockNestedAsync().AsTask();
        var w3 = parent.LockNestedAsync().AsTask();
        var stranger = l.LockAsync().AsTask();
        Assert.Equal(3, parent.QueuedCount);

        parent.Dispose();

        // Requests made after Dispose are refused; those queued before it are still served.
        Assert.Throws<ObjectDisposedException>(() => { _ = parent.LockNestedAsync().AsTask(); });
        Assert.Equal(3, parent.QueuedCount);

        first.Dispose();
        var s1 = await AssertGrantedAlone(w1, w2, w3, stranger);
        s1.Dispose();
        var s2 = await AssertGrantedAlone(w2, w3, stranger);
        s2.Dispose();
        var s3 = await AssertGrantedAlone(w3, stranger);
        Assert.Equal(0, parent.QueuedCount);
        Assert.True(l.IsHeld);

        s3.Dispose();

        Assert.True(await TestUtil.CompletesWithin(stranger, s_bound));
        (await stranger).Dispose();
        Assert.False(l.IsHeld);

        static async Task<Scope> AssertGrantedAlone(Task<Scope> granted, params Task<Scope>[] stillWaiting)
        {
            Assert.True(await TestUtil.CompletesWithin(granted, s_bound));
            var s = await granted;
            Assert.True(s.IsActive);
            Assert.All(stillWaiting, t => Assert.False(t.IsCompleted));
            return s;
        }
    }

    [Fact]
    public async Task R3_R12_NestedAcquire_AfterDispose_ThrowsObjectDisposed()
    {
        var l = new ReentrantAsyncLock();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Release-requested (child still active) and fully released scopes both refuse nested acquisition.
        var requested = await l.LockAsync();
        var child = await requested.LockNestedAsync();
        requested.Dispose();
        AssertRefusesNested(requested, cts.Token);
        Assert.True(child.IsActive);
        child.Dispose();
        Assert.False(l.IsHeld);

        var released = await l.LockAsync();
        released.Dispose();
        AssertRefusesNested(released, cts.Token);

        // R13: misuse does not poison the instance.
        Assert.False(l.IsHeld);
        Assert.Equal(0, l.QueuedCount);
        Assert.True(l.TryLock(out var s));
        Assert.True(s.TryLockNested(out var c));
        c.Dispose();
        s.Dispose();
        Assert.False(l.IsHeld);

        static void AssertRefusesNested(Scope scope, CancellationToken canceled)
        {
            Assert.Throws<ObjectDisposedException>(() => { _ = scope.LockNestedAsync().AsTask(); });
            Assert.Throws<ObjectDisposedException>(() => { _ = scope.LockNestedAsync(TimeSpan.FromSeconds(1)).AsTask(); });
            Assert.Throws<ObjectDisposedException>(() => { _ = scope.LockNestedAsync(TimeSpan.Zero).AsTask(); });
            Assert.Throws<ObjectDisposedException>(() => { _ = scope.TryLockNestedAsync(TimeSpan.FromSeconds(1)).AsTask(); });
            Assert.Throws<ObjectDisposedException>(() => { _ = scope.TryLockNestedAsync(TimeSpan.Zero).AsTask(); });
            Assert.Throws<ObjectDisposedException>(() => scope.TryLockNested(out _));

            // Order: argument validation, then the disposed check, then the pre-canceled check.
            Assert.Throws<ArgumentOutOfRangeException>(() => { _ = scope.LockNestedAsync(TimeSpan.FromMilliseconds(-2)).AsTask(); });
            Assert.Throws<ArgumentOutOfRangeException>(() => { _ = scope.TryLockNestedAsync(TimeSpan.MaxValue).AsTask(); });
            Assert.Throws<ObjectDisposedException>(() => { _ = scope.LockNestedAsync(canceled).AsTask(); });
            Assert.Throws<ObjectDisposedException>(() => { _ = scope.TryLockNestedAsync(TimeSpan.FromSeconds(1), canceled).AsTask(); });

            Assert.Equal(0, scope.QueuedCount);
            Assert.False(scope.IsActive);
        }
    }

    [Fact]
    public async Task EnsureActive_OnDisposedScope_ThrowsObjectDisposed()
    {
        var l = new ReentrantAsyncLock();

        // Disposed while lent: disposed wins over lent.
        var parent = await l.LockAsync();
        var child = await parent.LockNestedAsync();
        parent.Dispose();
        Assert.Throws<ObjectDisposedException>(parent.EnsureActive);
        child.EnsureActive();
        child.Dispose();
        Assert.Throws<ObjectDisposedException>(child.EnsureActive);
        Assert.Throws<ObjectDisposedException>(parent.EnsureActive);

        // R13.
        Assert.False(l.IsHeld);
        Assert.True(l.TryLock(out var s));
        s.EnsureActive();
        s.Dispose();
    }

    [Fact]
    public async Task Scope_DoubleDispose_NoOp()
    {
        var l = new ReentrantAsyncLock();

        // Double dispose of a scope whose release is deferred.
        var parent = await l.LockAsync();
        var child = await parent.LockNestedAsync();
        var stranger = l.LockAsync().AsTask();
        parent.Dispose();
        parent.Dispose();
        Assert.True(child.IsActive);
        Assert.False(stranger.IsCompleted);

        child.Dispose();
        Assert.True(await TestUtil.CompletesWithin(stranger, s_bound));
        var s = await stranger;

        // Disposing released scopes again must not release the stranger's (or anyone else's) lease.
        var next = l.LockAsync().AsTask();
        child.Dispose();
        parent.Dispose();
        Assert.True(s.IsActive);
        Assert.False(next.IsCompleted);
        Assert.Equal(1, l.QueuedCount);

        s.Dispose();
        s.Dispose();
        Assert.True(await TestUtil.CompletesWithin(next, s_bound));
        var n = await next;
        Assert.True(n.IsActive);
        n.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task AncestorAcquireFromDescendant_IsDocumentedDeadlock()
    {
        var l = new ReentrantAsyncLock();
        var ancestor = await l.LockAsync();
        var current = await ancestor.LockNestedAsync();

        // Code running under `current` acquires through its ancestor: it queues behind `current` itself.
        var t = ancestor.LockNestedAsync().AsTask();
        Assert.False(await TestUtil.CompletesWithin(t, s_deadlockProbe));
        Assert.Equal(1, ancestor.QueuedCount);

        // Once `current` is released the queued request is served (it was a legitimate request on a live scope).
        current.Dispose();
        Assert.True(await TestUtil.CompletesWithin(t, s_bound));
        (await t).Dispose();
        ancestor.Dispose();

        // R13.
        Assert.False(l.IsHeld);
        Assert.True(l.TryLock(out var s));
        s.Dispose();
    }

    [Fact]
    public async Task StrangerAcquireFromScopeHolder_IsDocumentedDeadlock()
    {
        var l = new ReentrantAsyncLock();
        var holder = await l.LockAsync();

        // A scope holder calling LockAsync is a stranger waiting for itself.
        var t = l.LockAsync().AsTask();
        Assert.False(await TestUtil.CompletesWithin(t, s_deadlockProbe));

        holder.Dispose();
        Assert.True(await TestUtil.CompletesWithin(t, s_bound));
        (await t).Dispose();

        // R13.
        Assert.False(l.IsHeld);
        Assert.True(l.TryLock(out var s));
        s.Dispose();
    }
}
