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

    private const int TimerWaiters = 200;
    private const int TimerHolderRounds = 200;
    private const int BackgroundIterations = 20;
    private static readonly TimeSpan TimerInterval = TimeSpan.FromMilliseconds(10);

    /// <param name="startUiTimer">Starts a UI timer with the given interval that invokes the action on the UI thread
    /// on every tick; disposing the result stops it.</param>
    public static IReadOnlyList<IScenario> Create(Func<TimeSpan, Action, IDisposable> startUiTimer) =>
        [
            new Scenario(TimerKeepsTickingName, (env, ct) => TimerKeepsTickingAsync(env, startUiTimer, ct)),
            new Scenario(BackgroundReleaseResumesOnUiName, BackgroundReleaseResumesOnUiAsync),
            new Scenario(HoldAcrossUiAwaitsName, HoldAcrossUiAwaitsAsync),
        ];

    /// <summary>
    /// A UI timer counts ticks while <see cref="TimerWaiters"/> waiters queue on the UI thread for an AsyncLock that a
    /// thread-pool task holds and releases <see cref="TimerHolderRounds"/> times. Only ticks that arrive while the
    /// run is active and UI waiters are still outstanding are counted. The holder's first hold lasts until such a
    /// tick has been seen, so a UI thread that blocked while waiting would never tick and the scenario would hit the
    /// runner's watchdog instead of passing; no elapsed time is measured.
    /// </summary>
    private static async Task TimerKeepsTickingAsync(ScenarioEnvironment env, Func<TimeSpan, Action, IDisposable> startUiTimer,
        CancellationToken cancellationToken)
    {
        var l = new AsyncLock();
        int inside = 0;
        int pending = TimerWaiters;
        bool running = false; // UI thread only
        int ticksDuringRun = 0; // UI thread only
        var tickedWhilePending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var holderHolds = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration reg = cancellationToken.Register(() =>
        {
            tickedWhilePending.TrySetCanceled();
            holderHolds.TrySetCanceled();
        });

        using (startUiTimer(TimerInterval, OnTick))
        {
            Task holder = Task.Run(async () =>
            {
                for (int i = 0; i < TimerHolderRounds; i++)
                {
                    using (await l.LockAsync())
                    {
                        Check.Equal(1, Interlocked.Increment(ref inside), "holders inside the lock (pool holder)");
                        if (i == 0)
                        {
                            holderHolds.TrySetResult(true);
                            await tickedWhilePending.Task;
                        }
                        Interlocked.Decrement(ref inside);
                    }
                }
            });

            await holderHolds.Task;
            env.AssertContext();
            running = true;
            var waiters = new Task[TimerWaiters];
            for (int i = 0; i < waiters.Length; i++)
                waiters[i] = WaiterAsync();

            await Task.WhenAll(waiters);
            env.AssertContext();
            running = false;
            await holder;
            env.AssertContext();
        }

        Check.True(ticksDuringRun > 0, "UI timer ticked while UI waiters were queued");
        Check.Equal(0, Volatile.Read(ref pending), "UI waiters outstanding at the end");
        Check.Equal(0, Volatile.Read(ref inside), "holders inside at the end");
        CheckClean(l);

        void OnTick()
        {
            if (running && Volatile.Read(ref pending) > 0)
            {
                ticksDuringRun++;
                tickedWhilePending.TrySetResult(true);
            }
        }

        async Task WaiterAsync()
        {
            ValueTask<AsyncLock.Releaser> wait = l.LockAsync();
            Check.False(wait.IsCompleted, "UI waiter queued behind the pool holder");
            using (await wait)
            {
                env.AssertContext();
                Check.Equal(1, Interlocked.Increment(ref inside), "holders inside the lock (UI waiter)");
                Interlocked.Decrement(ref inside);
                Interlocked.Decrement(ref pending);
            }
        }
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

            await acquired.Task;
            env.AssertContext();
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
