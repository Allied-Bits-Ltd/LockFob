// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using Microsoft.Extensions.Time.Testing;

// These tests choose their tokens deliberately (none, or a specific CTS): passing TestContext's token
// would change which path (armed or not) a wait takes.
#pragma warning disable xUnit1051

namespace LockFob.Tests;

public class AsyncReaderWriterLockTests
{
    private static readonly TimeSpan s_generous = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Readers_Concurrent_Writer_Exclusive()
    {
        var l = new AsyncReaderWriterLock();

        var r1Task = l.ReadLockAsync();
        var r2Task = l.ReadLockAsync();
        Assert.True(r1Task.IsCompletedSuccessfully);
        Assert.True(r2Task.IsCompletedSuccessfully);
        var r1 = await r1Task;
        var r2 = await r2Task;
        Assert.True(r1.IsAcquired);
        Assert.True(r2.IsAcquired);
        Assert.True(l.IsReadHeld);
        Assert.False(l.IsWriteHeld);
        Assert.Equal(2, l.CurrentReadCount);

        Assert.False(l.TryWriteLock(out var noWrite));
        Assert.False(noWrite.IsAcquired);

        var wTask = l.WriteLockAsync().Observe();
        Assert.False(wTask.IsCompleted);
        Assert.Equal(1, l.QueuedCount);

        r1.Dispose();
        Assert.False(wTask.IsCompleted);
        r2.Dispose();

        Assert.True(await TestUtil.CompletesWithin(wTask, s_generous));
        var w = await wTask;
        Assert.True(w.IsAcquired);
        Assert.True(l.IsWriteHeld);
        Assert.False(l.IsReadHeld);
        Assert.Equal(0, l.CurrentReadCount);

        Assert.False(l.TryReadLock(out var noRead));
        Assert.False(noRead.IsAcquired);
        Assert.False(l.TryWriteLock(out _));

        w.Dispose();
        Assert.False(l.IsWriteHeld);
        Assert.True(l.TryWriteLock(out var w2));
        w2.Dispose();
        Assert.True(l.TryReadLock(out var r3));
        r3.Dispose();
        Assert.False(l.IsReadHeld);
    }

    [Fact]
    public async Task W3_ReaderDoesNotOvertakeQueuedWriter()
    {
        var l = new AsyncReaderWriterLock();
        var r1 = await l.ReadLockAsync();
        var wTask = l.WriteLockAsync().Observe();

        Assert.False(l.TryReadLock(out var noRead));
        Assert.False(noRead.IsAcquired);
        var r2Task = l.ReadLockAsync().Observe();
        Assert.False(r2Task.IsCompleted);
        Assert.Equal(2, l.QueuedCount);
        Assert.Equal(1, l.CurrentReadCount);

        r1.Dispose();
        Assert.True(await TestUtil.CompletesWithin(wTask, s_generous));
        Assert.False(r2Task.IsCompleted);
        var w = await wTask;
        Assert.True(l.IsWriteHeld);

        w.Dispose();
        Assert.True(await TestUtil.CompletesWithin(r2Task, s_generous));
        var r2 = await r2Task;
        Assert.Equal(1, l.CurrentReadCount);
        r2.Dispose();
        Assert.False(l.IsReadHeld);
        Assert.Equal(0, l.QueuedCount);
    }

    [Fact]
    public async Task HeadReaderRun_GrantedTogether()
    {
        var l = new AsyncReaderWriterLock();
        var w = await l.WriteLockAsync();

        var r1 = l.ReadLockAsync().Observe();
        var r2 = l.ReadLockAsync().Observe();
        var r3 = l.ReadLockAsync().Observe();
        var w2 = l.WriteLockAsync().Observe();
        var r4 = l.ReadLockAsync().Observe();
        Assert.Equal(5, l.QueuedCount);

        w.Dispose();

        // The grant completes the tasks synchronously (continuations run asynchronously).
        Assert.True(r1.IsCompleted && r2.IsCompleted && r3.IsCompleted);
        Assert.False(w2.IsCompleted);
        Assert.False(r4.IsCompleted);
        Assert.Equal(3, l.CurrentReadCount);
        Assert.Equal(2, l.QueuedCount);

        (await r1).Dispose();
        (await r2).Dispose();
        Assert.False(w2.IsCompleted);
        (await r3).Dispose();

        Assert.True(w2.IsCompleted);
        Assert.False(r4.IsCompleted);
        (await w2).Dispose();
        Assert.True(r4.IsCompleted);
        (await r4).Dispose();
        Assert.False(l.IsReadHeld);
        Assert.False(l.IsWriteHeld);
        Assert.Equal(0, l.QueuedCount);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(42)]
    [InlineData(1234)]
    public async Task W3_GrantOrder_MatchesArrivalModel(int seed)
    {
        var rnd = new Random(seed);
        var l = new AsyncReaderWriterLock();
        var holder = await l.WriteLockAsync();

        const int count = 200;
        var isWrite = new bool[count];
        // The underlying tasks themselves (not async wrappers): a grant completes them synchronously, so
        // IsCompleted right after a release shows exactly that release's batch.
        var tasks = new IObserved[count];
        for (int i = 0; i < count; i++)
        {
            isWrite[i] = rnd.Next(3) == 0;
            tasks[i] = isWrite[i]
                ? l.WriteLockAsync().Observe()
                : l.ReadLockAsync().Observe();
        }

        // Model: a writer at the head is a batch of its own; otherwise the maximal run of readers.
        var expected = new List<List<int>>();
        for (int i = 0; i < count;)
        {
            var batch = new List<int> { i };
            if (!isWrite[i])
            {
                while (i + batch.Count < count && !isWrite[i + batch.Count])
                {
                    batch.Add(i + batch.Count);
                }
            }

            expected.Add(batch);
            i += batch.Count;
        }

        var actual = new List<List<int>>();
        var done = new bool[count];
        IDisposable[] current = [holder];
        while (true)
        {
            // Nothing new may complete until the batch's last holder is released.
            for (int j = 0; j < current.Length; j++)
            {
                current[j].Dispose();
                if (j < current.Length - 1)
                {
                    for (int i = 0; i < count; i++)
                    {
                        Assert.False(!done[i] && tasks[i].IsCompleted, $"request {i} completed before its batch's predecessors were all released");
                    }
                }
            }

            var batch = new List<int>();
            for (int i = 0; i < count; i++)
            {
                if (!done[i] && tasks[i].IsCompleted)
                {
                    batch.Add(i);
                    done[i] = true;
                }
            }

            if (batch.Count == 0)
            {
                break;
            }

            actual.Add(batch);
            current = new IDisposable[batch.Count];
            for (int j = 0; j < batch.Count; j++)
            {
                current[j] = tasks[batch[j]] is Observed<AsyncReaderWriterLock.WriteReleaser> wt
                    ? await wt
                    : await (Observed<AsyncReaderWriterLock.ReadReleaser>)tasks[batch[j]];
            }
        }

        Assert.Equal(expected, actual);
        Assert.False(l.IsReadHeld);
        Assert.False(l.IsWriteHeld);
        Assert.Equal(0, l.QueuedCount);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(42)]
    [InlineData(1234)]
    public async Task W3_GrantOrder_InterleavedArrivals_MatchesModel(int seed)
    {
        var rnd = new Random(seed);
        var l = new AsyncReaderWriterLock();

        // Model: holders, and a FIFO queue granted from the head while compatible. An arrival enters at once
        // only if the queue is empty and it is compatible (no barging).
        var isWrite = new List<bool>();
        var tasks = new List<IObserved>();
        var queue = new List<int>();
        var holders = new List<int>();
        var granted = new HashSet<int>();
        var releasers = new Dictionary<int, IDisposable>();
        int modelReaders = 0;
        bool modelWriter = false;

        bool CanEnter(bool write) => write ? !modelWriter && modelReaders == 0 : !modelWriter;

        void Enter(int i)
        {
            if (isWrite[i])
            {
                modelWriter = true;
            }
            else
            {
                modelReaders++;
            }

            holders.Add(i);
            granted.Add(i);
        }

        void Leave(int i)
        {
            if (isWrite[i])
            {
                modelWriter = false;
            }
            else
            {
                modelReaders--;
            }

            _ = holders.Remove(i);
        }

        void GrantModel()
        {
            while (queue.Count > 0 && CanEnter(isWrite[queue[0]]))
            {
                Enter(queue[0]);
                queue.RemoveAt(0);
            }
        }

        async Task CheckAsync(int step)
        {
            for (int i = 0; i < tasks.Count; i++)
            {
                Assert.True(granted.Contains(i) == tasks[i].IsCompleted, $"step {step}: request {i} model granted={granted.Contains(i)}, actual completed={tasks[i].IsCompleted}");
                if (granted.Contains(i) && holders.Contains(i) && !releasers.ContainsKey(i))
                {
                    releasers[i] = tasks[i] is Observed<AsyncReaderWriterLock.WriteReleaser> wt
                        ? await wt
                        : await (Observed<AsyncReaderWriterLock.ReadReleaser>)tasks[i];
                }
            }

            Assert.Equal(queue.Count, l.QueuedCount);
            Assert.Equal(modelReaders, l.CurrentReadCount);
            Assert.Equal(modelWriter, l.IsWriteHeld);
        }

        for (int step = 0; step < 1500; step++)
        {
            if (holders.Count == 0 || rnd.Next(2) == 0)
            {
                int i = tasks.Count;
                bool write = rnd.Next(3) == 0;
                isWrite.Add(write);
                tasks.Add(write ? l.WriteLockAsync().Observe() : l.ReadLockAsync().Observe());
                if (queue.Count == 0 && CanEnter(write))
                {
                    Enter(i);
                }
                else
                {
                    queue.Add(i);
                }
            }
            else
            {
                // A non-empty queue implies its head conflicts with a holder, so holders is non-empty here.
                int i = holders[rnd.Next(holders.Count)];
                Leave(i);
                releasers[i].Dispose();
                _ = releasers.Remove(i);
                GrantModel();
            }

            await CheckAsync(step);
        }

        // Drain.
        while (holders.Count > 0)
        {
            int i = holders[0];
            Leave(i);
            releasers[i].Dispose();
            _ = releasers.Remove(i);
            GrantModel();
            await CheckAsync(-1);
        }

        Assert.Empty(queue);
        Assert.False(l.IsReadHeld);
        Assert.False(l.IsWriteHeld);
        Assert.Equal(0, l.QueuedCount);
    }

    [Fact]
    public async Task ReadReleaser_DoubleDispose_DoesNotReleaseOtherReader()
    {
        var l = new AsyncReaderWriterLock();
        var r1 = await l.ReadLockAsync();
        var r2 = await l.ReadLockAsync();
        var copy = r1;

        r1.Dispose();
        r1.Dispose();
        copy.Dispose();

        Assert.Equal(1, l.CurrentReadCount);
        Assert.True(l.IsReadHeld);
        Assert.False(l.TryWriteLock(out _));

        r2.Dispose();
        Assert.Equal(0, l.CurrentReadCount);
        Assert.False(l.IsReadHeld);

        default(AsyncReaderWriterLock.ReadReleaser).Dispose();
        Assert.False(default(AsyncReaderWriterLock.ReadReleaser).IsAcquired);
    }

    [Fact]
    public async Task WriteReleaser_DoubleDispose_NoOp()
    {
        var l = new AsyncReaderWriterLock();
        var w1 = await l.WriteLockAsync();
        var waiter = l.WriteLockAsync().Observe();

        w1.Dispose();
        Assert.True(await TestUtil.CompletesWithin(waiter, s_generous));
        var w2 = await waiter;

        // Stale dispose must not release the new writer.
        w1.Dispose();
        Assert.True(l.IsWriteHeld);
        Assert.False(l.TryReadLock(out _));

        w2.Dispose();
        w2.Dispose();
        Assert.False(l.IsWriteHeld);

        default(AsyncReaderWriterLock.WriteReleaser).Dispose();
        Assert.False(default(AsyncReaderWriterLock.WriteReleaser).IsAcquired);
        Assert.True(l.TryReadLock(out var r));
        r.Dispose();
    }

    [Fact]
    public async Task F3_CancelQueuedWriter_ReadersBehindGranted()
    {
        var l = new AsyncReaderWriterLock();
        var r1 = await l.ReadLockAsync();
        using var cts = new CancellationTokenSource();
        var wTask = l.WriteLockAsync(cts.Token).Observe();
        var r2Task = l.ReadLockAsync().Observe();
        Assert.False(r2Task.IsCompleted);

        cts.Cancel();

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wTask);
        Assert.Equal(cts.Token, ex.CancellationToken);

        // Granted immediately, while R1 still holds.
        Assert.True(r2Task.IsCompleted);
        var r2 = await r2Task;
        Assert.True(r2.IsAcquired);
        Assert.Equal(2, l.CurrentReadCount);
        Assert.Equal(0, l.QueuedCount);

        r1.Dispose();
        r2.Dispose();
        Assert.False(l.IsReadHeld);
    }

    [Fact]
    public async Task Timeout_Read_Behaves_AsAsyncLock()
    {
        var time = new FakeTimeProvider();
        var l = new AsyncReaderWriterLock(time);
        var w = await l.WriteLockAsync();

        var throwing = l.ReadLockAsync(TimeSpan.FromSeconds(1)).Observe();
        var trying = l.TryReadLockAsync(TimeSpan.FromSeconds(2)).Observe();
        Assert.Equal(2, l.QueuedCount);

        time.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<TimeoutException>(() => throwing);
        Assert.False(trying.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False((await trying).IsAcquired);
        Assert.Equal(0, l.QueuedCount);

        // Zero timeout: fails immediately without queuing.
        var zero = l.ReadLockAsync(TimeSpan.Zero);
        Assert.True(zero.IsCompleted);
        await Assert.ThrowsAsync<TimeoutException>(async () => await zero);
        var tryZero = l.TryReadLockAsync(TimeSpan.Zero);
        Assert.True(tryZero.IsCompletedSuccessfully);
        Assert.False((await tryZero).IsAcquired);
        Assert.Equal(0, l.QueuedCount);

        // Granted before the timeout: acquired, and the later timer firing changes nothing.
        var granted = l.TryReadLockAsync(TimeSpan.FromSeconds(1)).Observe();
        w.Dispose();
        var r = await granted;
        Assert.True(r.IsAcquired);
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, l.CurrentReadCount);
        r.Dispose();

        // Pre-cancelled throws even when free; invalid timeout throws before anything else.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await l.ReadLockAsync(TimeSpan.FromSeconds(1), cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await l.TryReadLockAsync(TimeSpan.Zero, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await l.ReadLockAsync(cts.Token));
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => { _ = l.ReadLockAsync(TimeSpan.FromMilliseconds(-2), cts.Token).Observe(); });
        Assert.Equal("timeout", ex.ParamName);
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = l.TryReadLockAsync(TimeSpan.MaxValue).Observe(); });

        Assert.False(l.IsReadHeld);
        Assert.False(l.IsWriteHeld);
        Assert.Equal(0, l.QueuedCount);
    }

    [Fact]
    public async Task Timeout_Write_Behaves_AsAsyncLock()
    {
        var time = new FakeTimeProvider();
        var l = new AsyncReaderWriterLock(time);
        var r1 = await l.ReadLockAsync();

        var throwing = l.WriteLockAsync(TimeSpan.FromSeconds(1)).Observe();
        var r2Task = l.ReadLockAsync().Observe();
        Assert.False(r2Task.IsCompleted);

        // The timed-out writer at the head leaves the queue and the reader behind it enters (I-6).
        time.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<TimeoutException>(() => throwing);
        Assert.True(r2Task.IsCompleted);
        var r2 = await r2Task;
        Assert.Equal(2, l.CurrentReadCount);

        var trying = l.TryWriteLockAsync(TimeSpan.FromSeconds(1)).Observe();
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False((await trying).IsAcquired);
        Assert.Equal(0, l.QueuedCount);

        var zero = l.WriteLockAsync(TimeSpan.Zero);
        Assert.True(zero.IsCompleted);
        await Assert.ThrowsAsync<TimeoutException>(async () => await zero);
        Assert.False((await l.TryWriteLockAsync(TimeSpan.Zero)).IsAcquired);
        Assert.Equal(0, l.QueuedCount);

        var granted = l.TryWriteLockAsync(TimeSpan.FromSeconds(1)).Observe();
        r1.Dispose();
        r2.Dispose();
        var w = await granted;
        Assert.True(w.IsAcquired);
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.True(l.IsWriteHeld);
        w.Dispose();

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await l.WriteLockAsync(TimeSpan.FromSeconds(1), cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await l.TryWriteLockAsync(TimeSpan.Zero, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await l.WriteLockAsync(cts.Token));
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => { _ = l.WriteLockAsync(TimeSpan.MinValue, cts.Token).Observe(); });
        Assert.Equal("timeout", ex.ParamName);
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = l.TryWriteLockAsync(TimeSpan.FromMilliseconds(0xFFFFFFFF)).Observe(); });

        Assert.False(l.IsReadHeld);
        Assert.False(l.IsWriteHeld);
        Assert.Equal(0, l.QueuedCount);
    }

    [Fact]
    public async Task CreateTimerThrows_WriterWithdrawn_NothingLeftQueued()
    {
        var time = new ThrowingTimeProvider();
        var l = new AsyncReaderWriterLock(time);
        var r1 = await l.ReadLockAsync();

        Assert.Throws<InvalidOperationException>(() => { _ = l.WriteLockAsync(TimeSpan.FromSeconds(1)).Observe(); });
        Assert.Throws<InvalidOperationException>(() => { _ = l.TryWriteLockAsync(TimeSpan.FromSeconds(1)).Observe(); });
        Assert.Equal(0, l.QueuedCount);

        // No writer left queued: a new reader enters immediately.
        Assert.True(l.TryReadLock(out var r2));
        r1.Dispose();
        r2.Dispose();
        Assert.True(l.TryWriteLock(out var w));
        w.Dispose();
    }

    [Fact]
    public async Task R14_RecursiveReadBehindWriter_IsDocumentedDeadlock()
    {
        var l = new AsyncReaderWriterLock();
        var outer = await l.ReadLockAsync();
        var writer = l.WriteLockAsync().Observe();

        // The holder of a read lock asks again while a writer is queued: the request queues behind the
        // writer, which waits for the outer read to be released — a documented deadlock (no recursion).
        var inner = l.ReadLockAsync().Observe();
        Assert.False(await TestUtil.CompletesWithin(inner, TimeSpan.FromMilliseconds(200)));
        Assert.False(writer.IsCompleted);

        // Clean up: releasing the outer read lets the writer, then the inner read, through.
        outer.Dispose();
        Assert.True(await TestUtil.CompletesWithin(writer, s_generous));
        (await writer).Dispose();
        Assert.True(await TestUtil.CompletesWithin(inner, s_generous));
        (await inner).Dispose();
        Assert.False(l.IsReadHeld);
        Assert.False(l.IsWriteHeld);
    }

    [Fact]
    public async Task Release_FromOtherThread_GrantsQueuedReaders()
    {
        var l = new AsyncReaderWriterLock();
        var w = await l.WriteLockAsync();
        var r1 = l.ReadLockAsync().Observe();
        var r2 = l.ReadLockAsync().Observe();

        Task releaseTask;
        using (ExecutionContext.SuppressFlow())
        {
            releaseTask = Task.Run(() => w.Dispose());
        }

        await releaseTask;
        Assert.True(await TestUtil.CompletesWithin(Task.WhenAll(r1, r2), s_generous));
        Assert.Equal(2, l.CurrentReadCount);
        (await r1).Dispose();
        (await r2).Dispose();
        Assert.False(l.IsReadHeld);
    }

    [Fact]
    public void Constructor_NullTimeProvider_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new AsyncReaderWriterLock(null!));
    }

    /// <summary>A time provider whose <c>CreateTimer</c> always throws.</summary>
    private sealed class ThrowingTimeProvider : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            throw new InvalidOperationException("CreateTimer failed (test).");
    }
}
