// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

// The runner's watchdog token is only used to unblock gates; lock waits take the library's unarmed path.
#pragma warning disable CA2016

using LockFob.HostScenarios;

namespace LockFob.Host.Ui;

/// <summary>
/// Scenarios for hosts with a UI thread (WinForms, WPF, MAUI). Host-neutral: each host passes a factory that starts
/// its own UI timer and returns a stopper. Every await resumes on the UI context (no <c>ConfigureAwait(false)</c>)
/// and is followed by <see cref="ScenarioEnvironment.AssertContext"/>.
/// </summary>
public static class UiScenarios
{
    public const string TimerKeepsTickingName = "Ui.TimerKeepsTicking";
    public const string BackgroundReleaseResumesOnUiName = "Ui.BackgroundReleaseResumesOnUi";
    public const string HoldAcrossUiAwaitsName = "Ui.HoldAcrossUiAwaits";

    private const int TimerRounds = 200;
    private const int BackgroundIterations = 20;
    private static readonly TimeSpan TimerInterval = TimeSpan.FromMilliseconds(10);

    /// <param name="startUiTimer">Starts a UI timer with the given interval that invokes the action on the UI thread
    /// on every tick; disposing the result stops it.</param>
    /// <remarks>An explicit array: CsWinRT (WinUI hosts) rejects collection expressions typed as a read-only interface.</remarks>
    public static IReadOnlyList<IScenario> Create(Func<TimeSpan, Action, IDisposable> startUiTimer) =>
        (IScenario[])[
            new Scenario(TimerKeepsTickingName, (env, ct) => TimerKeepsTickingAsync(env, startUiTimer, ct)),
            new Scenario(BackgroundReleaseResumesOnUiName, BackgroundReleaseResumesOnUiAsync),
            new Scenario(HoldAcrossUiAwaitsName, HoldAcrossUiAwaitsAsync),
        ];

    /// <summary>
    /// <see cref="TimerRounds"/> pool-to-UI hand-offs of one AsyncLock with a 10 ms UI timer running. The wait queue
    /// alternates pool holder, UI waiter, pool holder, UI waiter, ...: in round i a thread-pool task issues its wait,
    /// then the UI thread queues waiter i directly behind it. Once the pool task holds the lock and UI waiter i is
    /// queued, the pool task arms the timer and keeps holding until the next UI tick, which can only be pumped while
    /// UI waiter i is outstanding; then it releases from the pool, handing the lock to the UI waiter. So every round
    /// is a pool-to-UI release preceded by a tick on the UI thread while a UI waiter was queued. A UI thread that
    /// blocked while waiting, or was starved during release and resumption, would stop ticking and the scenario would
    /// never finish: the orchestrator's host-process timeout then kills and fails the host (the runner's own watchdog
    /// continues on the UI context, so it cannot fire in that case). No elapsed time is measured.
    /// </summary>
    private static async Task TimerKeepsTickingAsync(ScenarioEnvironment env, Func<TimeSpan, Action, IDisposable> startUiTimer,
        CancellationToken cancellationToken)
    {
        var l = new AsyncLock();
        int inside = 0;
        int uiOutstanding = 0;
        int ticksWhileUiWaiting = 0; // UI thread only
        TaskCompletionSource<bool>? armed = null; // set by the current pool holder, completed by the next UI tick
        var pool = new Task[TimerRounds];
        var ui = new Task[TimerRounds];

        // Cancelled when the scenario fails part-way, so pool holders still parked on uiQueued or on a tick are released.
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
        using (startUiTimer(TimerInterval, OnTick))
        {
            for (int i = 0; i < TimerRounds; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var issued = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var uiQueued = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                pool[i] = Task.Run(() => PoolHolderAsync(issued, uiQueued));

                // A pool fault before its wait was issued surfaces here at once, with its message.
                await Task.WhenAny(issued.Task, pool[i]);
                env.AssertContext();
                if (pool[i].IsFaulted)
                    await pool[i];

                Interlocked.Increment(ref uiOutstanding);
                ui[i] = UiWaiterAsync();
                if (ui[i].IsFaulted)
                {
                    // UI waiter i finds the lock free only when pool holder i gave it up early, i.e. faulted after
                    // acquiring (say, in its exclusion check): that fault is the root cause, so it surfaces first.
                    // A pool holder that has not finished is still holding and waiting for uiQueued, which is only set
                    // below, so awaiting it would hang: the UI fault is then the one to report.
                    if (pool[i].IsCompleted)
                    {
                        env.AssertContext();
                        await pool[i];
                    }
                    await ui[i];
                }
                uiQueued.TrySetResult(true);
            }

            await WhenAllSurfacingFirstFault(pool, ui);
            env.AssertContext();
        }
        }
        catch
        {
            abort.Cancel();
            throw;
        }

        Check.Equal(TimerRounds, ticksWhileUiWaiting, "UI ticks pumped while a pool holder kept a UI waiter queued");
        Check.Equal(0, Volatile.Read(ref uiOutstanding), "UI waiters outstanding at the end");
        Check.Equal(0, Volatile.Read(ref inside), "holders inside at the end");
        CheckClean(l);

        void OnTick()
        {
            if (Volatile.Read(ref uiOutstanding) == 0)
                return;
            TaskCompletionSource<bool>? tick = Interlocked.Exchange(ref armed, null);
            if (tick is not null)
            {
                ticksWhileUiWaiting++;
                tick.TrySetResult(true);
            }
        }

        async Task PoolHolderAsync(TaskCompletionSource<bool> issued, TaskCompletionSource<bool> uiQueued)
        {
            ValueTask<AsyncLock.Releaser> wait = l.LockAsync();
            issued.TrySetResult(true);
            using (await wait)
            {
                Check.Equal(1, Interlocked.Increment(ref inside), "holders inside the lock (pool holder)");
                await WaitAsync(uiQueued.Task, abort.Token);
                var tick = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Check.True(Interlocked.CompareExchange(ref armed, tick, null) is null, "only one pool holder arms the timer");
                await WaitAsync(tick.Task, abort.Token);
                Check.Equal(1, Volatile.Read(ref inside), "holders inside the lock (pool holder, after the tick)");
                Interlocked.Decrement(ref inside);
            } // released on the thread pool: hands the lock to the queued UI waiter
        }

        async Task UiWaiterAsync()
        {
            ValueTask<AsyncLock.Releaser> wait = l.LockAsync();
            Check.False(wait.IsCompleted, "UI waiter queued behind the pool holder");
            using (await wait)
            {
                env.AssertContext();
                Check.Equal(1, Interlocked.Increment(ref inside), "holders inside the lock (UI waiter)");
                Interlocked.Decrement(ref inside);
                Interlocked.Decrement(ref uiOutstanding);
            }
        }
    }

    /// <summary>Awaits every task; the first fault (in completion order) is rethrown as soon as it happens.</summary>
    private static async Task WhenAllSurfacingFirstFault(params Task[][] groups)
    {
        var remaining = new List<Task>();
        foreach (Task[] group in groups)
            remaining.AddRange(group);
        while (remaining.Count > 0)
        {
            Task done = await Task.WhenAny(remaining);
            remaining.Remove(done);
            await done;
        }
    }

    /// <summary>Awaits <paramref name="task"/> (rethrowing its fault), or throws when the scenario is cancelled.</summary>
    private static async Task WaitAsync(Task task, CancellationToken cancellationToken)
    {
        if (!task.IsCompleted)
        {
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => cancelled.TrySetCanceled()))
                await Task.WhenAny(task, cancelled.Task);
        }
        cancellationToken.ThrowIfCancellationRequested();
        await task;
    }

    /// <summary>The UI awaits a lock held by a thread-pool task; the release from the pool resumes the UI on the UI thread.</summary>
    private static async Task BackgroundReleaseResumesOnUiAsync(ScenarioEnvironment env, CancellationToken cancellationToken)
    {
        var l = new AsyncLock();
        for (int i = 0; i < BackgroundIterations; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int inside = 0;
            var acquired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration reg = cancellationToken.Register(() =>
            {
                acquired.TrySetCanceled();
                release.TrySetCanceled();
            });

            Task holder = Task.Run(async () =>
            {
                using (await l.LockAsync())
                {
                    Check.Equal(1, Interlocked.Increment(ref inside), "holders inside the lock (pool holder)");
                    acquired.TrySetResult(true);
                    await release.Task;
                    Interlocked.Decrement(ref inside);
                }
            });

            // A holder fault before it signalled surfaces here at once, with its message.
            await Task.WhenAny(acquired.Task, holder);
            env.AssertContext();
            if (holder.IsFaulted)
                await holder;
            ValueTask<AsyncLock.Releaser> wait = l.LockAsync();
            Check.False(wait.IsCompleted, "UI waiter queued behind the pool holder");
            release.TrySetResult(true); // the holder resumes and releases on the thread pool
            using (await wait)
            {
                env.AssertContext();
                Check.Equal(1, Interlocked.Increment(ref inside), "holders inside the lock (UI waiter)");
                Interlocked.Decrement(ref inside);
            }
            await holder;
            env.AssertContext();
        }
        CheckClean(l);
    }

    /// <summary>
    /// The UI thread holds the write lock across UI awaits while a pool reader waits; the reader gets in only after
    /// the UI released it.
    /// </summary>
    private static async Task HoldAcrossUiAwaitsAsync(ScenarioEnvironment env, CancellationToken cancellationToken)
    {
        var l = new AsyncReaderWriterLock();
        int writerReleased = 0;
        AsyncReaderWriterLock.WriteReleaser writer = await l.WriteLockAsync();
        env.AssertContext();
        Check.True(writer.IsAcquired, "write lock acquired on the UI thread");

        var readerQueued = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration reg = cancellationToken.Register(() => readerQueued.TrySetCanceled());
        Task<bool> reader = Task.Run(async () =>
        {
            ValueTask<AsyncReaderWriterLock.ReadReleaser> wait = l.ReadLockAsync();
            readerQueued.TrySetResult(!wait.IsCompleted);
            using (await wait)
                return Volatile.Read(ref writerReleased) == 1;
        });

        Check.True(await readerQueued.Task, "pool reader queued behind the UI writer");
        env.AssertContext();

        await Task.Delay(1);
        env.AssertContext();
        Check.True(l.IsWriteHeld, "write lock held across await Task.Delay");
        Check.False(reader.IsCompleted, "reader still waiting after await Task.Delay");

        await Task.Yield();
        env.AssertContext();
        Check.True(l.IsWriteHeld, "write lock held across await Task.Yield");
        Check.False(reader.IsCompleted, "reader still waiting after await Task.Yield");

        Volatile.Write(ref writerReleased, 1);
        writer.Dispose();
        Check.True(await reader, "reader acquired only after the UI writer released");
        env.AssertContext();

        Check.Equal(0, l.CurrentReadCount, "CurrentReadCount at the end");
        Check.False(l.IsWriteHeld, "write released at the end");
        Check.True(l.TryWriteLock(out AsyncReaderWriterLock.WriteReleaser w), "TryWriteLock succeeds at the end (no waiter left)");
        w.Dispose();
    }

    private static void CheckClean(AsyncLock l)
    {
        Check.False(l.IsHeld, "AsyncLock released at the end");
        Check.True(l.TryLock(out AsyncLock.Releaser r), "TryLock succeeds at the end (no waiter left)");
        r.Dispose();
        Check.False(l.IsHeld, "AsyncLock released after the final TryLock");
    }
}
