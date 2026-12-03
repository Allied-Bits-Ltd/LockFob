// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.HostScenarios;

// Waits are deliberately not given the watchdog token (the library's unarmed path); the token is honoured per iteration.
#pragma warning disable CA2016

namespace LockFob.Host.Console;

internal static class ConsoleScenarios
{
    public const string ParallelContentionName = "Console.ParallelContention";

    private const int AcquisitionsPerPrimitive = 2000;

    /// <summary>Set by the scenario when the runtime ignored the requested pool limit (restricted-pool variant).</summary>
    public static string? Note { get; private set; }

    public static IScenario ParallelContention(string variant) =>
        new Scenario(ParallelContentionName, (env, ct) => ParallelContentionAsync(env, variant, ct));

    private static async Task ParallelContentionAsync(ScenarioEnvironment env, string variant, CancellationToken cancellationToken)
    {
        env.AssertContext();
        int workers = 4 * Environment.ProcessorCount;
        var blockers = new List<Task>();

        if (variant == "restricted-pool")
        {
            ThreadPool.SetMinThreads(1, 1);
            ThreadPool.GetMaxThreads(out int maxWorkers, out _);
            // The runtime never limits the pool below the processor count, so only larger values mean the setting was ignored.
            if (maxWorkers > Math.Max(4, Environment.ProcessorCount))
                Note = "DOTNET_ThreadPool_ForceMaxWorkerThreads=4 not honoured by this runtime (max worker threads: " + maxWorkers + ")";
            for (int i = 0; i < Environment.ProcessorCount; i++)
                blockers.Add(Task.Run(() => Thread.Sleep(50)));
        }

        await Run(workers, NewAsyncLockWork(cancellationToken));
        await Run(workers, NewKeyedWork(cancellationToken));
        await Run(workers, NewReaderWriterWork(cancellationToken));
        await Run(workers, NewReentrantWork(cancellationToken));
        await Task.WhenAll(blockers);
        env.AssertContext();
    }

    private static Task Run(int workers, Func<int, Task> work)
    {
        var tasks = new Task[workers];
        int claimed = 0;
        for (int w = 0; w < workers; w++)
        {
            tasks[w] = Task.Run(async () =>
            {
                int n;
                while ((n = Interlocked.Increment(ref claimed)) <= AcquisitionsPerPrimitive)
                    await work(n);
            });
        }
        return Task.WhenAll(tasks);
    }

    private static void CheckNoContext() =>
        Check.True(SynchronizationContext.Current is null, "SynchronizationContext.Current is null");

    private static Func<int, Task> NewAsyncLockWork(CancellationToken ct)
    {
        var l = new AsyncLock();
        int inside = 0;
        return async _ =>
        {
            ct.ThrowIfCancellationRequested();
            using (await l.LockAsync())
            {
                CheckNoContext();
                Check.Equal(1, Interlocked.Increment(ref inside), "holders inside AsyncLock");
                Interlocked.Decrement(ref inside);
            }
        };
    }

    private static Func<int, Task> NewKeyedWork(CancellationToken ct)
    {
        var l = new AsyncKeyedLock<int>();
        int[] inside = new int[4];
        return async n =>
        {
            ct.ThrowIfCancellationRequested();
            int key = n % 4;
            using (await l.LockAsync(key))
            {
                CheckNoContext();
                Check.Equal(1, Interlocked.Increment(ref inside[key]), "holders of the key");
                Interlocked.Decrement(ref inside[key]);
            }
        };
    }

    private static Func<int, Task> NewReaderWriterWork(CancellationToken ct)
    {
        var l = new AsyncReaderWriterLock();
        int readers = 0;
        int writers = 0;
        return async n =>
        {
            ct.ThrowIfCancellationRequested();
            if (n % 4 == 0)
            {
                using (await l.WriteLockAsync())
                {
                    CheckNoContext();
                    Check.Equal(1, Interlocked.Increment(ref writers), "writers inside");
                    Check.Equal(0, Volatile.Read(ref readers), "readers inside while writing");
                    Interlocked.Decrement(ref writers);
                }
            }
            else
            {
                using (await l.ReadLockAsync())
                {
                    CheckNoContext();
                    Interlocked.Increment(ref readers);
                    Check.Equal(0, Volatile.Read(ref writers), "writers inside while reading");
                    Interlocked.Decrement(ref readers);
                }
            }
        };
    }

    private static Func<int, Task> NewReentrantWork(CancellationToken ct)
    {
        var l = new ReentrantAsyncLock();
        int inside = 0;
        return async _ =>
        {
            ct.ThrowIfCancellationRequested();
            using ReentrantAsyncLock.Scope outer = await l.LockAsync();
            CheckNoContext();
            Check.Equal(1, Interlocked.Increment(ref inside), "holders inside ReentrantAsyncLock");
            using (ReentrantAsyncLock.Scope inner = await outer.LockNestedAsync())
            {
                Check.True(l.IsHeld, "held in nested scope");
            }
            Interlocked.Decrement(ref inside);
        };
    }
}
