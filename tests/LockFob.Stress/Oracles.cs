// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Collections.Concurrent;

namespace LockFob.Stress;

/// <summary>Per-scenario counters: operations, abandoned waits, violations, progress.</summary>
internal sealed class ScenarioStats
{
    private const int MaxRecordedViolations = 20;

    private readonly ConcurrentQueue<string> _violations = new();
    private long _ops;
    private long _abandoned;
    private long _violationCount;
    private long _progress;

    /// <summary>Completed acquire/release cycles.</summary>
    public long Ops => Interlocked.Read(ref _ops);

    /// <summary>Waits that ended without the lock (cancelled, timed out, try-acquire failed).</summary>
    public long Abandoned => Interlocked.Read(ref _abandoned);

    public long ViolationCount => Interlocked.Read(ref _violationCount);

    /// <summary>Monotonic counter bumped by every completed operation of any kind (watched by the watchdog).</summary>
    public long Progress => Interlocked.Read(ref _progress);

    public IEnumerable<string> Violations => _violations;

    public void Op()
    {
        _ = Interlocked.Increment(ref _ops);
        _ = Interlocked.Increment(ref _progress);
    }

    public void Abandon()
    {
        _ = Interlocked.Increment(ref _abandoned);
        _ = Interlocked.Increment(ref _progress);
    }

    public void Violation(string message)
    {
        if (Interlocked.Increment(ref _violationCount) <= MaxRecordedViolations)
        {
            _violations.Enqueue(message);
            Console.Error.WriteLine("VIOLATION: " + message);
        }
    }
}

/// <summary>
/// Exclusive-section oracle: counts code currently inside a section that the lock must make exclusive; more than
/// one inside at once is a violation.
/// </summary>
internal sealed class ExclusiveOracle(string name, ScenarioStats stats)
{
    private int _inside;

    public int Inside => Volatile.Read(ref _inside);

    public void Enter()
    {
        int n = Interlocked.Increment(ref _inside);
        if (n != 1)
        {
            stats.Violation($"{name}: {n} inside an exclusive section");
        }
    }

    public void Exit()
    {
        int n = Interlocked.Decrement(ref _inside);
        if (n < 0)
        {
            stats.Violation($"{name}: inside count went negative ({n})");
        }
    }
}

/// <summary>
/// Reader/writer oracle: at most one writer inside, and no reader inside while a writer is. Each side increments
/// its own counter (a full fence) before reading the other, so two conflicting entries cannot both miss each other.
/// </summary>
internal sealed class RwOracle(string name, ScenarioStats stats)
{
    private int _readers;
    private int _writers;

    public int Inside => Volatile.Read(ref _readers) + Volatile.Read(ref _writers);

    public void EnterRead()
    {
        _ = Interlocked.Increment(ref _readers);
        int w = Volatile.Read(ref _writers);
        if (w != 0)
        {
            stats.Violation($"{name}: reader entered while {w} writer(s) inside");
        }
    }

    public void ExitRead() => _ = Interlocked.Decrement(ref _readers);

    public void EnterWrite()
    {
        int w = Interlocked.Increment(ref _writers);
        int r = Volatile.Read(ref _readers);
        if (w != 1 || r != 0)
        {
            stats.Violation($"{name}: writer entered with writers={w} readers={r}");
        }
    }

    public void ExitWrite() => _ = Interlocked.Decrement(ref _writers);
}

/// <summary>Work done inside a protected section: nothing, a spin, or a yield (which may switch threads).</summary>
internal static class Work
{
    public static async ValueTask DoAsync()
    {
        switch (Random.Shared.Next(4))
        {
            case 0:
                break;
            case 1:
                Thread.SpinWait(Random.Shared.Next(10, 200));
                break;
            default:
                await Task.Yield();
                break;
        }
    }
}
