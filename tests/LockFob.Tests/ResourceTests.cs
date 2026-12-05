// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using Microsoft.Extensions.Time.Testing;

// These tests choose their tokens deliberately (none, or a specific CTS): passing TestContext's token
// would change which path (armed or not) a wait takes.
#pragma warning disable xUnit1051

namespace LockFob.Tests;

/// <summary>
/// Resource retention: nothing the locks attach to a wait (queue node, cancellation registration, timeout timer,
/// keyed entry) outlives the wait. Objects whose lifetime is checked are allocated in non-inlined helpers so no
/// local of the test method keeps them reachable, then the test asserts they are collected while the lock (and the
/// token source, where relevant) is still alive.
/// </summary>
public class ResourceTests
{
    private static readonly TimeSpan s_generous = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan s_long = TimeSpan.FromHours(1);

    /// <summary>Review Focus 5: 100,000 cancelled waiters leave nothing reachable from the lock.</summary>
    [Fact]
    public async Task MassCancellation_WaitersCollectable()
    {
        const int Count = 100_000;
        var l = new AsyncLock();
        var holder = await l.LockAsync();

        var refs = CreateAndCancelWaiters(l, Count);

        Assert.Equal(0, l.QueuedCount);
        Assert.Equal(0, CountAliveAfterCollect(refs));

        holder.Dispose();
        Assert.True(l.TryLock(out var r));
        r.Dispose();
        GC.KeepAlive(l);
    }

    /// <summary>
    /// Checks that nothing retains the awaiting code's captured execution context after the wait ends: a large object
    /// held in an <see cref="AsyncLocal{T}"/> of the waiting flow is collectable once the wait is cancelled, while the
    /// lock, the holder and the token source are all still alive. A positive control first checks that the object is
    /// still alive while the wait is pending (the pending await legitimately holds the context). This does not
    /// establish by itself which internal mechanism avoids the capture.
    /// </summary>
    [Fact]
    public async Task CancelledWaiter_ReleasesCapturedExecutionContext()
    {
        var l = new AsyncLock();
        var holder = await l.LockAsync();
        using var cts = new CancellationTokenSource();

        var (observed, payload) = StartWaitInOwnContext(l, cts.Token);
        Assert.Equal(1, l.QueuedCount);

        // Positive control: while the wait is pending, the payload is reachable through the awaiting flow's context.
        Assert.Equal(1, CountAliveAfterCollect([payload]));

        cts.Cancel();
        Assert.True(await TestUtil.CompletesWithin(observed!, s_generous));
        Assert.True(await observed!);
        Assert.Equal(0, l.QueuedCount);

        // The observer is the caller's own code, not the lock's: drop it (its completed task may still refer to the
        // context it ran in), so that only what the lock, the holder and the token source keep is left. This
        // continuation may also have run inline under the observer's completion, whose frames (still holding its
        // context) unwind only after we yield: retry the collection across short delays.
        observed = null;

        Assert.Equal(0, await CountAliveAfterCollectAsync([payload]));

        holder.Dispose();
        GC.KeepAlive(l);
        GC.KeepAlive(cts);
    }

    /// <summary>
    /// Once every holder and waiter of a key is gone (granted and released, or cancelled), the keyed lock no longer
    /// references the key object.
    /// </summary>
    [Fact]
    public void KeyedEntry_KeyCollectableAfterRelease()
    {
        var l = new AsyncKeyedLock<object>();

        var key = UseKeyAndRelease(l);

        Assert.Equal(0, l.Count);
        Assert.Equal(0, CountAliveAfterCollect([key]));
        GC.KeepAlive(l);
    }

    /// <summary>
    /// After storms of granted and cancelled waits (each armed with a long timeout and a token) on every primitive,
    /// every timer that was created has been disposed, advancing time past every timeout fires no timer callback (so
    /// no abort runs), and no waiter is still reachable from a token source that is never cancelled (its
    /// registrations were all removed).
    /// </summary>
    /// <remarks>
    /// <see cref="CancellationTokenSource"/> exposes no count of its registrations, so "the callback count returns to
    /// zero" is checked through reachability: a registration that was not removed would keep its waiter (and the
    /// waiter's task) alive from the still-alive, never-cancelled source.
    /// </remarks>
    [Fact]
    public void Timers_And_Registrations_Disposed()
    {
        var time = new CountingTimeProvider();
        using var shared = new CancellationTokenSource();
        var refs = new List<WeakReference>();

        var mutex = new AsyncLock(time);
        Storm((t, ct) => mutex.LockAsync(t, ct).Observe(), refs, shared.Token);

        var keyed = new AsyncKeyedLock<string>(null, time);
        Storm((t, ct) => keyed.LockAsync("k", t, ct).Observe(), refs, shared.Token);
        Assert.Equal(0, keyed.Count);

        var rw = new AsyncReaderWriterLock(time);
        Storm((t, ct) => rw.WriteLockAsync(t, ct).Observe(), refs, shared.Token);
        Storm((t, ct) => rw.UpgradeableReadLockAsync(t, ct).Observe(), refs, shared.Token);

        var reentrant = new ReentrantAsyncLock(time);
        Storm((t, ct) => reentrant.LockAsync(t, ct).Observe(), refs, shared.Token);

        Assert.True(time.TimersCreated > 0);
        Assert.Equal(time.TimersCreated, time.TimersDisposed);

        time.Inner.Advance(s_long + s_long);
        Assert.Equal(0, time.CallbacksFired);

        Assert.Equal(0, CountAliveAfterCollect(refs));
        Assert.False(shared.IsCancellationRequested);
        GC.KeepAlive(mutex);
        GC.KeepAlive(keyed);
        GC.KeepAlive(rw);
        GC.KeepAlive(reentrant);
    }

    /// <summary>
    /// F7 / K3: the primitives own no unmanaged or disposable state (registrations and timers belong to waits and
    /// are released with them), so none of them is disposable.
    /// </summary>
    [Fact]
    public void F7_K3_Primitives_AreNotDisposable()
    {
        Type[] primitives =
        [
            typeof(AsyncLock),
            typeof(AsyncKeyedLock<>),
            typeof(AsyncReaderWriterLock),
            typeof(ReentrantAsyncLock),
        ];

        Assert.All(primitives, t =>
        {
            Assert.False(typeof(IDisposable).IsAssignableFrom(t), $"{t.Name} implements IDisposable");
            Assert.DoesNotContain(t.GetInterfaces(), i => i.FullName == "System.IAsyncDisposable");
        });
    }

    /// <summary>
    /// Collects up to a few times (finalizers may release more objects) and returns how many targets are still alive.
    /// </summary>
    private static int CountAliveAfterCollect(IReadOnlyList<WeakReference> refs)
    {
        int alive = refs.Count;
        for (int attempt = 0; attempt < 5 && alive != 0; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            alive = refs.Count(r => r.IsAlive);
        }

        return alive;
    }

    /// <summary>
    /// As <see cref="CountAliveAfterCollect"/>, but retries for up to about a second with short delays in between,
    /// for targets that other threads' stacks may still reach for a moment.
    /// </summary>
    private static async Task<int> CountAliveAfterCollectAsync(IReadOnlyList<WeakReference> refs)
    {
        int alive = CountAliveAfterCollect(refs);
        for (int attempt = 0; attempt < 50 && alive != 0; attempt++)
        {
            await Task.Delay(20);
            alive = CountAliveAfterCollect(refs);
        }

        return alive;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] CreateAndCancelWaiters(AsyncLock l, int count)
    {
        var refs = new WeakReference[count];
        using (var cts = new CancellationTokenSource())
        {
            for (int i = 0; i < count; i++)
            {
                // The waiter itself (not a task made from it): cancelled and never read, it must not stay reachable.
                refs[i] = new WeakReference(ObservedExtensions.SourceOf(l.LockAsync(cts.Token)));
            }

            Assert.Equal(count, l.QueuedCount);

            // The callbacks run synchronously: every waiter is dequeued and cancelled when Cancel returns.
            cts.Cancel();
        }

        Assert.Equal(0, l.QueuedCount);
        return refs;
    }

    /// <summary>
    /// Starts, in a child execution context whose <see cref="AsyncLocal{T}"/> holds a large payload, a wait (armed with
    /// a token and a timeout) awaited by an async method. Returns that method's task (true once it observed the
    /// cancellation) and a weak reference to the payload. The caller's own context never sees the payload.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (Task<bool> Observed, WeakReference Payload) StartWaitInOwnContext(AsyncLock l, CancellationToken ct)
    {
        var local = new AsyncLocal<byte[]>();
        var payload = new byte[4 * 1024 * 1024];
        var weak = new WeakReference(payload);
        Task<bool>? observed = null;

        var context = ExecutionContext.Capture()!;
        ExecutionContext.Run(
            context,
            _ =>
            {
                local.Value = payload;
                observed = ObserveCancellation(l.LockAsync(TimeSpan.FromHours(1), ct));
            },
            null);

        Assert.Null(local.Value);
        return (observed!, weak);

        static async Task<bool> ObserveCancellation(ValueTask<AsyncLock.Releaser> wait)
        {
            try
            {
                (await wait.ConfigureAwait(false)).Dispose();
                return false;
            }
            catch (OperationCanceledException)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// Holds a fresh key, queues a waiter that is cancelled and another that is granted, releases everything and
    /// returns a weak reference to the key.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference UseKeyAndRelease(AsyncKeyedLock<object> l)
    {
        var key = new object();
        Assert.True(l.TryLock(key, out var holder));

        using (var cts = new CancellationTokenSource())
        {
            var cancelled = l.LockAsync(key, TimeSpan.FromHours(1), cts.Token).Observe();
            var granted = l.LockAsync(key, TimeSpan.FromHours(1)).Observe();
            cts.Cancel();
            Assert.Equal(TaskStatus.Canceled, cancelled.Status);

            holder.Dispose();
            Assert.Equal(TaskStatus.RanToCompletion, granted.Status);
            granted.Result.Dispose();
        }

        Assert.Equal(0, l.Count);
        return new WeakReference(key);
    }

    /// <summary>
    /// Fifty rounds of: hold, queue eight waits armed with a long timeout (even ones observe <paramref name="shared"/>
    /// and are granted in turn, odd ones observe their own source and are cancelled), release. Everything completes
    /// synchronously on this thread. Records a weak reference to every waiter task.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Storm<T>(Func<TimeSpan, CancellationToken, Observed<T>> acquire, List<WeakReference> refs, CancellationToken shared)
        where T : IDisposable
    {
        for (int round = 0; round < 50; round++)
        {
            var holder = acquire(Timeout.InfiniteTimeSpan, CancellationToken.None);
            Assert.Equal(TaskStatus.RanToCompletion, holder.Status);

            var granted = new List<Observed<T>>();
            var cancelled = new List<(Observed<T> Task, CancellationTokenSource Source)>();
            for (int i = 0; i < 8; i++)
            {
                if (i % 2 == 0)
                {
                    granted.Add(acquire(s_long, shared));
                }
                else
                {
                    var source = new CancellationTokenSource();
                    cancelled.Add((acquire(s_long, source.Token), source));
                }
            }

            foreach (var (task, source) in cancelled)
            {
                source.Cancel();
                source.Dispose();
                Assert.Equal(TaskStatus.Canceled, task.Status);
                refs.Add(new WeakReference(task));
            }

            holder.Result.Dispose();
            foreach (var task in granted)
            {
                Assert.Equal(TaskStatus.RanToCompletion, task.Status);
                task.Result.Dispose();
                refs.Add(new WeakReference(task));
            }
        }
    }

    /// <summary>
    /// Wraps a <see cref="FakeTimeProvider"/>: counts created and disposed timers, and timer callbacks that fire.
    /// </summary>
    private sealed class CountingTimeProvider : TimeProvider
    {
        private int _timersCreated;
        private int _timersDisposed;
        private int _callbacksFired;

        internal FakeTimeProvider Inner { get; } = new();

        internal int TimersCreated => Volatile.Read(ref _timersCreated);

        internal int TimersDisposed => Volatile.Read(ref _timersDisposed);

        internal int CallbacksFired => Volatile.Read(ref _callbacksFired);

        public override long TimestampFrequency => Inner.TimestampFrequency;

        public override DateTimeOffset GetUtcNow() => Inner.GetUtcNow();

        public override long GetTimestamp() => Inner.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Increment(ref _timersCreated);
            var inner = Inner.CreateTimer(
                s =>
                {
                    Interlocked.Increment(ref _callbacksFired);
                    callback(s);
                },
                state,
                dueTime,
                period);
            return new CountingTimer(inner, this);
        }

        private sealed class CountingTimer(ITimer inner, CountingTimeProvider owner) : ITimer
        {
            private int _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Increment(ref owner._timersDisposed);
                }

                inner.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return default;
            }
        }
    }
}
