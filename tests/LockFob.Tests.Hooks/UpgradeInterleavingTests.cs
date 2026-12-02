// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.Internal;

// These tests choose their tokens deliberately (none, or a specific CTS): passing TestContext's token
// would change which path (armed or not) a wait takes.
#pragma warning disable xUnit1051

namespace LockFob.Tests.Hooks;

/// <summary>
/// Deterministic interleavings of <see cref="AsyncReaderWriterLock"/> upgrades forced through the hooked
/// build's <see cref="TestHooks"/>. The hook subject of a pending upgrade is its waiter, whose task is the one
/// handed out by <see cref="AsyncReaderWriterLock.UpgradeableReadReleaser.UpgradeAsync(CancellationToken)"/>.
/// </summary>
[Collection(NonParallelHookTests.Name)]
public class UpgradeInterleavingTests
{
    [Fact]
    public async Task UpgradeGrantVsCancel_ExactlyOneOutcome()
    {
        var l = new AsyncReaderWriterLock();
        var u = await l.UpgradeableReadLockAsync();
        var r = await l.ReadLockAsync();
        using var cts = new CancellationTokenSource();

        var upgrade = u.UpgradeAsync(cts.Token).AsTask();
        var lateReader = l.ReadLockAsync().AsTask();
        Assert.False(upgrade.IsCompleted);

        bool writeHeldAtHook = false;
        using (var hook = HookScope.On(
            HookPoint.BeforeComplete,
            IsWaiterOf(upgrade),
            () =>
            {
                // The release made the upgrade the writer under the lock; the cancellation arriving now finds it
                // no longer pending and does nothing.
                writeHeldAtHook = l.IsWriteHeld;
                cts.Cancel();
            }))
        {
            r.Dispose();
            Assert.True(hook.Fired);
        }

        Assert.True(writeHeldAtHook);
        Assert.True(upgrade.IsCompletedSuccessfully);
        var w = await upgrade;
        Assert.True(w.IsAcquired);
        Assert.True(l.IsWriteHeld);
        Assert.False(lateReader.IsCompleted);

        w.Dispose();
        Assert.True(l.IsUpgradeableReadHeld);
        Assert.True(lateReader.IsCompletedSuccessfully);
        (await lateReader).Dispose();
        u.Dispose();
        Assert.False(l.IsReadHeld);
        Assert.Equal(0, l.QueuedCount);
    }

    [Fact]
    public async Task UpgradeCancelVsRelease_CancelWins_KeepsU()
    {
        var l = new AsyncReaderWriterLock();
        var u = await l.UpgradeableReadLockAsync();
        var r = await l.ReadLockAsync();
        using var cts = new CancellationTokenSource();

        var upgrade = u.UpgradeAsync(cts.Token).AsTask();
        var lateReader = l.ReadLockAsync().AsTask();

        bool lateReaderGrantedAtHook = false;
        using (var hook = HookScope.On(
            HookPoint.BeforeAbortComplete,
            IsWaiterOf(upgrade),
            () =>
            {
                // The cancellation cleared the pending upgrade and re-ran the grants (the late reader entered)
                // before completing; the other reader's release arriving now must not grant the upgrade.
                lateReaderGrantedAtHook = l.CurrentReadCount == 3;
                r.Dispose();
            }))
        {
            cts.Cancel();
            Assert.True(hook.Fired);
        }

        Assert.True(lateReaderGrantedAtHook);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => upgrade);
        Assert.False(l.IsWriteHeld);
        Assert.True(l.IsUpgradeableReadHeld);
        (await lateReader).Dispose();

        Assert.True(u.TryUpgrade(out var w));
        w.Dispose();
        u.Dispose();
        Assert.False(l.IsReadHeld);
    }

    [Fact]
    public async Task DisposeUVsGrant_UpgradeGrantedThenUReleased_BothReleased()
    {
        var l = new AsyncReaderWriterLock();
        var u = await l.UpgradeableReadLockAsync();
        var r = await l.ReadLockAsync();

        var upgrade = u.UpgradeAsync().AsTask();
        var queuedWriter = l.WriteLockAsync().AsTask();

        using (var hook = HookScope.On(HookPoint.BeforeComplete, IsWaiterOf(upgrade), u.Dispose))
        {
            // The upgrade is granted under the lock; the U holder is disposed before the grant is delivered:
            // both the write and the U are released, and the delivered write releaser is stale.
            r.Dispose();
            Assert.True(hook.Fired);
        }

        var w = await upgrade;
        Assert.True(w.IsAcquired);
        Assert.False(l.IsUpgradeableReadHeld);
        Assert.True(queuedWriter.IsCompletedSuccessfully);
        var w2 = await queuedWriter;
        w.Dispose();
        Assert.True(l.IsWriteHeld);
        w2.Dispose();
        Assert.False(l.IsWriteHeld);
    }

    private static Func<object?, bool> IsWaiterOf<T>(Task<T> task) =>
        subject => subject is TaskCompletionSource<T> tcs && ReferenceEquals(tcs.Task, task);
}
