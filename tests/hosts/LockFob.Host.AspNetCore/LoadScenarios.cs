// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using LockFob.HostScenarios;

namespace LockFob.Host.AspNetCore;

/// <summary>
/// A scenario driven by many concurrent requests: <c>/begin</c>, then one <c>/burst</c> request per participant, then
/// <c>/finish</c> (or <c>/check/aborted</c>), which checks the accumulated counters and the lock's clean state.
/// Violations are collected, never thrown across requests.
/// </summary>
internal abstract class LoadScenario(string name)
{
    private const int MaxReportedErrors = 5;

    private readonly object _gate = new();
    private readonly List<string> _errors = [];
    private Stopwatch? _stopwatch;
    private int _expected = -1;
    private int _completed;
    private int _ended;
    private int _contended;
    private bool _finished;

    public string Name => name;

    /// <summary>Burst requests whose handler has returned (successfully or not).</summary>
    public int Ended => Volatile.Read(ref _ended);

    /// <summary>The number of burst requests announced by <c>/begin</c> (-1 before).</summary>
    protected int Expected => Volatile.Read(ref _expected);

    /// <summary>Burst requests that queued a wait behind a holder (only AbortedRequests tracks this).</summary>
    public virtual int Queued => 0;

    public void Begin(int expected)
    {
        lock (_gate)
        {
            if (_stopwatch is not null)
            {
                _errors.Add("the scenario was begun twice");
                return;
            }
            _expected = expected;
            _stopwatch = Stopwatch.StartNew();
        }
        try
        {
            OnBegin();
        }
        catch (Exception ex)
        {
            Error($"begin: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public async Task RunBurstAsync(int i, HttpContext context, IHttpContextAccessor accessor)
    {
        try
        {
            await BurstAsync(i, context, accessor).ConfigureAwait(false);
            Interlocked.Increment(ref _completed);
        }
        catch (Exception ex)
        {
            Error($"request {i}: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            Interlocked.Increment(ref _ended);
        }
    }

    /// <summary>Checks everything and returns the result, or null when the scenario was already finished.</summary>
    public ScenarioResult? Finish(string? clientProblems)
    {
        TimeSpan elapsed;
        int expected;
        lock (_gate)
        {
            if (_finished)
                return null;
            _finished = true;
            elapsed = _stopwatch?.Elapsed ?? TimeSpan.Zero;
            expected = _expected;
        }

        var problems = new List<string>();
        if (expected < 0)
            problems.Add("the scenario was never begun");
        try
        {
            OnFinish(problems);
        }
        catch (Exception ex)
        {
            problems.Add($"finish: {ex.GetType().Name}: {ex.Message}");
        }

        lock (_gate)
        {
            if (_errors.Count > 0)
            {
                string more = _errors.Count > MaxReportedErrors ? $" (+{_errors.Count - MaxReportedErrors} more)" : "";
                problems.Add(string.Join("; ", _errors.Take(MaxReportedErrors)) + more);
            }
        }
        int completed = Volatile.Read(ref _completed);
        if (expected >= 0 && completed != expected)
            problems.Add(string.Create(CultureInfo.InvariantCulture, $"{completed} of {expected} requests completed"));
        if (!string.IsNullOrWhiteSpace(clientProblems))
            problems.Add("launcher: " + clientProblems.Trim());

        return new ScenarioResult
        {
            Name = Name,
            Status = problems.Count == 0 ? ScenarioStatus.Passed : ScenarioStatus.Failed,
            DurationMs = elapsed.TotalMilliseconds,
            Message = JoinMessage(problems.Count == 0 ? null : string.Join("; ", problems), Note),
        };
    }

    /// <summary>Informational note added to the scenario message (passed or failed); null for none.</summary>
    protected virtual string? Note => null;

    /// <summary>Acquisitions whose lock wait was still pending when returned (see <see cref="CountContention{T}"/>).</summary>
    protected int Contended => Volatile.Read(ref _contended);

    /// <summary>Counts a lock wait that was not completed when returned: structural evidence of contention.</summary>
    protected ValueTask<T> CountContention<T>(ValueTask<T> wait)
    {
        if (!wait.IsCompleted)
            Interlocked.Increment(ref _contended);
        return wait;
    }

    /// <summary>Fails the scenario when no acquisition had to wait: it would then prove nothing about contention.</summary>
    protected void ExpectContention(List<string> problems)
    {
        if (Contended == 0)
            problems.Add("no contention observed (every lock wait completed synchronously)");
    }

    private static string? JoinMessage(string? problems, string? note) =>
        problems is null ? note : note is null ? problems : problems + "; " + note;

    protected virtual void OnBegin()
    {
    }

    protected abstract Task BurstAsync(int i, HttpContext context, IHttpContextAccessor accessor);

    /// <summary>Restores any changed process state, then checks the lock's clean state.</summary>
    protected abstract void OnFinish(List<string> problems);

    protected void Error(string error)
    {
        lock (_gate)
            _errors.Add(error);
    }

    protected void Expect(bool condition, string what)
    {
        if (!condition)
            Error(what);
    }

    /// <summary>The request-context check of the load scenarios: no synchronization context, same HttpContext.</summary>
    protected void ExpectContext(int i, HttpContext context, IHttpContextAccessor accessor)
    {
        Expect(SynchronizationContext.Current is null, $"request {i}: SynchronizationContext.Current is not null");
        Expect(ReferenceEquals(accessor.HttpContext, context), $"request {i}: IHttpContextAccessor.HttpContext is not the request's");
    }
}

/// <summary>Requests across 10 user keys on one AsyncKeyedLock, each holding across an await.</summary>
internal sealed class KeyedBurst(string name) : LoadScenario(name)
{
    private const int Keys = 10;

    private readonly AsyncKeyedLock<string> _lock = new();
    private readonly int[] _inside = new int[Keys];

    protected override async Task BurstAsync(int i, HttpContext context, IHttpContextAccessor accessor)
    {
        int slot = i % Keys;
        string key = "user" + slot.ToString(CultureInfo.InvariantCulture);
        using (await CountContention(_lock.LockAsync(key, context.RequestAborted)).ConfigureAwait(false))
        {
            ExpectContext(i, context, accessor);
            Expect(Interlocked.Increment(ref _inside[slot]) == 1, $"request {i}: two holders of {key}");
            await Task.Delay(1).ConfigureAwait(false);
            ExpectContext(i, context, accessor);
            Expect(Volatile.Read(ref _inside[slot]) == 1, $"request {i}: two holders of {key} after the delay");
            Interlocked.Decrement(ref _inside[slot]);
        }
    }

    protected override string? Note => string.Create(CultureInfo.InvariantCulture, $"contended acquisitions: {Contended}");

    protected override void OnFinish(List<string> problems)
    {
        ExpectContention(problems);
        for (int k = 0; k < Keys; k++)
        {
            string key = "user" + k.ToString(CultureInfo.InvariantCulture);
            if (_lock.IsHeld(key))
                problems.Add($"{key} held at the end");
        }
        if (_lock.Count != 0)
            problems.Add(string.Create(CultureInfo.InvariantCulture, $"Count is {_lock.Count} at the end, expected 0"));
        if (_lock.TryLock("user0", out AsyncKeyedLock<string>.Releaser r))
            r.Dispose();
        else
            problems.Add("TryLock(user0) failed at the end");
        if (_lock.Count != 0)
            problems.Add("Count is not 0 after TryLock/Dispose");
    }
}

/// <summary>Requests on one AsyncReaderWriterLock, one in ten a writer.</summary>
internal sealed class ReaderWriterBurst(string name) : LoadScenario(name)
{
    private readonly AsyncReaderWriterLock _lock = new();
    private int _readers;
    private int _writers;

    protected override async Task BurstAsync(int i, HttpContext context, IHttpContextAccessor accessor)
    {
        if (i % 10 == 0)
        {
            using (await CountContention(_lock.WriteLockAsync(context.RequestAborted)).ConfigureAwait(false))
            {
                ExpectContext(i, context, accessor);
                Expect(Interlocked.Increment(ref _writers) == 1, $"request {i}: two writers inside");
                Expect(Volatile.Read(ref _readers) == 0, $"request {i}: a reader inside while writing");
                await Task.Delay(1).ConfigureAwait(false);
                ExpectContext(i, context, accessor);
                Expect(Volatile.Read(ref _writers) == 1, $"request {i}: two writers inside after the delay");
                Expect(Volatile.Read(ref _readers) == 0, $"request {i}: a reader inside while writing, after the delay");
                Interlocked.Decrement(ref _writers);
            }
        }
        else
        {
            using (await CountContention(_lock.ReadLockAsync(context.RequestAborted)).ConfigureAwait(false))
            {
                ExpectContext(i, context, accessor);
                Interlocked.Increment(ref _readers);
                Expect(Volatile.Read(ref _writers) == 0, $"request {i}: a writer inside while reading");
                await Task.Delay(1).ConfigureAwait(false);
                ExpectContext(i, context, accessor);
                Expect(Volatile.Read(ref _writers) == 0, $"request {i}: a writer inside while reading, after the delay");
                Interlocked.Decrement(ref _readers);
            }
        }
    }

    protected override string? Note => string.Create(CultureInfo.InvariantCulture, $"contended acquisitions: {Contended}");

    protected override void OnFinish(List<string> problems)
    {
        ExpectContention(problems);
        if (_lock.IsReadHeld || _lock.IsWriteHeld || _lock.CurrentReadCount != 0)
            problems.Add("the lock is held at the end");
        if (_lock.TryWriteLock(out AsyncReaderWriterLock.WriteReleaser w))
            w.Dispose();
        else
            problems.Add("TryWriteLock failed at the end");
    }
}

/// <summary>
/// With ThreadPool.SetMinThreads(2, 2), even requests block their thread (Thread.Sleep(20)) while odd requests
/// contend on one AsyncLock. Previous minimums are restored at finish. The peak thread-pool queue length and thread
/// count seen by the requests are reported in the message as evidence of starvation (not asserted).
/// </summary>
internal sealed class StarvedPool(string name) : LoadScenario(name)
{
    private readonly AsyncLock _lock = new();
    private int _inside;
    private int _savedWorker = -1;
    private int _savedIo = -1;
    private long _peakPending;
    private int _peakThreads;

    protected override void OnBegin()
    {
        ThreadPool.GetMinThreads(out _savedWorker, out _savedIo);
        Expect(ThreadPool.SetMinThreads(2, 2), "ThreadPool.SetMinThreads(2, 2) returned false");
    }

    protected override string? Note => string.Create(CultureInfo.InvariantCulture,
        $"contended acquisitions: {Contended}; peak ThreadPool.PendingWorkItemCount: {Interlocked.Read(ref _peakPending)}; peak ThreadPool.ThreadCount: {Volatile.Read(ref _peakThreads)}");

    protected override async Task BurstAsync(int i, HttpContext context, IHttpContextAccessor accessor)
    {
        SamplePool();
        if (i % 2 == 0)
        {
            // Deliberately blocks a pool thread: the point of the scenario.
            Thread.Sleep(20);
            return;
        }
        using (await CountContention(_lock.LockAsync(context.RequestAborted)).ConfigureAwait(false))
        {
            SamplePool();
            ExpectContext(i, context, accessor);
            Expect(Interlocked.Increment(ref _inside) == 1, $"request {i}: two holders inside");
            await Task.Yield();
            ExpectContext(i, context, accessor);
            Expect(Volatile.Read(ref _inside) == 1, $"request {i}: two holders inside after the yield");
            Interlocked.Decrement(ref _inside);
        }
    }

    private void SamplePool()
    {
        long pending = ThreadPool.PendingWorkItemCount;
        long seen = Interlocked.Read(ref _peakPending);
        while (pending > seen)
        {
            long prior = Interlocked.CompareExchange(ref _peakPending, pending, seen);
            if (prior == seen)
                break;
            seen = prior;
        }
        int threads = ThreadPool.ThreadCount;
        int seenThreads = Volatile.Read(ref _peakThreads);
        while (threads > seenThreads)
        {
            int prior = Interlocked.CompareExchange(ref _peakThreads, threads, seenThreads);
            if (prior == seenThreads)
                break;
            seenThreads = prior;
        }
    }

    protected override void OnFinish(List<string> problems)
    {
        ExpectContention(problems);
        if (_savedWorker >= 0 && !ThreadPool.SetMinThreads(_savedWorker, _savedIo))
            problems.Add("could not restore the thread-pool minimums");
        if (_lock.IsHeld)
            problems.Add("the lock is held at the end");
        if (_lock.TryLock(out AsyncLock.Releaser r))
            r.Dispose();
        else
            problems.Add("TryLock failed at the end");
    }
}

/// <summary>
/// A holder takes the AsyncLock at begin; each burst request queues a wait with HttpContext.RequestAborted and the
/// launcher aborts the requests. After every wait ended the holder is released, and the lock must be free.
/// </summary>
internal sealed class AbortedRequests(string name) : LoadScenario(name)
{
    private readonly AsyncLock _lock = new();
    private AsyncLock.Releaser _holder;
    private int _holderTaken;
    private int _holderReleased;
    private int _queued;
    private int _cancelled;

    public override int Queued => Volatile.Read(ref _queued);

    protected override void OnBegin()
    {
        if (_lock.TryLock(out _holder))
            Volatile.Write(ref _holderTaken, 1);
        else
            Error("the holder could not take the lock");
    }

    public void Release()
    {
        if (Volatile.Read(ref _holderTaken) == 1 && Interlocked.Exchange(ref _holderReleased, 1) == 0)
            _holder.Dispose();
    }

    protected override async Task BurstAsync(int i, HttpContext context, IHttpContextAccessor accessor)
    {
        ValueTask<AsyncLock.Releaser> wait = _lock.LockAsync(context.RequestAborted);
        Expect(!wait.IsCompleted, $"request {i}: the wait was not queued behind the holder");
        Interlocked.Increment(ref _queued);
        try
        {
            using (await wait.ConfigureAwait(false))
                Error($"request {i}: acquired the lock instead of being cancelled");
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref _cancelled);
            ExpectContext(i, context, accessor);
        }
    }

    protected override void OnFinish(List<string> problems)
    {
        if (Volatile.Read(ref _holderReleased) == 0)
        {
            problems.Add("the holder was not released before the check");
            Release();
        }
        if (_lock.IsHeld)
            problems.Add("IsHeld is true after the holder released");
        if (_lock.TryLock(out AsyncLock.Releaser r))
            r.Dispose();
        else
            problems.Add("TryLock failed after the holder released");
        int cancelled = Volatile.Read(ref _cancelled);
        if (cancelled != Expected)
            problems.Add(string.Create(CultureInfo.InvariantCulture, $"{cancelled} of {Expected} waits ended in OperationCanceledException"));
    }
}
