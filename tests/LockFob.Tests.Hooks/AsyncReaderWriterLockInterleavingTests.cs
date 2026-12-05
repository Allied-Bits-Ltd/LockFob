// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.Internal;

// These tests choose their tokens deliberately (none, or a specific CTS): passing TestContext's token
// would change which path (armed or not) a wait takes.
#pragma warning disable xUnit1051

namespace LockFob.Tests.Hooks;

/// <summary>
/// Deterministic interleavings of <see cref="AsyncReaderWriterLock"/> forced through the hooked build's
/// <see cref="TestHooks"/>. Every hook action runs synchronously on the thread that hit the hook. The hook
/// subject of a waiter is the waiter itself, whose task is the one handed out by the acquire call.
/// </summary>
[Collection(NonParallelHookTests.Name)]
public class AsyncReaderWriterLockInterleavingTests
{
    [Fact]
    public async Task CancelReaderDuringGrant_ExactlyOneOutcome()
    {
        var l = new AsyncReaderWriterLock();
        var w = await l.WriteLockAsync();
        using var cts = new CancellationTokenSource();

        var reader = l.ReadLockAsync(cts.Token).Observe();
        Assert.False(reader.IsCompleted);
        Assert.Equal(1, l.QueuedCount);

        using (var hook = HookScope.On(HookPoint.BeforeComplete, IsWaiterOf(reader), cts.Cancel))
        {
            var abort = hook.Also(HookPoint.BeforeAbortComplete, _ => true, () => { });

            // The release has dequeued the (armed) reader and made it a holder when the token is canceled:
            // the cancellation callback finds it gone and does nothing, and the grant is delivered.
            w.Dispose();
            Assert.True(hook.Fired);
            Assert.False(abort.Fired);
        }

        Assert.True(reader.IsCompletedSuccessfully);
        var r = await reader;
        Assert.True(r.IsAcquired);
        Assert.Equal(1, l.CurrentReadCount);
        Assert.Equal(0, l.QueuedCount);

        r.Dispose();
        Assert.False(l.IsReadHeld);
        Assert.True(l.TryWriteLock(out var again));
        again.Dispose();
    }

    [Fact]
    public async Task CancelReaderInBatchGrant_OthersInBatchUnaffected()
    {
        var l = new AsyncReaderWriterLock();
        var w = await l.WriteLockAsync();
        using var cts1 = new CancellationTokenSource();
        using var cts2 = new CancellationTokenSource();
        using var cts3 = new CancellationTokenSource();

        var r1 = l.ReadLockAsync(cts1.Token).Observe();
        var r2 = l.ReadLockAsync(cts2.Token).Observe();
        var r3 = l.ReadLockAsync(cts3.Token).Observe();
        var w2 = l.WriteLockAsync().Observe();
        Assert.Equal(4, l.QueuedCount);

        bool r3CompletedAtHook = true;
        int readCountAtHook = -1;
        using (var hook = HookScope.On(
            HookPoint.BeforeComplete,
            IsWaiterOf(r2),
            () =>
            {
                // The whole batch was granted under the lock before any of it is completed.
                r3CompletedAtHook = r3.IsCompleted;
                readCountAtHook = l.CurrentReadCount;
                cts2.Cancel();
            }))
        {
            w.Dispose();
            Assert.True(hook.Fired);
        }

        Assert.False(r3CompletedAtHook);
        Assert.Equal(3, readCountAtHook);

        // Exactly one outcome for the canceled reader (the grant), and its neighbours are granted as well.
        Assert.True(r1.IsCompletedSuccessfully && r2.IsCompletedSuccessfully && r3.IsCompletedSuccessfully);
        var h1 = await r1;
        var h2 = await r2;
        var h3 = await r3;
        Assert.True(h1.IsAcquired && h2.IsAcquired && h3.IsAcquired);
        Assert.Equal(3, l.CurrentReadCount);
        Assert.False(w2.IsCompleted);
        Assert.Equal(1, l.QueuedCount);

        // The other readers' registrations were removed by their grants: canceling now changes nothing.
        cts1.Cancel();
        cts3.Cancel();
        Assert.Equal(3, l.CurrentReadCount);

        h2.Dispose();
        h1.Dispose();
        Assert.False(w2.IsCompleted);
        h3.Dispose();
        Assert.True(w2.IsCompletedSuccessfully);
        (await w2).Dispose();
        Assert.False(l.IsWriteHeld);
        Assert.Equal(0, l.QueuedCount);
    }

    [Fact]
    public async Task CancelWriterAtHead_WhileReadHeld_RegrantsReaders()
    {
        var l = new AsyncReaderWriterLock();
        var r1 = await l.ReadLockAsync();
        using var cts = new CancellationTokenSource();

        var writer = l.WriteLockAsync(cts.Token).Observe();
        var r2 = l.ReadLockAsync().Observe();
        var r3 = l.ReadLockAsync().Observe();
        var w2 = l.WriteLockAsync().Observe();
        var r4 = l.ReadLockAsync().Observe();
        Assert.Equal(5, l.QueuedCount);

        int readCountAtHook = -1;
        int queuedAtHook = -1;
        bool readersCompletedAtHook = true;
        using (var hook = HookScope.On(
            HookPoint.BeforeAbortComplete,
            IsWaiterOf(writer),
            () =>
            {
                // The writer has left the queue and the readers behind it were granted under the same lock
                // acquisition; their tasks are completed only after the writer's outcome. Releasing the original
                // reader here (concurrently with the abort's completion) must not disturb that.
                readCountAtHook = l.CurrentReadCount;
                queuedAtHook = l.QueuedCount;
                readersCompletedAtHook = r2.IsCompleted || r3.IsCompleted;
                r1.Dispose();
            }))
        {
            cts.Cancel();
            Assert.True(hook.Fired);
        }

        Assert.Equal(3, readCountAtHook);
        Assert.Equal(2, queuedAtHook);
        Assert.False(readersCompletedAtHook);

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer);
        Assert.Equal(cts.Token, ex.CancellationToken);

        Assert.True(r2.IsCompletedSuccessfully && r3.IsCompletedSuccessfully);
        Assert.Equal(2, l.CurrentReadCount);
        Assert.False(w2.IsCompleted);
        Assert.False(r4.IsCompleted);
        Assert.Equal(2, l.QueuedCount);

        (await r2).Dispose();
        (await r3).Dispose();
        Assert.True(w2.IsCompletedSuccessfully);
        (await w2).Dispose();
        Assert.True(r4.IsCompletedSuccessfully);
        (await r4).Dispose();
        Assert.False(l.IsReadHeld);
        Assert.False(l.IsWriteHeld);
        Assert.Equal(0, l.QueuedCount);
    }

    [Fact]
    public async Task CreateTimerThrows_WriterWithdrawn_ReaderBehindGranted()
    {
        var l = new AsyncReaderWriterLock(new ThrowingTimeProvider());
        var r1 = await l.ReadLockAsync();

        Observed<AsyncReaderWriterLock.ReadReleaser>? reader = null;
        using (var hook = HookScope.On(
            HookPoint.AfterEnqueue,
            subject => subject is System.Threading.Tasks.Sources.IValueTaskSource<AsyncReaderWriterLock.WriteReleaser>,
            () =>
            {
                // A reader (unarmed: no token, no timeout, so no timer) queues behind the enqueued writer
                // before the writer's timer is created.
                reader = l.ReadLockAsync().Observe();
            }))
        {
            Assert.Throws<InvalidOperationException>(() => { _ = l.WriteLockAsync(TimeSpan.FromSeconds(1)).Observe(); });
            Assert.True(hook.Fired);
        }

        // Withdrawing the writer re-ran the grant computation: the reader behind it entered beside R1.
        Assert.NotNull(reader);
        Assert.True(reader!.IsCompletedSuccessfully);
        var r2 = await reader;
        Assert.True(r2.IsAcquired);
        Assert.Equal(2, l.CurrentReadCount);
        Assert.False(l.IsWriteHeld);
        Assert.Equal(0, l.QueuedCount);

        r1.Dispose();
        r2.Dispose();
        Assert.False(l.IsReadHeld);
        Assert.True(l.TryWriteLock(out var w));
        w.Dispose();
        Assert.False(l.IsWriteHeld);
        Assert.Equal(0, l.QueuedCount);
    }

    [Fact]
    public async Task DowngradeGrant_CancelHeadReaderAtComplete_GrantStands_WriterBehindWaits()
    {
        var l = new AsyncReaderWriterLock();
        var w = await l.WriteLockAsync();
        using var cts = new CancellationTokenSource();

        var reader = l.ReadLockAsync(cts.Token).Observe();
        var w2 = l.WriteLockAsync().Observe();

        AsyncReaderWriterLock.ReadReleaser downgraded;
        using (var hook = HookScope.On(HookPoint.BeforeComplete, IsWaiterOf(reader), cts.Cancel))
        {
            // The downgrade grants the (armed) head reader after leaving the lock; canceling it at that point
            // is too late, and the grant is delivered.
            downgraded = w.DowngradeToRead();
            Assert.True(hook.Fired);
        }

        Assert.True(reader.IsCompletedSuccessfully);
        var r = await reader;
        Assert.Equal(2, l.CurrentReadCount);
        Assert.False(l.IsWriteHeld);
        Assert.False(w2.IsCompleted);

        downgraded.Dispose();
        r.Dispose();
        Assert.True(w2.IsCompletedSuccessfully);
        (await w2).Dispose();
        Assert.False(l.IsWriteHeld);
        Assert.Equal(0, l.QueuedCount);
    }

    private static Func<object?, bool> IsWaiterOf<T>(Observed<T> task) =>
        subject => ReferenceEquals(subject, task.Source);

    /// <summary>A time provider whose <c>CreateTimer</c> always throws.</summary>
    private sealed class ThrowingTimeProvider : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            throw new InvalidOperationException("CreateTimer failed (test).");
    }
}
