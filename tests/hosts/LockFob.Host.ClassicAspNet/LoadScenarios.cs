// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Diagnostics;
using System.Web;
using LockFob.HostScenarios;

namespace LockFob.Host.ClassicAspNet;

/// <summary>
/// A scenario driven by many concurrent requests: <c>/begin</c>, then one <c>/burst</c> request per participant, then
/// <c>/finish</c> (or <c>/check/aborted</c>), which checks the accumulated counters and the lock's clean state.
/// Violations are collected, never thrown across requests. Same semantics as the AspNetCore host's load scenarios,
/// except that every await resumes on the request's AspNetSynchronizationContext (no ConfigureAwait(false)) and the
/// context check is that of classic ASP.NET (<see cref="RequestContext"/>).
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

    public async Task RunBurstAsync(int i, HttpContext context)
    {
        try
        {
            await BurstAsync(i, context);
            Interlocked.Increment(ref _completed);
        }
        catch (Exception ex)
        {
            Error(FormattableString.Invariant($"request {i}: {ex.GetType().Name}: {ex.Message}"));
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
                string more = _errors.Count > MaxReportedErrors ? FormattableString.Invariant($" (+{_errors.Count - MaxReportedErrors} more)") : "";
                problems.Add(string.Join("; ", _errors.Take(MaxReportedErrors)) + more);
            }
        }
        int completed = Volatile.Read(ref _completed);
        if (expected >= 0 && completed != expected)
            problems.Add(FormattableString.Invariant($"{completed} of {expected} requests completed"));
        if (clientProblems is not null && !string.IsNullOrWhiteSpace(clientProblems))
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

    protected abstract Task BurstAsync(int i, HttpContext context);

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

    /// <summary>The request-context check of the load scenarios (see <see cref="RequestContext"/>).</summary>
    protected void ExpectContext(int i, HttpContext context)
    {
        string? problem = RequestContext.Problem(context);
        if (problem is not null)
            Error(FormattableString.Invariant($"request {i}: {problem}"));
    }
}

/// <summary>Requests across 10 user keys on one AsyncKeyedLock, each holding across an await.</summary>
internal sealed class KeyedBurst(string name) : LoadScenario(name)
{
    private const int Keys = 10;

    private readonly AsyncKeyedLock<string> _lock = new();
    private readonly int[] _inside = new int[Keys];

    protected override async Task BurstAsync(int i, HttpContext context)
    {
        int slot = i % Keys;
        string key = FormattableString.Invariant($"user{slot}");
        using (await CountContention(_lock.LockAsync(key, context.Response.ClientDisconnectedToken)))
        {
            ExpectContext(i, context);
            Expect(Interlocked.Increment(ref _inside[slot]) == 1, FormattableString.Invariant($"request {i}: two holders of {key}"));
            await Task.Delay(1);
            ExpectContext(i, context);
            Expect(Volatile.Read(ref _inside[slot]) == 1, FormattableString.Invariant($"request {i}: two holders of {key} after the delay"));
            Interlocked.Decrement(ref _inside[slot]);
        }
    }

    protected override string? Note => FormattableString.Invariant($"contended acquisitions: {Contended}");

    protected override void OnFinish(List<string> problems)
    {
        ExpectContention(problems);
        for (int k = 0; k < Keys; k++)
        {
            string key = FormattableString.Invariant($"user{k}");
            if (_lock.IsHeld(key))
                problems.Add($"{key} held at the end");
        }
        if (_lock.Count != 0)
            problems.Add(FormattableString.Invariant($"Count is {_lock.Count} at the end, expected 0"));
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

    protected override async Task BurstAsync(int i, HttpContext context)
    {
        CancellationToken ct = context.Response.ClientDisconnectedToken;
        if (i % 10 == 0)
        {
            using (await CountContention(_lock.WriteLockAsync(ct)))
            {
                ExpectContext(i, context);
                Expect(Interlocked.Increment(ref _writers) == 1, FormattableString.Invariant($"request {i}: two writers inside"));
                Expect(Volatile.Read(ref _readers) == 0, FormattableString.Invariant($"request {i}: a reader inside while writing"));
                await Task.Delay(1);
                ExpectContext(i, context);
                Expect(Volatile.Read(ref _writers) == 1, FormattableString.Invariant($"request {i}: two writers inside after the delay"));
                Expect(Volatile.Read(ref _readers) == 0, FormattableString.Invariant($"request {i}: a reader inside while writing, after the delay"));
                Interlocked.Decrement(ref _writers);
            }
        }
        else
        {
            using (await CountContention(_lock.ReadLockAsync(ct)))
            {
                ExpectContext(i, context);
                Interlocked.Increment(ref _readers);
                Expect(Volatile.Read(ref _writers) == 0, FormattableString.Invariant($"request {i}: a writer inside while reading"));
                await Task.Delay(1);
                ExpectContext(i, context);
                Expect(Volatile.Read(ref _writers) == 0, FormattableString.Invariant($"request {i}: a writer inside while reading, after the delay"));
                Interlocked.Decrement(ref _readers);
            }
        }
    }

    protected override string? Note => FormattableString.Invariant($"contended acquisitions: {Contended}");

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
/// A holder takes the AsyncLock at begin; each burst request queues a wait with
/// <c>HttpResponse.ClientDisconnectedToken</c> and the launcher aborts the requests (closes their connections), so the
/// waits end only if IIS Express signals the disconnects. After every wait ended the holder is released, and the lock
/// must be free.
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

    protected override async Task BurstAsync(int i, HttpContext context)
    {
        ValueTask<AsyncLock.Releaser> wait = _lock.LockAsync(context.Response.ClientDisconnectedToken);
        Expect(!wait.IsCompleted, FormattableString.Invariant($"request {i}: the wait was not queued behind the holder"));
        Interlocked.Increment(ref _queued);
        try
        {
            using (await wait)
                Error(FormattableString.Invariant($"request {i}: acquired the lock instead of being cancelled"));
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref _cancelled);
            ExpectContext(i, context);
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
            problems.Add(FormattableString.Invariant($"{cancelled} of {Expected} waits ended in OperationCanceledException"));
    }
}

/// <summary>The request-context check of this host.</summary>
internal static class RequestContext
{
    /// <summary>The synchronization context of an ASP.NET request (an internal type of System.Web; compared by name).</summary>
    public const string ExpectedType = "System.Web.AspNetSynchronizationContext";

    /// <summary>
    /// Null when the current synchronization context is ASP.NET's and <c>HttpContext.Current</c> is the request's own
    /// context; otherwise what is wrong.
    /// </summary>
    public static string? Problem(HttpContext context)
    {
        string? type = SynchronizationContext.Current?.GetType().FullName;
        if (type != ExpectedType)
            return $"SynchronizationContext.Current is '{type ?? "null"}', expected '{ExpectedType}'";
        if (!ReferenceEquals(HttpContext.Current, context))
            return HttpContext.Current is null ? "HttpContext.Current is null" : "HttpContext.Current is not the request's context";
        return null;
    }
}
