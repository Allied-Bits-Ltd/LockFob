// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

extern alias shipped;

using System.Reflection;
using LockFob.Internal;

// These tests choose their tokens deliberately (none, or a specific CTS): passing TestContext's token
// would change which path (armed or not) a wait takes.
#pragma warning disable xUnit1051

namespace LockFob.Tests.Hooks;

/// <summary>
/// Deterministic interleavings of <see cref="AsyncLock"/> forced through the hooked build's
/// <see cref="TestHooks"/>. Every hook action runs synchronously on the thread that hit the hook.
/// </summary>
[Collection(NonParallelHookTests.Name)]
public class AsyncLockInterleavingTests
{
    private const BindingFlags AllDeclared =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    [Fact]
    public async Task CancelBetweenEnqueueAndArm_AbortsOnce_NoLeak()
    {
        var l = new AsyncLock();
        var holder = await l.LockAsync();
        using var cts = new CancellationTokenSource();
        int abortsBefore = AsyncLock.AbortCount;

        Observed<AsyncLock.Releaser> waiter;
        using (var hook = HookScope.On(HookPoint.AfterEnqueue, _ => true, cts.Cancel))
        {
            // Enqueued, then canceled before the token is registered: registering runs the callback
            // synchronously, which aborts the waiter; arming then finds it dequeued and disarms.
            waiter = l.LockAsync(cts.Token).Observe();
            Assert.True(hook.Fired);
        }

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.Equal(1, AsyncLock.AbortCount - abortsBefore);
        Assert.Equal(0, l.QueuedCount);

        Assert.True(l.IsHeld);
        holder.Dispose();
        Assert.False(l.IsHeld);
        Assert.True(l.TryLock(out var again));
        again.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task GrantBetweenEnqueueAndArm_ArmingThreadDisarms()
    {
        var l = new AsyncLock();
        var holder = await l.LockAsync();
        using var cts = new CancellationTokenSource();
        int abortsBefore = AsyncLock.AbortCount;

        Observed<AsyncLock.Releaser> waiter;
        using (var hook = HookScope.On(HookPoint.AfterEnqueue, _ => true, holder.Dispose))
        {
            // Enqueued, then granted (unarmed, so the releaser does not disarm) before the token is
            // registered: the arming thread registers, finds the waiter dequeued and must disarm itself.
            waiter = l.LockAsync(cts.Token).Observe();
            Assert.True(hook.Fired);
        }

        var releaser = await waiter;
        Assert.True(releaser.IsAcquired);
        Assert.True(l.IsHeld);
        Assert.Equal(0, l.QueuedCount);

        // The registration is gone: canceling now must not reach Abort, and the grant stands.
        cts.Cancel();
        Assert.Equal(0, AsyncLock.AbortCount - abortsBefore);
        Assert.True(l.IsHeld);

        releaser.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public async Task CancelDuringComplete_GrantStands()
    {
        var l = new AsyncLock();
        var holder = await l.LockAsync();
        using var cts = new CancellationTokenSource();

        var waiter = l.LockAsync(cts.Token).Observe();
        Assert.False(waiter.IsCompleted);
        Assert.Equal(1, l.QueuedCount);
        int abortsBefore = AsyncLock.AbortCount;

        using (var hook = HookScope.On(HookPoint.BeforeComplete, _ => true, cts.Cancel))
        {
            // The release has already dequeued the (armed) waiter when the token is canceled: the
            // cancellation callback still runs (Abort is entered once), finds it gone and does nothing, and
            // the grant is delivered.
            holder.Dispose();
            Assert.True(hook.Fired);
        }

        Assert.Equal(1, AsyncLock.AbortCount - abortsBefore);

        var releaser = await waiter;
        Assert.True(releaser.IsAcquired);
        Assert.True(l.IsHeld);
        Assert.Equal(0, l.QueuedCount);

        releaser.Dispose();
        Assert.False(l.IsHeld);
    }

    [Fact]
    public void Hooks_AbsentFromShippedAssembly()
    {
        var shippedAssembly = typeof(shipped::LockFob.AsyncLock).Assembly;
        var hookedAssembly = typeof(AsyncLock).Assembly;
        Assert.NotSame(hookedAssembly, shippedAssembly);
        Assert.Equal("LockFob", shippedAssembly.GetName().Name);

        // The shipped build may drop the hooks type or its Hit method entirely (e.g. trimmed); that is the
        // strongest form of "absent". Only when they are present do the field and call-site checks apply.
        var shippedHooks = shippedAssembly.GetType("LockFob.Internal.TestHooks", throwOnError: false);
        if (shippedHooks is not null)
        {
            Assert.Null(shippedHooks.GetField("Handler", AllDeclared));
            var shippedHit = shippedHooks.GetMethod("Hit", AllDeclared);
            if (shippedHit is not null)
            {
                Assert.Empty(CallSitesOf(shippedAssembly, shippedHit));
            }
        }

        // Positive control: the same checks see the hooks in the hooked build, so the scan itself works.
        var hookedHooks = typeof(TestHooks);
        Assert.NotNull(hookedHooks.GetField("Handler", AllDeclared));
        Assert.NotEmpty(CallSitesOf(hookedAssembly, hookedHooks.GetMethod("Hit", AllDeclared)!));
    }

    /// <summary>
    /// Methods in <paramref name="assembly"/> whose IL contains <c>call <paramref name="target"/></c>
    /// (opcode 0x28 followed by the target's MethodDef token).
    /// </summary>
    private static List<string> CallSitesOf(Assembly assembly, MethodInfo target)
    {
        byte[] pattern = [0x28, .. BitConverter.GetBytes(target.MetadataToken)];
        var hits = new List<string>();
        foreach (var type in assembly.GetTypes())
        {
            foreach (var method in type.GetMethods(AllDeclared).Cast<MethodBase>().Concat(type.GetConstructors(AllDeclared)))
            {
                byte[]? il = method.GetMethodBody()?.GetILAsByteArray();
                if (il is not null && il.AsSpan().IndexOf(pattern) >= 0)
                {
                    hits.Add($"{type.FullName}.{method.Name}");
                }
            }
        }

        return hits;
    }
}
