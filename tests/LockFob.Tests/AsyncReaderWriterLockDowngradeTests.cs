// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

// These tests choose their tokens deliberately (none, or a specific CTS): passing TestContext's token
// would change which path (armed or not) a wait takes.
#pragma warning disable xUnit1051

namespace LockFob.Tests;

public class AsyncReaderWriterLockDowngradeTests
{
    [Fact]
    public async Task Downgrade_ConvertsAtomically_AndGrantsHeadReaders()
    {
        var l = new AsyncReaderWriterLock();
        var w = await l.WriteLockAsync();

        var r1 = l.ReadLockAsync().Observe();
        var r2 = l.ReadLockAsync().Observe();
        var w2 = l.WriteLockAsync().Observe();
        Assert.Equal(3, l.QueuedCount);

        var downgraded = w.DowngradeToRead();
        Assert.True(downgraded.IsAcquired);

        // The grant computation ran inside the downgrade: the head readers' tasks are already completed,
        // the writer behind them still waits, and no writer held the lock in between.
        Assert.False(l.IsWriteHeld);
        Assert.Equal(3, l.CurrentReadCount);
        Assert.True(r1.IsCompleted);
        Assert.True(r2.IsCompleted);
        Assert.False(w2.IsCompleted);
        Assert.Equal(1, l.QueuedCount);

        // A new reader does not overtake the queued writer.
        Assert.False(l.TryReadLock(out _));

        (await r1).Dispose();
        downgraded.Dispose();
        Assert.False(w2.IsCompleted);
        (await r2).Dispose();

        Assert.True(w2.IsCompleted);
        var w2Releaser = await w2;
        Assert.True(l.IsWriteHeld);
        Assert.Equal(0, l.CurrentReadCount);
        w2Releaser.Dispose();
        Assert.False(l.IsWriteHeld);
        Assert.Equal(0, l.QueuedCount);
    }

    [Fact]
    public async Task Downgrade_WriterAtHead_StaysQueued_NotGrantedBesideDowngradedReader()
    {
        var l = new AsyncReaderWriterLock();
        var w = await l.WriteLockAsync();

        var w2 = l.WriteLockAsync().Observe();
        var r3 = l.ReadLockAsync().Observe();
        Assert.Equal(2, l.QueuedCount);

        // The read acquisition must exist before the grant computation runs: otherwise the lock would look
        // free for an instant and the queued head writer would be granted beside the downgraded reader.
        var downgraded = w.DowngradeToRead();

        Assert.False(l.IsWriteHeld);
        Assert.Equal(1, l.CurrentReadCount);
        Assert.False(w2.IsCompleted);
        Assert.False(r3.IsCompleted);
        Assert.Equal(2, l.QueuedCount);

        downgraded.Dispose();
        Assert.Equal(TaskStatus.RanToCompletion, w2.Status);
        Assert.False(r3.IsCompleted);
        Assert.True(l.IsWriteHeld);
        Assert.Equal(0, l.CurrentReadCount);

        (await w2).Dispose();
        Assert.Equal(TaskStatus.RanToCompletion, r3.Status);
        (await r3).Dispose();
        Assert.False(l.IsReadHeld);
        Assert.Equal(0, l.QueuedCount);
    }

    [Fact]
    public async Task Downgrade_NoQueue_HoldsOneReadAndAdmitsReaders()
    {
        var l = new AsyncReaderWriterLock();
        var w = await l.WriteLockAsync();

        var r = w.DowngradeToRead();
        Assert.False(l.IsWriteHeld);
        Assert.Equal(1, l.CurrentReadCount);

        Assert.True(l.TryReadLock(out var other));
        Assert.False(l.TryWriteLock(out _));
        other.Dispose();
        r.Dispose();

        Assert.False(l.IsReadHeld);
        Assert.True(l.TryWriteLock(out var w2));
        w2.Dispose();
    }

    [Fact]
    public async Task Downgrade_StaleWriteReleaser_DisposeIsNoOp()
    {
        var l = new AsyncReaderWriterLock();
        var w = await l.WriteLockAsync();
        var copy = w;

        var r = w.DowngradeToRead();
        w.Dispose();
        copy.Dispose();

        Assert.Equal(1, l.CurrentReadCount);
        Assert.False(l.IsWriteHeld);

        r.Dispose();
        Assert.Equal(0, l.CurrentReadCount);

        // A later writer is not released by the stale handle either.
        var w2 = await l.WriteLockAsync();
        w.Dispose();
        Assert.True(l.IsWriteHeld);
        w2.Dispose();
        Assert.False(l.IsWriteHeld);
    }

    [Fact]
    public async Task Downgrade_OnDefaultOrStaleHandle_ThrowsInvalidOperation()
    {
        var l = new AsyncReaderWriterLock();

        Assert.Throws<InvalidOperationException>(() => default(AsyncReaderWriterLock.WriteReleaser).DowngradeToRead());

        // Stale after a downgrade: the second downgrade throws and changes nothing.
        var w = await l.WriteLockAsync();
        var r = w.DowngradeToRead();
        Assert.Throws<InvalidOperationException>(() => w.DowngradeToRead());
        Assert.Equal(1, l.CurrentReadCount);
        Assert.False(l.IsWriteHeld);
        r.Dispose();

        // Stale after release, also while another writer holds the lock.
        var released = await l.WriteLockAsync();
        released.Dispose();
        Assert.Throws<InvalidOperationException>(() => released.DowngradeToRead());
        Assert.False(l.IsReadHeld);

        var current = await l.WriteLockAsync();
        Assert.Throws<InvalidOperationException>(() => released.DowngradeToRead());
        Assert.True(l.IsWriteHeld);
        Assert.Equal(0, l.CurrentReadCount);
        current.Dispose();
        Assert.False(l.IsWriteHeld);
        Assert.Equal(0, l.QueuedCount);
    }
}
