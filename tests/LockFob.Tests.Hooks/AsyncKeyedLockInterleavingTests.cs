// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.Internal;

// These tests choose their tokens deliberately (none, or a specific CTS): passing TestContext's token
// would change which path (armed or not) a wait takes.
#pragma warning disable xUnit1051

namespace LockFob.Tests.Hooks;

/// <summary>
/// Deterministic interleavings of <see cref="AsyncKeyedLock{TKey}"/> forced through the hooked build's
/// <see cref="TestHooks"/>. Every hook action runs synchronously on the thread that hit the hook.
/// </summary>
[Collection(NonParallelHookTests.Name)]
public class AsyncKeyedLockInterleavingTests
{
    [Fact]
    public async Task K1_JoinRetiringEntry_RetriesOnFreshEntry()
    {
        var l = new AsyncKeyedLock<string>();
        var holder = await l.LockAsync("k");
        AsyncKeyedLock<string>.Entry? joined = null;

        ValueTask<AsyncKeyedLock<string>.Releaser> joiner;
        using (var hook = HookScope.On(
            HookPoint.KeyedAfterLookup,
            subject =>
            {
                joined = (AsyncKeyedLock<string>.Entry)subject!;
                return true;
            },
            holder.Dispose))
        {
            // The joiner has looked up the live entry but not yet locked it; the holder releases, which retires
            // the entry and removes it. The joiner must see it retired, and retry on a fresh entry.
            joiner = l.LockAsync("k", TimeSpan.FromMinutes(5));
            Assert.True(hook.Fired);
        }

        Assert.NotNull(joined);
        Assert.True(joined!.Retired);
        Assert.Equal(0, joined.RefCount);

        Assert.True(joiner.IsCompletedSuccessfully);
        var r = await joiner;
        Assert.True(r.IsAcquired);
        Assert.True(l.IsHeld("k"));
        Assert.Equal(1, l.Count);
        var entryAfterAcquire = l.PeekEntryForTesting("k");
        Assert.NotNull(entryAfterAcquire);
        Assert.NotSame(joined, entryAfterAcquire);

        r.Dispose();
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task K4_RemoveExact_DoesNotEvictNewEntry()
    {
        var l = new AsyncKeyedLock<string>();
        var holder = await l.LockAsync("k");
        AsyncKeyedLock<string>.Releaser newHolder = default;

        using (var hook = HookScope.On(
            HookPoint.KeyedBeforeRemove,
            _ => true,
            () =>
            {
                // The old entry is retired but still mapped. This acquisition finds it retired, helps remove it,
                // and acquires the key on a new entry, all before the releasing thread removes the old one.
                var t = l.LockAsync("k");
                Assert.True(t.IsCompletedSuccessfully);
                newHolder = t.Result;
            }))
        {
            holder.Dispose();
            Assert.True(hook.Fired);
        }

        Assert.True(newHolder.IsAcquired);

        // The releasing thread's removal targeted the old entry only: the new one is still mapped and held.
        Assert.True(l.IsHeld("k"));
        Assert.Equal(1, l.Count);
        Assert.False(l.TryLock("k", out _));

        newHolder.Dispose();
        Assert.False(l.IsHeld("k"));
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task CancelBetweenEnqueueAndArm_ExitsReference()
    {
        var l = new AsyncKeyedLock<string>();
        var holder = await l.LockAsync("k");
        using var cts = new CancellationTokenSource();

        Task<AsyncKeyedLock<string>.Releaser> waiter;
        using (var hook = HookScope.On(HookPoint.AfterEnqueue, _ => true, cts.Cancel))
        {
            // Enqueued, then canceled before the token is registered: registering runs the callback
            // synchronously, which aborts the waiter and gives back its reference.
            waiter = l.LockAsync("k", TimeSpan.FromMinutes(5), cts.Token).Observe();
            Assert.True(hook.Fired);
        }

        var oce = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
        Assert.Equal(cts.Token, oce.CancellationToken);
        Assert.True(l.IsHeld("k"));
        Assert.Equal(1, l.Count);

        holder.Dispose();
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task AbortExitsReferenceBeforeCompletingWaiter()
    {
        var l = new AsyncKeyedLock<string>();
        AsyncKeyedLock<string>.Entry? entry = null;
        AsyncKeyedLock<string>.Releaser holder;
        using (HookScope.On(
            HookPoint.KeyedAfterLookup,
            subject =>
            {
                entry = (AsyncKeyedLock<string>.Entry)subject!;
                return true;
            },
            static () => { }))
        {
            holder = await l.LockAsync("k");
        }

        using var cts = new CancellationTokenSource();
        var waiter = l.LockAsync("k", cts.Token).Observe();
        Assert.Equal(2, Volatile.Read(ref entry!.RefCount));
        int refCountAtComplete = -1;
        bool completedAtHook = true;

        using (var hook = HookScope.On(
            HookPoint.BeforeAbortComplete,
            _ => true,
            () =>
            {
                refCountAtComplete = Volatile.Read(ref entry.RefCount);
                completedAtHook = waiter.IsCompleted;

                // The holder now leaves too: its release retires and removes the entry, still before the
                // canceled waiter is completed.
                holder.Dispose();
            }))
        {
            cts.Cancel();
            Assert.True(hook.Fired);
        }

        // The waiter's reference was given back before it was completed.
        Assert.False(completedAtHook);
        Assert.Equal(1, refCountAtComplete);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
        Assert.True(entry.Retired);
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public async Task CancelDuringGrant_GrantStands()
    {
        var l = new AsyncKeyedLock<string>();
        var holder = await l.LockAsync("k");
        using var cts = new CancellationTokenSource();
        var waiter = l.LockAsync("k", TimeSpan.FromMinutes(5), cts.Token).Observe();

        using (var hook = HookScope.On(HookPoint.BeforeComplete, _ => true, cts.Cancel))
        {
            // The release has already dequeued the armed waiter when the token is canceled: the callback finds
            // it gone, and the grant (with the waiter's reference carried over) is delivered.
            holder.Dispose();
            Assert.True(hook.Fired);
        }

        var r = await waiter;
        Assert.True(r.IsAcquired);
        Assert.True(l.IsHeld("k"));
        Assert.Equal(1, l.Count);

        r.Dispose();
        Assert.Equal(0, l.Count);
    }
}
