// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using Microsoft.Extensions.Hosting;

namespace LockFob.Host.Worker;

/// <summary>
/// Holds the AsyncLock and the reader-writer write lock from host start. After the host begins stopping it waits until
/// every queued waiter has ended (so that none can legitimately take the lock first) and then releases.
/// </summary>
internal sealed class HolderService(WorkerState state) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            AsyncLock.Releaser lockHandle = await state.ShutdownLock.LockAsync(CancellationToken.None).ConfigureAwait(false);
            AsyncReaderWriterLock.WriteReleaser writeHandle = await state.ShutdownRw.WriteLockAsync(CancellationToken.None).ConfigureAwait(false);
            state.HolderReady.TrySetResult();

            // Ends only when the host begins stopping (stoppingToken is the only way out of an infinite delay).
            try
            {
                await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            // Watchdog only: a waiter that never ends would be let in by the release, which is then reported.
            await Task.WhenAny(state.WaitersDone.Task, Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None)).ConfigureAwait(false);
            lockHandle.Dispose();
            writeHandle.Dispose();
            state.HolderReleased = true;
        }
        catch (Exception ex)
        {
            state.ShutdownErrors.Add($"holder: {ex.GetType().Name}: {ex.Message}");
            state.HolderReady.TrySetResult();
        }
    }
}

/// <summary>Queues one wait with the stopping token behind the holder and records how it ended.</summary>
internal sealed class WaiterService(WorkerState state, int index) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        bool signalled = false;
        try
        {
            await state.HolderReady.Task.ConfigureAwait(false);
            string kind = (index % 3) switch { 0 => "AsyncLock", 1 => "write lock", _ => "read lock" };

            // Each wait is started here so that it is observably queued (not completed) before the queue is signalled.
            switch (index % 3)
            {
                case 0:
                {
                    ValueTask<AsyncLock.Releaser> wait = state.ShutdownLock.LockAsync(stoppingToken);
                    Queued(wait.IsCompleted, kind);
                    signalled = true;
                    using (await wait.ConfigureAwait(false))
                        state.ShutdownErrors.Add($"waiter {index} ({kind}) acquired the lock");
                    break;
                }
                case 1:
                {
                    ValueTask<AsyncReaderWriterLock.WriteReleaser> wait = state.ShutdownRw.WriteLockAsync(stoppingToken);
                    Queued(wait.IsCompleted, kind);
                    signalled = true;
                    using (await wait.ConfigureAwait(false))
                        state.ShutdownErrors.Add($"waiter {index} ({kind}) acquired the lock");
                    break;
                }
                default:
                {
                    ValueTask<AsyncReaderWriterLock.ReadReleaser> wait = state.ShutdownRw.ReadLockAsync(stoppingToken);
                    Queued(wait.IsCompleted, kind);
                    signalled = true;
                    using (await wait.ConfigureAwait(false))
                        state.ShutdownErrors.Add($"waiter {index} ({kind}) acquired the lock");
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref state.Cancelled);
        }
        catch (Exception ex)
        {
            state.ShutdownErrors.Add($"waiter {index}: expected OperationCanceledException, got {ex.GetType().Name}");
        }
        finally
        {
            if (!signalled)
                state.WaitersQueued.Signal();
            state.WaitersDone.Signal();
        }
    }

    private void Queued(bool completed, string kind)
    {
        if (completed)
            state.ShutdownErrors.Add($"waiter {index} ({kind}) was not queued behind the holder");
        state.WaitersQueued.Signal();
    }
}
