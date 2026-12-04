// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using Microsoft.Extensions.Hosting;

namespace LockFob.Host.Worker;

/// <summary>
/// One of four services contending for the same AsyncLock, AsyncReaderWriterLock and AsyncKeyedLock. Waits for the
/// coordinator's start signal, then performs 500 acquisitions of each primitive with exclusion counters.
/// </summary>
internal sealed class ContendingService(WorkerState state, int index) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await state.ContentionStart.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
            for (int i = 0; i < WorkerState.AcquisitionsPerService; i++)
            {
                using (await state.ContentionLock.LockAsync(stoppingToken).ConfigureAwait(false))
                {
                    Expect(Interlocked.Increment(ref state.InsideLock) == 1, "two holders inside the AsyncLock");
                    await Task.Yield();
                    Interlocked.Decrement(ref state.InsideLock);
                }

                if ((i + index) % 4 == 0)
                {
                    using (await state.ContentionRw.WriteLockAsync(stoppingToken).ConfigureAwait(false))
                    {
                        Expect(Interlocked.Increment(ref state.InsideWriters) == 1, "two writers inside the AsyncReaderWriterLock");
                        Expect(Volatile.Read(ref state.InsideReaders) == 0, "a reader inside while writing");
                        await Task.Yield();
                        Interlocked.Decrement(ref state.InsideWriters);
                    }
                }
                else
                {
                    using (await state.ContentionRw.ReadLockAsync(stoppingToken).ConfigureAwait(false))
                    {
                        Interlocked.Increment(ref state.InsideReaders);
                        Expect(Volatile.Read(ref state.InsideWriters) == 0, "a writer inside while reading");
                        await Task.Yield();
                        Interlocked.Decrement(ref state.InsideReaders);
                    }
                }

                int key = (i + index) % 4;
                using (await state.ContentionKeyed.LockAsync(key, stoppingToken).ConfigureAwait(false))
                {
                    Expect(Interlocked.Increment(ref state.InsideKey[key]) == 1, $"two holders of key {key}");
                    await Task.Yield();
                    Interlocked.Decrement(ref state.InsideKey[key]);
                }

                Expect(SynchronizationContext.Current is null, "SynchronizationContext.Current is null");
                Interlocked.Increment(ref state.CompletedAcquisitions);
            }
        }
        catch (Exception ex)
        {
            state.ContentionErrors.Add($"service {index}: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            state.ContentionDone.Signal();
        }
    }

    private void Expect(bool condition, string what)
    {
        if (!condition)
            state.ContentionErrors.Add($"service {index}: {what}");
    }
}
