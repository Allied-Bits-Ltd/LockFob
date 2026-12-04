// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using BenchmarkDotNet.Attributes;

namespace LockFob.Benchmarks;

// Each class is one scenario family. The "Lib" parameter value carries the semantics label of the implementation
// (FIFO vs unordered, reentrant vs not, exact-key vs striped); compare like-for-like only. Every body is the same
// Workloads method the validation pass runs under the exclusion oracle (here without an oracle), and every body
// includes the time to complete all work.

/// <summary>Uncontended mutex: 1000 sequential lock/unlock cycles that complete synchronously (single thread, no waiters).</summary>
[MemoryDiagnoser]
[BenchmarkCategory("mutex", "uncontended")]
public class MutexUncontendedBench
{
    private IMutexAdapter _l = null!;

    [ParamsSource(nameof(Names))]
    public string Lib { get; set; } = string.Empty;

    public IEnumerable<string> Names => Libs.MutexNames;

    [GlobalSetup]
    public void Setup() => _l = Libs.Create(Libs.Mutex, Lib);

    [Benchmark(OperationsPerInvoke = Workloads.UncontendedOps)]
    public Task LockUnlock() => Workloads.MutexUncontended(_l, null);
}

/// <summary>Mutex contention with a fixed worker count and a fixed total of 16384 critical sections (all workers joined).</summary>
[MemoryDiagnoser]
[BenchmarkCategory("mutex", "contention")]
public class MutexContentionBench
{
    private IMutexAdapter _l = null!;

    [ParamsSource(nameof(Names))]
    public string Lib { get; set; } = string.Empty;

    public IEnumerable<string> Names => Libs.MutexNames;

    [GlobalSetup]
    public void Setup() => _l = Libs.Create(Libs.Mutex, Lib);

    [Benchmark(Description = "low: 2 workers")]
    public Task Low() => Workloads.MutexContention(_l, 2, null);

    [Benchmark(Description = "medium: 8 workers")]
    public Task Medium() => Workloads.MutexContention(_l, 8, null);

    [Benchmark(Description = "high: 64 workers")]
    public Task High() => Workloads.MutexContention(_l, 64, null);
}

/// <summary>256 queued waiters behind a holder, 3/4 cancelled at once, the rest acquire in turn after release. Throws OperationCanceledException in every library.</summary>
[MemoryDiagnoser]
[BenchmarkCategory("mutex", "cancellation")]
public class MutexCancelBench
{
    private IMutexAdapter _l = null!;

    [ParamsSource(nameof(Names))]
    public string Lib { get; set; } = string.Empty;

    // NeoSmart is excluded: validation shows it loses wake-ups when cancellations are immediately followed by a release
    // (surviving waiters are never granted), so this scenario would hang indefinitely. See validation-results in the report.
    public IEnumerable<string> Names => Libs.Mutex.Where(x => !x.Name.StartsWith("NeoSmart", StringComparison.Ordinal)).Select(x => x.Name).Where(Libs.Selected);

    [GlobalSetup]
    public void Setup() => _l = Libs.Create(Libs.Mutex, Lib);

    [Benchmark]
    public Task CancelHeavy() => Workloads.MutexCancelHeavy(_l, null);
}

/// <summary>64 timed waiters expire (10 ms) behind a holder, then 64 long-timeout waiters acquire in turn. Includes ~10 ms of timer latency by design.</summary>
[MemoryDiagnoser]
[BenchmarkCategory("mutex", "timeout")]
public class MutexTimeoutBench
{
    private IMutexAdapter _l = null!;

    [ParamsSource(nameof(Names))]
    public string Lib { get; set; } = string.Empty;

    public IEnumerable<string> Names => Libs.MutexNames;

    [GlobalSetup]
    public void Setup() => _l = Libs.Create(Libs.Mutex, Lib);

    [Benchmark]
    public Task TimeoutHeavy() => Workloads.MutexTimeoutHeavy(_l, null);
}

/// <summary>Keyed locking, 8 workers x 2048 operations: hot key, uniform over 1024 keys, and never-reused (high-cardinality churn) keys.</summary>
[MemoryDiagnoser]
[BenchmarkCategory("keyed")]
public class KeyedBench
{
    private IKeyedAdapter _l = null!;

    [ParamsSource(nameof(Names))]
    public string Lib { get; set; } = string.Empty;

    public IEnumerable<string> Names => Libs.KeyedNames;

    [GlobalSetup]
    public void Setup() => _l = Libs.Create(Libs.Keyed, Lib);

    [Benchmark(Description = "hot key (1 key)")]
    public Task HotKey() => Workloads.KeyedHot(_l, null);

    [Benchmark(Description = "uniform over 1024 keys")]
    public Task Uniform1024() => Workloads.KeyedUniform(_l, null);

    [Benchmark(Description = "churn: 16384 distinct keys")]
    public Task Churn() => Workloads.KeyedChurn(_l, null);
}

/// <summary>Reader/writer lock, 8 workers x 2048 operations: read-heavy (5% writes), write-heavy (80% writes); plus a single-thread read+write cycle.</summary>
[MemoryDiagnoser]
[BenchmarkCategory("rw")]
public class RwBench
{
    private IRwAdapter _l = null!;

    [ParamsSource(nameof(Names))]
    public string Lib { get; set; } = string.Empty;

    public IEnumerable<string> Names => Libs.RwNames;

    [GlobalSetup]
    public void Setup() => _l = Libs.Create(Libs.Rw, Lib);

    [Benchmark(Description = "read-heavy (5% writes)")]
    public Task ReadHeavy() => Workloads.RwMixed(_l, 1, null);

    [Benchmark(Description = "write-heavy (80% writes)")]
    public Task WriteHeavy() => Workloads.RwMixed(_l, 16, null);

    [Benchmark(Description = "uncontended read+write cycle", OperationsPerInvoke = Workloads.UncontendedOps)]
    public Task Uncontended() => Workloads.RwUncontended(_l, null);
}
