// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

// The runner's watchdog token is deliberately not forwarded: waits without a token take the library's unarmed
// path, and the scenarios cancel through their own CancellationTokenSource where cancellation is the point.
#pragma warning disable CA2016

namespace LockFob.HostScenarios;

public static partial class CommonScenarios
{
    private static async Task ReaderWriterMixedAsync(ScenarioEnvironment env, CancellationToken cancellationToken)
    {
        var l = new AsyncReaderWriterLock();
        int readers = 0;
        int writers = 0;
        await RunWorkers(i => i % 2 == 0 ? Reader() : Writer());
        env.AssertContext();
        CheckClean(l);

        async Task Reader()
        {
            for (int i = 0; i < Rounds; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using (await l.ReadLockAsync())
                {
                    env.AssertContext();
                    Interlocked.Increment(ref readers);
                    Check.Equal(0, Volatile.Read(ref writers), "writers while reading");
                    await Task.Yield();
                    env.AssertContext();
                    Check.Equal(0, Volatile.Read(ref writers), "writers while reading after yield");
                    Interlocked.Decrement(ref readers);
                }
            }
        }

        async Task Writer()
        {
            for (int i = 0; i < Rounds; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using (await l.WriteLockAsync())
                {
                    env.AssertContext();
                    Check.Equal(1, Interlocked.Increment(ref writers), "writers inside the write lock");
                    Check.Equal(0, Volatile.Read(ref readers), "readers while writing");
                    await Task.Yield();
                    env.AssertContext();
                    Check.Equal(1, Volatile.Read(ref writers), "writers inside the write lock after yield");
                    Check.Equal(0, Volatile.Read(ref readers), "readers while writing after yield");
                    Interlocked.Decrement(ref writers);
                }
            }
        }
    }

    private static async Task ReaderWriterUpgradeDowngradeAsync(ScenarioEnvironment env, CancellationToken cancellationToken)
    {
        var l = new AsyncReaderWriterLock();

        // Upgrade waits for a plain reader to leave.
        AsyncReaderWriterLock.UpgradeableReadReleaser u = await l.UpgradeableReadLockAsync();
        env.AssertContext();
        Check.True(l.IsUpgradeableReadHeld, "upgradeable read held");
        AsyncReaderWriterLock.ReadReleaser r = await l.ReadLockAsync();
        env.AssertContext();
        Check.True(l.IsReadHeld, "read held alongside the upgradeable read");

        Task<AsyncReaderWriterLock.WriteReleaser> upgrade = u.UpgradeAsync().AsTask();
        Check.False(upgrade.IsCompleted, "upgrade waits for the reader");
        r.Dispose();
        AsyncReaderWriterLock.WriteReleaser w = await upgrade;
        env.AssertContext();
        Check.True(w.IsAcquired, "upgrade acquired");
        Check.True(l.IsWriteHeld, "write held after upgrade");
        Check.Equal(0, l.CurrentReadCount, "no readers while upgraded");
        w.Dispose();
        Check.False(l.IsWriteHeld, "write released back to the upgradeable read");
        Check.True(l.IsUpgradeableReadHeld, "upgradeable read still held");
        u.Dispose();

        // Downgrade: write becomes read; a queued reader is admitted by the downgrade.
        AsyncReaderWriterLock.WriteReleaser writer = await l.WriteLockAsync();
        env.AssertContext();
        Task<AsyncReaderWriterLock.ReadReleaser> queuedReader = l.ReadLockAsync().AsTask();
        Check.False(queuedReader.IsCompleted, "reader waits for the writer");
        AsyncReaderWriterLock.ReadReleaser read = writer.DowngradeToRead();
        Check.True(l.IsReadHeld, "read held after downgrade");
        Check.False(l.IsWriteHeld, "write released by downgrade");
        using (AsyncReaderWriterLock.ReadReleaser second = await queuedReader)
        {
            env.AssertContext();
            Check.True(second.IsAcquired, "queued reader admitted after downgrade");
            Check.Equal(2, l.CurrentReadCount, "two readers after downgrade");
        }
        read.Dispose();
        CheckClean(l);
    }

    private static async Task ReaderWriterCancelAndTimeoutAsync(ScenarioEnvironment env, CancellationToken cancellationToken)
    {
        var l = new AsyncReaderWriterLock();
        AsyncReaderWriterLock.WriteReleaser writer = await l.WriteLockAsync();
        env.AssertContext();
        Check.True(l.IsWriteHeld, "write held");

        using (var cts = new CancellationTokenSource())
        {
            Task cancelledRead = l.ReadLockAsync(cts.Token).AsTask();
            Task cancelledWrite = l.WriteLockAsync(cts.Token).AsTask();
            Task cancelledUpgradeable = l.UpgradeableReadLockAsync(cts.Token).AsTask();
            Check.False(cancelledRead.IsCompleted || cancelledWrite.IsCompleted || cancelledUpgradeable.IsCompleted,
                "queued waits are pending");
            cts.Cancel();
            await Check.CancelledAsync(() => cancelledRead, "cancelled queued read");
            env.AssertContext();
            await Check.CancelledAsync(() => cancelledWrite, "cancelled queued write");
            env.AssertContext();
            await Check.CancelledAsync(() => cancelledUpgradeable, "cancelled queued upgradeable read");
            env.AssertContext();
        }

        AsyncReaderWriterLock.ReadReleaser timedOutRead = await l.TryReadLockAsync(ShortTimeout);
        env.AssertContext();
        Check.False(timedOutRead.IsAcquired, "TryReadLockAsync timed out while write held");
        AsyncReaderWriterLock.WriteReleaser timedOutWrite = await l.TryWriteLockAsync(ShortTimeout);
        env.AssertContext();
        Check.False(timedOutWrite.IsAcquired, "TryWriteLockAsync timed out while write held");
        await Check.ThrowsAsync<TimeoutException>(() => l.ReadLockAsync(ShortTimeout).AsTask(), "ReadLockAsync with timeout");
        env.AssertContext();

        // Hand-off to a queued reader.
        Task<AsyncReaderWriterLock.ReadReleaser> next = l.ReadLockAsync().AsTask();
        Check.False(next.IsCompleted, "reader queued behind the writer");
        writer.Dispose();
        Check.True(l.IsReadHeld, "lock handed off to the reader, not freed");
        using (AsyncReaderWriterLock.ReadReleaser r = await next)
        {
            env.AssertContext();
            Check.True(r.IsAcquired, "reader acquired after hand-off");
            Check.False(l.IsWriteHeld, "no writer while reading");
        }
        CheckClean(l);
    }

    /// <summary>
    /// Cross-thread release (see AsyncLock.CrossThreadRelease) for the reader/writer lock: a writer released on a
    /// pool thread admits a batch of readers queued on the host context; a reader released on a pool thread admits a
    /// queued upgrade, and then a queued writer. Every waiter must resume on the host context, never inside the
    /// releasing <c>Dispose()</c>.
    /// </summary>
    private static async Task ReaderWriterCrossThreadReleaseAsync(ScenarioEnvironment env, CancellationToken cancellationToken)
    {
        var l = new AsyncReaderWriterLock();
        int readers = 0;
        int writers = 0;

        // A writer releases a batch of queued readers.
        AsyncReaderWriterLock.WriteReleaser writer = await l.WriteLockAsync();
        env.AssertContext();
        writers = 1;
        Task reader1 = ReaderAsync();
        Task reader2 = ReaderAsync();
        Check.False(reader1.IsCompleted || reader2.IsCompleted, "readers queued behind the writer");
        await ReleaseOnPoolAsync(() =>
        {
            Interlocked.Decrement(ref writers);
            writer.Dispose();
        });
        env.AssertContext();
        await Task.WhenAll(reader1, reader2);
        env.AssertContext();

        // A reader releases the queued upgrade of an upgradeable read.
        AsyncReaderWriterLock.UpgradeableReadReleaser upgradeable = await l.UpgradeableReadLockAsync();
        env.AssertContext();
        AsyncReaderWriterLock.ReadReleaser read = await l.ReadLockAsync();
        env.AssertContext();
        readers = 1;
        Task upgrade = UpgradeAsync();
        Check.False(upgrade.IsCompleted, "upgrade waits for the reader");
        await ReleaseOnPoolAsync(() =>
        {
            Interlocked.Decrement(ref readers);
            read.Dispose();
        });
        env.AssertContext();
        await upgrade;
        env.AssertContext();
        upgradeable.Dispose();

        // A reader releases a queued writer.
        read = await l.ReadLockAsync();
        env.AssertContext();
        readers = 1;
        Task queuedWriter = WriterAsync();
        Check.False(queuedWriter.IsCompleted, "writer waits for the reader");
        await ReleaseOnPoolAsync(() =>
        {
            Interlocked.Decrement(ref readers);
            read.Dispose();
        });
        env.AssertContext();
        await queuedWriter;
        env.AssertContext();
        CheckClean(l);

        async Task ReaderAsync()
        {
            using (AsyncReaderWriterLock.ReadReleaser r = await l.ReadLockAsync())
            {
                env.AssertContext();
                Check.False(t_releaseInProgress, InlineResumption);
                Check.True(r.IsAcquired, "queued reader acquired");
                Check.Equal(0, Volatile.Read(ref writers), "writers while reading");
            }
        }

        async Task UpgradeAsync()
        {
            using (AsyncReaderWriterLock.WriteReleaser w = await upgradeable.UpgradeAsync())
            {
                env.AssertContext();
                Check.False(t_releaseInProgress, InlineResumption);
                Check.True(w.IsAcquired, "queued upgrade acquired");
                Check.Equal(0, Volatile.Read(ref readers), "readers while upgraded");
                Check.Equal(1, Interlocked.Increment(ref writers), "writers inside the upgraded write lock");
                Interlocked.Decrement(ref writers);
            }
        }

        async Task WriterAsync()
        {
            using (AsyncReaderWriterLock.WriteReleaser w = await l.WriteLockAsync())
            {
                env.AssertContext();
                Check.False(t_releaseInProgress, InlineResumption);
                Check.True(w.IsAcquired, "queued writer acquired");
                Check.Equal(0, Volatile.Read(ref readers), "readers while writing");
                Check.Equal(1, Interlocked.Increment(ref writers), "writers inside the write lock");
                Interlocked.Decrement(ref writers);
            }
        }
    }

    private static void CheckClean(AsyncReaderWriterLock l)
    {
        Check.Equal(0, l.CurrentReadCount, "CurrentReadCount at the end");
        Check.False(l.IsReadHeld, "read released at the end");
        Check.False(l.IsUpgradeableReadHeld, "upgradeable read released at the end");
        Check.False(l.IsWriteHeld, "write released at the end");
        Check.True(l.TryWriteLock(out AsyncReaderWriterLock.WriteReleaser w), "TryWriteLock succeeds at the end (no waiter left)");
        w.Dispose();
        Check.False(l.IsWriteHeld, "write released after the final TryWriteLock");
    }
}
