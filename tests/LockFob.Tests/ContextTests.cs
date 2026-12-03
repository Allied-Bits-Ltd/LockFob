// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

// These tests choose their tokens deliberately (none, or a specific CTS): passing TestContext's token
// would change which path (armed or not) a wait takes.
#pragma warning disable xUnit1051

namespace LockFob.Tests;

/// <summary>
/// Ruling R11: the primitives make no assumption about the context their callers run in. Small scenarios for every
/// primitive (contention, cancellation, timeout, nesting/upgrade) run under a single-threaded
/// <see cref="SynchronizationContext"/> and under a non-default <see cref="TaskScheduler"/>; every continuation must
/// come back to that context, and every scenario must complete (bounded).
/// </summary>
public class ContextTests
{
    private static readonly TimeSpan s_bound = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task R11_FullSuiteScenarios_UnderSingleThreadedContext()
    {
        var run = SingleThreadedSynchronizationContext.Run(context =>
            ContextScenarios.RunAllAsync(() =>
            {
                Assert.Same(context, SynchronizationContext.Current);
                Assert.Equal(context.ThreadId, Environment.CurrentManagedThreadId);
            }));

        Assert.True(await TestUtil.CompletesWithin(run, s_bound));
        await run;
    }

    [Fact]
    public async Task R11_FullSuiteScenarios_UnderCustomTaskScheduler()
    {
        var pair = new ConcurrentExclusiveSchedulerPair();
        var scheduler = pair.ExclusiveScheduler;
        var run = Task.Factory.StartNew(
            () => ContextScenarios.RunAllAsync(() =>
            {
                Assert.Same(scheduler, TaskScheduler.Current);
                Assert.Null(SynchronizationContext.Current);
            }),
            CancellationToken.None,
            TaskCreationOptions.None,
            scheduler).Unwrap();

        Assert.True(await TestUtil.CompletesWithin(run, s_bound));
        await run;

        pair.Complete();
        Assert.True(await TestUtil.CompletesWithin(pair.Completion, s_bound));
    }
}

/// <summary>
/// Smoke scenarios for all four primitives. Every await resumes on the ambient context (no
/// <c>ConfigureAwait(false)</c>), and <c>assertContext</c> checks after each one that it did.
/// </summary>
internal static class ContextScenarios
{
    private const int Workers = 4;
    private const int Rounds = 10;

    internal static async Task RunAllAsync(Action assertContext)
    {
        assertContext();
        await AsyncLockAsync(assertContext);
        assertContext();
        await ReaderWriterAsync(assertContext);
        assertContext();
        await KeyedAsync(assertContext);
        assertContext();
        await ReentrantAsync(assertContext);
        assertContext();
    }

    private static async Task AsyncLockAsync(Action assertContext)
    {
        var l = new AsyncLock();
        int inside = 0;
        await Task.WhenAll(Enumerable.Range(0, Workers).Select(_ => Worker()));
        assertContext();
        Assert.False(l.IsHeld);

        // Cancellation and timeout of a queued wait.
        var holder = await l.LockAsync();
        assertContext();
        using (var cts = new CancellationTokenSource())
        {
            var cancelled = l.LockAsync(cts.Token).AsTask();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
            assertContext();
        }

        var timedOut = await l.TryLockAsync(TimeSpan.FromMilliseconds(20));
        assertContext();
        Assert.False(timedOut.IsAcquired);

        var next = l.LockAsync().AsTask();
        holder.Dispose();
        (await next).Dispose();
        assertContext();
        Assert.False(l.IsHeld);

        async Task Worker()
        {
            for (int i = 0; i < Rounds; i++)
            {
                using (await l.LockAsync())
                {
                    assertContext();
                    Assert.Equal(1, ++inside);
                    await Task.Yield();
                    assertContext();
                    inside--;
                }
            }
        }
    }

    private static async Task ReaderWriterAsync(Action assertContext)
    {
        var l = new AsyncReaderWriterLock();
        int readers = 0;
        int writers = 0;
        await Task.WhenAll(Enumerable.Range(0, Workers).Select(i => i % 2 == 0 ? Reader() : Writer()));
        assertContext();
        Assert.False(l.IsReadHeld);
        Assert.False(l.IsWriteHeld);

        // Upgrade waits for a reader; downgrade; timeout of a queued writer.
        var u = await l.UpgradeableReadLockAsync();
        assertContext();
        var r = await l.ReadLockAsync();
        assertContext();
        var upgrade = u.UpgradeAsync().AsTask();
        Assert.False(upgrade.IsCompleted);
        r.Dispose();
        var w = await upgrade;
        assertContext();
        Assert.True(l.IsWriteHeld);
        w.Dispose();
        u.Dispose();

        var writer = await l.WriteLockAsync();
        assertContext();
        var timedOut = await l.TryReadLockAsync(TimeSpan.FromMilliseconds(20));
        assertContext();
        Assert.False(timedOut.IsAcquired);
        var read = writer.DowngradeToRead();
        Assert.True(l.IsReadHeld);
        read.Dispose();
        Assert.False(l.IsReadHeld);

        async Task Reader()
        {
            for (int i = 0; i < Rounds; i++)
            {
                using (await l.ReadLockAsync())
                {
                    assertContext();
                    Interlocked.Increment(ref readers);
                    Assert.Equal(0, Volatile.Read(ref writers));
                    await Task.Yield();
                    assertContext();
                    Interlocked.Decrement(ref readers);
                }
            }
        }

        async Task Writer()
        {
            for (int i = 0; i < Rounds; i++)
            {
                using (await l.WriteLockAsync())
                {
                    assertContext();
                    Assert.Equal(1, Interlocked.Increment(ref writers));
                    Assert.Equal(0, Volatile.Read(ref readers));
                    await Task.Yield();
                    assertContext();
                    Interlocked.Decrement(ref writers);
                }
            }
        }
    }

    private static async Task KeyedAsync(Action assertContext)
    {
        var l = new AsyncKeyedLock<int>();
        var inside = new int[2];
        await Task.WhenAll(Enumerable.Range(0, Workers).Select(i => Worker(i % 2)));
        assertContext();
        Assert.Equal(0, l.Count);

        var holder = await l.LockAsync(1);
        assertContext();
        using (var cts = new CancellationTokenSource())
        {
            var cancelled = l.LockAsync(1, cts.Token).AsTask();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
            assertContext();
        }

        var timedOut = await l.TryLockAsync(1, TimeSpan.FromMilliseconds(20));
        assertContext();
        Assert.False(timedOut.IsAcquired);
        holder.Dispose();
        Assert.Equal(0, l.Count);

        async Task Worker(int key)
        {
            for (int i = 0; i < Rounds; i++)
            {
                using (await l.LockAsync(key))
                {
                    assertContext();
                    Assert.Equal(1, Interlocked.Increment(ref inside[key]));
                    await Task.Yield();
                    assertContext();
                    Interlocked.Decrement(ref inside[key]);
                }
            }
        }
    }

    private static async Task ReentrantAsync(Action assertContext)
    {
        var l = new ReentrantAsyncLock();
        int inside = 0;
        await Task.WhenAll(Enumerable.Range(0, Workers).Select(_ => Worker()));
        assertContext();
        Assert.False(l.IsHeld);

        // Deferred release: a stranger waits for the parent's active child, a cancelled nested wait leaves.
        var parent = await l.LockAsync();
        assertContext();
        var child = await parent.LockNestedAsync();
        assertContext();
        var stranger = l.LockAsync().AsTask();
        using (var cts = new CancellationTokenSource())
        {
            var cancelled = parent.LockNestedAsync(cts.Token).AsTask();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
            assertContext();
        }

        var timedOut = await parent.TryLockNestedAsync(TimeSpan.FromMilliseconds(20));
        assertContext();
        Assert.Null(timedOut);
        parent.Dispose();
        Assert.False(stranger.IsCompleted);
        child.Dispose();
        (await stranger).Dispose();
        assertContext();
        Assert.False(l.IsHeld);

        async Task Worker()
        {
            for (int i = 0; i < Rounds; i++)
            {
                using var scope = await l.LockAsync();
                assertContext();
                Assert.Equal(1, ++inside);
                using (await scope.LockNestedAsync())
                {
                    assertContext();
                    await Task.Yield();
                    assertContext();
                }

                inside--;
            }
        }
    }
}

/// <summary>
/// A minimal single-threaded <see cref="SynchronizationContext"/>: posted callbacks run one at a time, in order, on
/// one dedicated thread that pumps until the body's task completes.
/// </summary>
internal sealed class SingleThreadedSynchronizationContext : SynchronizationContext
{
    private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();
    private readonly object _gate = new();
    private bool _completed;

    private SingleThreadedSynchronizationContext()
    {
    }

    /// <summary>Gets the managed thread id of the pumping thread.</summary>
    internal int ThreadId { get; private set; }

    /// <summary>
    /// Runs <paramref name="body"/> on a new thread under a new context and pumps until its task completes. The
    /// returned task completes (on the thread pool) with the body's outcome.
    /// </summary>
    internal static Task Run(Func<SingleThreadedSynchronizationContext, Task> body)
    {
        var context = new SingleThreadedSynchronizationContext();
        var done = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            context.ThreadId = Environment.CurrentManagedThreadId;
            SetSynchronizationContext(context);
            Task task;
            try
            {
                task = body(context);
            }
#pragma warning disable CA1031 // Do not catch general exception types: reported through the returned task.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                task = Task.FromException(ex);
            }

            _ = task.ContinueWith(_ => context.Complete(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            Exception? pumpFailure = context.Pump();

            if (pumpFailure is not null)
            {
                done.TrySetException(pumpFailure);
            }
            else if (task.IsFaulted)
            {
                done.TrySetException(task.Exception!.InnerExceptions);
            }
            else if (task.IsCanceled)
            {
                done.TrySetCanceled();
            }
            else
            {
                done.TrySetResult(null);
            }
        })
        {
            IsBackground = true,
            Name = "SingleThreadedSynchronizationContext",
        };
        thread.Start();
        return done.Task;
    }

    public override void Post(SendOrPostCallback d, object? state)
    {
        lock (_gate)
        {
            _queue.Enqueue((d, state));
            Monitor.Pulse(_gate);
        }
    }

    public override void Send(SendOrPostCallback d, object? state) =>
        throw new NotSupportedException("Synchronous Send is not supported by this test context.");

    public override SynchronizationContext CreateCopy() => this;

    private void Complete()
    {
        lock (_gate)
        {
            _completed = true;
            Monitor.Pulse(_gate);
        }
    }

    /// <summary>Runs posted callbacks until completed and drained; returns the first callback exception, if any.</summary>
    private Exception? Pump()
    {
        while (true)
        {
            (SendOrPostCallback Callback, object? State) item;
            lock (_gate)
            {
                while (_queue.Count == 0 && !_completed)
                {
                    Monitor.Wait(_gate);
                }

                if (_queue.Count == 0)
                {
                    return null;
                }

                item = _queue.Dequeue();
            }

            try
            {
                item.Callback(item.State);
            }
#pragma warning disable CA1031 // Do not catch general exception types: reported through the returned task.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                return ex;
            }
        }
    }
}
