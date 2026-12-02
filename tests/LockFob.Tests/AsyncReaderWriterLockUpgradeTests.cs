// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using Microsoft.Extensions.Time.Testing;

// These tests choose their tokens deliberately (none, or a specific CTS): passing TestContext's token
// would change which path (armed or not) a wait takes.
#pragma warning disable xUnit1051

namespace LockFob.Tests;

public class AsyncReaderWriterLockUpgradeTests
{
    private static readonly TimeSpan s_short = TimeSpan.FromMilliseconds(200);

    [Fact]
    public async Task U_CompatibleWithReaders_SecondUWaits()
    {
        var l = new AsyncReaderWriterLock();
        var u1 = await l.UpgradeableReadLockAsync();
        Assert.True(u1.IsAcquired);
        Assert.True(l.IsUpgradeableReadHeld);
        Assert.True(l.IsReadHeld);
        Assert.Equal(1, l.CurrentReadCount);

        // Readers coexist with the U holder; the U holder counts as exactly one reader.
        Assert.True(l.TryReadLock(out var r1));
        var r2 = await l.ReadLockAsync();
        Assert.Equal(3, l.CurrentReadCount);

        // A second U and a writer are incompatible.
        Assert.False(l.TryUpgradeableReadLock(out var none));
        Assert.False(none.IsAcquired);
        Assert.False(l.TryWriteLock(out _));
        var u2 = l.UpgradeableReadLockAsync().AsTask();
        Assert.False(await TestUtil.CompletesWithin(u2, s_short));
        Assert.Equal(1, l.QueuedCount);

        // Readers do not unblock the second U; releasing the first does.
        r1.Dispose();
        r2.Dispose();
        Assert.False(u2.IsCompleted);
        u1.Dispose();
        Assert.Equal(TaskStatus.RanToCompletion, u2.Status);
        var u2Releaser = await u2;
        Assert.True(l.IsUpgradeableReadHeld);
        Assert.Equal(1, l.CurrentReadCount);
        u2Releaser.Dispose();
        Assert.False(l.IsUpgradeableReadHeld);
        Assert.False(l.IsReadHeld);
        Assert.True(l.TryWriteLock(out var w));
        w.Dispose();
    }

    [Fact]
    public async Task Upgrade_WaitsForOtherReaders_ThenAtomic()
    {
        var l = new AsyncReaderWriterLock();
        int writersInside = 0;
        int writersEntered = 0;

        var u = await l.UpgradeableReadLockAsync();
        var r1 = await l.ReadLockAsync();

        // A writer queued before the upgrade request: the oracle counts every plain writer that gets in.
        var writer = Task.Run(async () =>
        {
            using var wr = await l.WriteLockAsync();
            Interlocked.Increment(ref writersEntered);
            Interlocked.Increment(ref writersInside);
            Interlocked.Decrement(ref writersInside);
        });
        Assert.True(await TestUtil.BecomesTrueWithin(() => l.QueuedCount == 1, TimeSpan.FromSeconds(30)));

        var upgrade = u.UpgradeAsync().AsTask();
        Assert.False(await TestUtil.CompletesWithin(upgrade, s_short));

        // While pending, the U holder keeps its read access.
        Assert.True(l.IsUpgradeableReadHeld);
        Assert.Equal(2, l.CurrentReadCount);
        Assert.False(l.IsWriteHeld);

        r1.Dispose();
        Assert.Equal(TaskStatus.RanToCompletion, upgrade.Status);
        var w = await upgrade;
        Assert.True(w.IsAcquired);
        Assert.True(l.IsWriteHeld);
        Assert.Equal(0, Volatile.Read(ref writersEntered));
        Assert.Equal(0, l.CurrentReadCount);

        // Returning to U still excludes the writer; only releasing U lets it in.
        w.Dispose();
        Assert.False(l.IsWriteHeld);
        Assert.True(l.IsUpgradeableReadHeld);
        Assert.False(await TestUtil.CompletesWithin(writer, s_short));
        Assert.Equal(0, Volatile.Read(ref writersEntered));

        u.Dispose();
        Assert.True(await TestUtil.CompletesWithin(writer, TimeSpan.FromSeconds(30)));
        await writer;
        Assert.Equal(1, Volatile.Read(ref writersEntered));
        Assert.Equal(0, Volatile.Read(ref writersInside));
    }

    [Fact]
    public async Task Upgrade_FastPath_WhenOnlyReader_IgnoresQueue()
    {
        var l = new AsyncReaderWriterLock();
        var u = await l.UpgradeableReadLockAsync();
        var queuedWriter = l.WriteLockAsync().AsTask();

        // The U holder is the only reader: the upgrade completes synchronously, ahead of the queued writer.
        var upgrade = u.UpgradeAsync();
        Assert.True(upgrade.IsCompletedSuccessfully);
        var w = await upgrade;
        Assert.True(l.IsWriteHeld);
        Assert.False(queuedWriter.IsCompleted);

        Assert.Throws<InvalidOperationException>(() => u.TryUpgrade(out _));
        w.Dispose();
        Assert.True(u.TryUpgrade(out var w2));
        Assert.True(w2.IsAcquired);
        w2.Dispose();

        u.Dispose();
        (await queuedWriter).Dispose();
    }

    [Fact]
    public async Task PendingUpgrade_BlocksNewReaders_RanksAheadOfQueuedWriter()
    {
        var l = new AsyncReaderWriterLock();
        var u = await l.UpgradeableReadLockAsync();
        var r1 = await l.ReadLockAsync();
        var queuedWriter = l.WriteLockAsync().AsTask();

        var upgrade = u.UpgradeAsync().AsTask();
        Assert.False(upgrade.IsCompleted);

        // New requests queue even if they would be compatible with the holders.
        Assert.False(l.TryReadLock(out _));
        var lateReader = l.ReadLockAsync().AsTask();
        var lateU = l.UpgradeableReadLockAsync().AsTask();
        Assert.Equal(3, l.QueuedCount);

        // The pending upgrade ranks ahead of the queued writer.
        r1.Dispose();
        Assert.Equal(TaskStatus.RanToCompletion, upgrade.Status);
        Assert.False(queuedWriter.IsCompleted);
        Assert.False(lateReader.IsCompleted);

        var w = await upgrade;
        w.Dispose();

        // Back in U: the writer at the head is incompatible with U, so nothing behind it moves either.
        Assert.False(queuedWriter.IsCompleted);
        Assert.False(lateReader.IsCompleted);
        u.Dispose();

        Assert.Equal(TaskStatus.RanToCompletion, queuedWriter.Status);
        (await queuedWriter).Dispose();
        Assert.Equal(TaskStatus.RanToCompletion, lateReader.Status);
        Assert.Equal(TaskStatus.RanToCompletion, lateU.Status);
        (await lateReader).Dispose();
        (await lateU).Dispose();
        Assert.Equal(0, l.QueuedCount);
        Assert.False(l.IsReadHeld);
    }

    [Fact]
    public async Task PendingUpgrade_EmptyQueue_CompatibleReaderStillQueues()
    {
        var l = new AsyncReaderWriterLock();
        var u = await l.UpgradeableReadLockAsync();
        var r1 = await l.ReadLockAsync();
        var upgrade = u.UpgradeAsync().AsTask();
        Assert.Equal(0, l.QueuedCount);

        // No one is queued and a reader would be compatible with the holders, but the pending upgrade blocks it.
        Assert.False(l.TryReadLock(out _));
        var lateReader = l.ReadLockAsync();
        Assert.False(lateReader.IsCompleted);
        Assert.Equal(1, l.QueuedCount);

        r1.Dispose();
        var w = await upgrade;
        Assert.False(lateReader.IsCompleted);
        w.Dispose();
        (await lateReader).Dispose();
        u.Dispose();
        Assert.False(l.IsReadHeld);
    }

    [Fact]
    public async Task Upgrade_WriteDispose_ReturnsToU_CanUpgradeAgain()
    {
        var l = new AsyncReaderWriterLock();
        var u = await l.UpgradeableReadLockAsync();

        var w1 = await u.UpgradeAsync();
        Assert.True(l.IsWriteHeld);
        Assert.True(l.IsUpgradeableReadHeld);
        w1.Dispose();
        Assert.False(l.IsWriteHeld);
        Assert.True(l.IsUpgradeableReadHeld);
        Assert.Equal(1, l.CurrentReadCount);

        // Readers may join again while back in U.
        var r = await l.ReadLockAsync();
        var w2Task = u.UpgradeAsync().AsTask();
        Assert.False(w2Task.IsCompleted);
        r.Dispose();
        var w2 = await w2Task;
        Assert.True(l.IsWriteHeld);

        // The first write releaser is stale: disposing it again does not release the second upgrade.
        w1.Dispose();
        Assert.True(l.IsWriteHeld);

        w2.Dispose();
        u.Dispose();
        Assert.False(l.IsReadHeld);
        Assert.True(l.TryWriteLock(out var w));
        w.Dispose();
    }

    [Fact]
    public async Task SecondUpgradeWhilePending_ThrowsInvalidOperation()
    {
        var l = new AsyncReaderWriterLock();
        var u = await l.UpgradeableReadLockAsync();
        var r = await l.ReadLockAsync();

        var pending = u.UpgradeAsync().AsTask();
        Assert.Throws<InvalidOperationException>(() => { _ = u.UpgradeAsync().AsTask(); });
        Assert.Throws<InvalidOperationException>(() => { _ = u.UpgradeAsync(TimeSpan.FromSeconds(1)).AsTask(); });
        Assert.Throws<InvalidOperationException>(() => { _ = u.TryUpgradeAsync(TimeSpan.Zero).AsTask(); });
        Assert.Throws<InvalidOperationException>(() => u.TryUpgrade(out _));
        Assert.False(pending.IsCompleted);

        r.Dispose();
        var w = await pending;

        // Also while granted.
        Assert.Throws<InvalidOperationException>(() => { _ = u.UpgradeAsync().AsTask(); });
        Assert.Throws<InvalidOperationException>(() => u.TryUpgrade(out _));
        Assert.True(l.IsWriteHeld);

        w.Dispose();
        u.Dispose();
    }

    [Fact]
    public async Task CancelPendingUpgrade_KeepsU_RegrantsQueue()
    {
        var time = new FakeTimeProvider();
        var l = new AsyncReaderWriterLock(time);
        var u = await l.UpgradeableReadLockAsync();
        var r1 = await l.ReadLockAsync();
        using var cts = new CancellationTokenSource();

        var upgrade = u.UpgradeAsync(cts.Token).AsTask();
        var lateReader = l.ReadLockAsync().AsTask();
        Assert.False(lateReader.IsCompleted);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => upgrade);

        // Still U; the reader queued behind the pending upgrade is granted.
        Assert.True(l.IsUpgradeableReadHeld);
        Assert.Equal(TaskStatus.RanToCompletion, lateReader.Status);
        var r2 = await lateReader;
        Assert.Equal(3, l.CurrentReadCount);

        // Timeout: throwing and Try variants.
        var timedOut = u.UpgradeAsync(TimeSpan.FromSeconds(1)).AsTask();
        time.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<TimeoutException>(() => timedOut);
        var tryTimedOut = u.TryUpgradeAsync(TimeSpan.FromSeconds(1)).AsTask();
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False((await tryTimedOut).IsAcquired);
        Assert.True(l.IsUpgradeableReadHeld);

        // Zero timeout fails immediately without becoming pending.
        var zero = u.UpgradeAsync(TimeSpan.Zero);
        Assert.True(zero.IsCompleted);
        await Assert.ThrowsAsync<TimeoutException>(async () => await zero);
        var tryZero = u.TryUpgradeAsync(TimeSpan.Zero);
        Assert.True(tryZero.IsCompletedSuccessfully);
        Assert.False((await tryZero).IsAcquired);
        Assert.False(u.TryUpgrade(out _));

        // Pre-cancelled fails even when the upgrade could proceed; invalid timeout throws first.
        r1.Dispose();
        r2.Dispose();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await u.UpgradeAsync(cancelled.Token));
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => { _ = u.UpgradeAsync(TimeSpan.FromMilliseconds(-2), cancelled.Token).AsTask(); });
        Assert.Equal("timeout", ex.ParamName);
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = u.TryUpgradeAsync(TimeSpan.MaxValue).AsTask(); });
        Assert.False(l.IsWriteHeld);

        // A later upgrade still works.
        Assert.True(u.TryUpgrade(out var w));
        w.Dispose();
        u.Dispose();
        Assert.Equal(0, l.QueuedCount);
    }

    [Fact]
    public async Task DisposeU_WhilePending_UpgradeFailsObjectDisposed_UReleased()
    {
        var l = new AsyncReaderWriterLock();
        var u = await l.UpgradeableReadLockAsync();
        var r = await l.ReadLockAsync();
        var queuedWriter = l.WriteLockAsync().AsTask();

        var upgrade = u.UpgradeAsync(TimeSpan.FromSeconds(30)).AsTask();
        u.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => upgrade);
        Assert.False(l.IsUpgradeableReadHeld);
        Assert.Equal(1, l.CurrentReadCount);

        // Disposing again is a no-op; upgrading through the stale releaser throws.
        u.Dispose();
        Assert.Throws<InvalidOperationException>(() => { _ = u.UpgradeAsync().AsTask(); });

        r.Dispose();
        Assert.Equal(TaskStatus.RanToCompletion, queuedWriter.Status);
        (await queuedWriter).Dispose();
        Assert.Equal(0, l.QueuedCount);
    }

    [Fact]
    public async Task DisposeU_WhileUpgraded_ReleasesBoth_WriteReleaserStale()
    {
        var l = new AsyncReaderWriterLock();
        var u = await l.UpgradeableReadLockAsync();
        var w = await u.UpgradeAsync();
        var queuedReader = l.ReadLockAsync().AsTask();

        u.Dispose();
        Assert.False(l.IsWriteHeld);
        Assert.False(l.IsUpgradeableReadHeld);
        Assert.Equal(TaskStatus.RanToCompletion, queuedReader.Status);
        var r = await queuedReader;

        // The write releaser is stale: disposing it does nothing, downgrading it throws.
        w.Dispose();
        Assert.Equal(1, l.CurrentReadCount);
        Assert.Throws<InvalidOperationException>(() => w.DowngradeToRead());
        r.Dispose();

        // A later writer is not released by the stale releaser.
        var w2 = await l.WriteLockAsync();
        w.Dispose();
        Assert.True(l.IsWriteHeld);
        w2.Dispose();
    }

    [Fact]
    public async Task Downgrade_OnUpgradedWrite_ThrowsInvalidOperation()
    {
        var l = new AsyncReaderWriterLock();
        var u = await l.UpgradeableReadLockAsync();
        var w = await u.UpgradeAsync();

        Assert.Throws<InvalidOperationException>(() => w.DowngradeToRead());

        // State unchanged: still write-held through the upgrade, which returns to U on dispose.
        Assert.True(l.IsWriteHeld);
        Assert.True(l.IsUpgradeableReadHeld);
        w.Dispose();
        Assert.False(l.IsWriteHeld);
        Assert.True(l.IsUpgradeableReadHeld);
        u.Dispose();
        Assert.False(l.IsReadHeld);
    }

    [Fact]
    public async Task UAtHead_BlocksEveryoneBehindIt()
    {
        var l = new AsyncReaderWriterLock();
        var u1 = await l.UpgradeableReadLockAsync();

        // With an empty queue a reader joins the U holder immediately.
        Assert.True(l.TryReadLock(out var r0));

        var u2 = l.UpgradeableReadLockAsync().AsTask();
        var r1 = l.ReadLockAsync().AsTask();
        Assert.False(await TestUtil.CompletesWithin(r1, s_short));
        Assert.False(l.TryReadLock(out _));
        Assert.Equal(2, l.QueuedCount);

        // Releasing a plain reader changes nothing for the strict FIFO.
        r0.Dispose();
        Assert.False(u2.IsCompleted);
        Assert.False(r1.IsCompleted);

        u1.Dispose();
        Assert.Equal(TaskStatus.RanToCompletion, u2.Status);
        Assert.Equal(TaskStatus.RanToCompletion, r1.Status);
        (await r1).Dispose();
        (await u2).Dispose();
        Assert.False(l.IsReadHeld);
    }

    [Fact]
    public async Task UpgradeableReadLock_TimeoutAndCancellation_BehaveAsOtherModes()
    {
        var time = new FakeTimeProvider();
        var l = new AsyncReaderWriterLock(time);
        var w = await l.WriteLockAsync();

        var throwing = l.UpgradeableReadLockAsync(TimeSpan.FromSeconds(1)).AsTask();
        var trying = l.TryUpgradeableReadLockAsync(TimeSpan.FromSeconds(2)).AsTask();
        time.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<TimeoutException>(() => throwing);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False((await trying).IsAcquired);
        Assert.Equal(0, l.QueuedCount);

        var zero = l.UpgradeableReadLockAsync(TimeSpan.Zero);
        Assert.True(zero.IsCompleted);
        await Assert.ThrowsAsync<TimeoutException>(async () => await zero);

        using var cts = new CancellationTokenSource();
        var cancelled = l.UpgradeableReadLockAsync(cts.Token).AsTask();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal(0, l.QueuedCount);

        var granted = l.TryUpgradeableReadLockAsync(TimeSpan.FromSeconds(1)).AsTask();
        w.Dispose();
        var u = await granted;
        Assert.True(u.IsAcquired);
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.True(l.IsUpgradeableReadHeld);
        u.Dispose();

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = l.UpgradeableReadLockAsync(TimeSpan.FromMilliseconds(-2)).AsTask(); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = l.TryUpgradeableReadLockAsync(TimeSpan.MinValue).AsTask(); });
    }

    [Fact]
    public async Task UpgradeCreateTimerThrows_KeepsU_NothingPending()
    {
        var l = new AsyncReaderWriterLock(new ThrowingTimeProvider());
        var u = await l.UpgradeableReadLockAsync();
        var r = await l.ReadLockAsync();

        Assert.Throws<InvalidOperationException>(() => { _ = u.UpgradeAsync(TimeSpan.FromSeconds(1)).AsTask(); });
        Assert.True(l.IsUpgradeableReadHeld);

        // Nothing left pending: a new reader enters, and once alone the U holder can upgrade.
        Assert.True(l.TryReadLock(out var r2));
        r.Dispose();
        r2.Dispose();
        Assert.True(u.TryUpgrade(out var w));
        w.Dispose();
        u.Dispose();
        Assert.False(l.IsReadHeld);
    }

    [Fact]
    public async Task W5_MisuseThrowsDocumentedExceptions()
    {
        var l = new AsyncReaderWriterLock();

        // Default releaser.
        AsyncReaderWriterLock.UpgradeableReadReleaser d = default;
        Assert.False(d.IsAcquired);
        d.Dispose();
        Assert.Throws<InvalidOperationException>(() => { _ = d.UpgradeAsync().AsTask(); });
        Assert.Throws<InvalidOperationException>(() => { _ = d.UpgradeAsync(TimeSpan.FromSeconds(1)).AsTask(); });
        Assert.Throws<InvalidOperationException>(() => { _ = d.TryUpgradeAsync(TimeSpan.FromSeconds(1)).AsTask(); });
        Assert.Throws<InvalidOperationException>(() => d.TryUpgrade(out _));

        // Stale releaser: released, and a new U holder exists; the stale one must not affect it.
        var u1 = await l.UpgradeableReadLockAsync();
        var copy = u1;
        u1.Dispose();
        var u2 = await l.UpgradeableReadLockAsync();
        Assert.Throws<InvalidOperationException>(() => { _ = copy.UpgradeAsync().AsTask(); });
        Assert.Throws<InvalidOperationException>(() => copy.TryUpgrade(out _));
        copy.Dispose();
        Assert.True(l.IsUpgradeableReadHeld);

        // Validation precedes the stale check.
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = copy.UpgradeAsync(TimeSpan.FromMilliseconds(-2)).AsTask(); });

        u2.Dispose();
        Assert.False(l.IsReadHeld);
        Assert.Equal(0, l.QueuedCount);
    }

    [Fact]
    public async Task UpgradeWhileHoldingPlainRead_IsDocumentedDeadlock()
    {
        var l = new AsyncReaderWriterLock();
        var u = await l.UpgradeableReadLockAsync();
        var ownRead = await l.ReadLockAsync();

        // The U holder also holds a plain read lock: the upgrade waits for that read to be released.
        var upgrade = u.UpgradeAsync().AsTask();
        Assert.False(await TestUtil.CompletesWithin(upgrade, s_short));

        ownRead.Dispose();
        (await upgrade).Dispose();
        u.Dispose();
    }

    /// <summary>A time provider whose <c>CreateTimer</c> always throws.</summary>
    private sealed class ThrowingTimeProvider : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            throw new InvalidOperationException("CreateTimer failed (test).");
    }
}
