// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

#if NET
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using CsCheck;
using Microsoft.Extensions.Time.Testing;

namespace LockFob.Tests.Properties;

/// <summary>
/// Model-based property tests: random op sequences are applied, from one thread, both to the real primitive
/// (with a <see cref="FakeTimeProvider"/> and <see cref="CancellationTokenSource"/>s, so every outcome is
/// deterministic) and to a sequential reference model of its documented semantics. After every op the outcome
/// of every request (pending, granted, canceled, timed out...) and the primitive's snapshot properties must
/// match the model. A failure is shrunk by CsCheck; its message contains the seed to replay it
/// (<c>Sample(..., seed: "...")</c> or the <c>CsCheck_Seed</c> environment variable) and the op trace.
/// </summary>
public class PropertyTests(ITestOutputHelper output)
{
    // 2,000 sequences of 1-200 ops per property, as in the plan; each property runs in a few seconds.
    private const int Iterations = 2_000;

    internal static Gen<Op[]> OpsGen(params (int Weight, int Kind)[] kinds)
    {
        int[] table = kinds.SelectMany(k => Enumerable.Repeat(k.Kind, k.Weight)).ToArray();
        return Gen.Select(
                Gen.Int[0, table.Length - 1].Select(i => table[i]),
                Gen.Int[0, 1_000],
                Gen.Int[0, 1_000],
                (kind, a, b) => new Op(kind, a, b))
            .Array[1, 200];
    }

    internal static string Print(Op[] ops) =>
        string.Join(" ", ops.Select(o => o.ToString()));

    [Fact]
    public void Mutex_MatchesModel()
    {
        var stats = new CoverageStats();
        OpsGen(
                (6, MutexDriver.Acquire),
                (2, MutexDriver.Release),
                (1, MutexDriver.StaleRelease),
                (2, MutexDriver.Cancel),
                (1, MutexDriver.Advance))
            .Sample(ops => stats.Record(new MutexDriver(), ops), iter: Iterations, print: Print);
        stats.Print(output);
    }

    [Fact]
    public void Keyed_MatchesModel()
    {
        var stats = new CoverageStats();
        OpsGen(
                (6, KeyedDriver.Acquire),
                (2, KeyedDriver.Release),
                (1, KeyedDriver.StaleRelease),
                (2, KeyedDriver.Cancel),
                (1, KeyedDriver.Advance))
            .Sample(ops => stats.Record(new KeyedDriver(), ops), iter: Iterations, print: Print);
        stats.Print(output);
    }

    [Fact]
    public void ReaderWriter_MatchesModel()
    {
        var stats = new CoverageStats();
        OpsGen(
                (4, RwDriver.AcquireRead),
                (3, RwDriver.AcquireUpgradeable),
                (3, RwDriver.AcquireWrite),
                (2, RwDriver.ReleaseRead),
                (1, RwDriver.ReleaseWrite),
                (1, RwDriver.ReleaseUpgradeable),
                (1, RwDriver.Downgrade),
                (3, RwDriver.Upgrade),
                (2, RwDriver.Cancel),
                (1, RwDriver.Advance),
                (1, RwDriver.StaleRelease))
            .Sample(ops => stats.Record(new RwDriver(), ops), iter: Iterations, print: Print);
        stats.Print(output);
    }

    [Fact]
    public void Reentrant_MatchesModel()
    {
        var stats = new CoverageStats();
        OpsGen(
                (3, ReentrantDriver.AcquireRoot),
                (6, ReentrantDriver.AcquireNested),
                (3, ReentrantDriver.Dispose),
                (2, ReentrantDriver.Cancel),
                (1, ReentrantDriver.Advance))
            .Sample(ops => stats.Record(new ReentrantDriver(), ops), iter: Iterations, print: Print);
        stats.Print(output);
    }
}

/// <summary>
/// Per-sequence coverage counters (max single-queue depth, pending upgrades, timeouts), reported as
/// distributions in the test output. Informational only: never asserted, so they cannot flake.
/// </summary>
internal sealed class CoverageStats
{
    private readonly ConcurrentDictionary<string, int> _counts = new();
    private int _sequences;

    public void Record(DriverBase driver, Op[] ops)
    {
        driver.Run(ops);
        _ = Interlocked.Increment(ref _sequences);
        Count("max queue depth " + Bucket(driver.MaxQueueDepth));
        Count("timeouts " + Bucket(driver.TimedOutCount));
        if (driver is RwDriver rw)
        {
            Count("pending upgrades " + Bucket(rw.PendingUpgrades));
        }
    }

    public void Print(ITestOutputHelper output)
    {
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{_sequences} sequences"));
        foreach (KeyValuePair<string, int> kv in _counts.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{kv.Key}: {kv.Value} ({100.0 * kv.Value / Math.Max(1, _sequences):F1}%)"));
        }
    }

    private static string Bucket(int n) => n switch
    {
        0 => "0",
        1 => "1",
        2 => "2",
        <= 5 => "3-5",
        <= 10 => "6-10",
        _ => "11+",
    };

    private void Count(string key) => _counts.AddOrUpdate(key, 1, (_, v) => v + 1);
}

/// <summary>One generated op: <see cref="Kind"/> selects the operation, <see cref="A"/> and <see cref="B"/> its arguments.</summary>
internal readonly record struct Op(int Kind, int A, int B)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"({Kind},{A},{B})");
}

/// <summary>The observable state of one request (acquisition or upgrade call).</summary>
internal enum Outcome
{
    /// <summary>Waiting: the task has not completed.</summary>
    Pending,

    /// <summary>Completed with an acquired handle that has not been released.</summary>
    Granted,

    /// <summary>Was granted and has since been released (the task still shows the acquired handle).</summary>
    Released,

    /// <summary>The task is canceled.</summary>
    Canceled,

    /// <summary>The task failed with <see cref="TimeoutException"/>.</summary>
    TimedOut,

    /// <summary>The task completed with a handle that is not acquired (Try* call that timed out or failed).</summary>
    NotAcquired,

    /// <summary>The task failed with <see cref="ObjectDisposedException"/> (abandoned upgrade).</summary>
    Disposed,
}

/// <summary>How an acquisition call is made.</summary>
internal enum Variant
{
    /// <summary>Infinite wait, no token.</summary>
    Wait,

    /// <summary>Infinite wait with a cancelable token.</summary>
    WaitCancelable,

    /// <summary>Throwing overload with a finite timeout and a cancelable token.</summary>
    Timeout,

    /// <summary>Try* overload with a finite timeout and a cancelable token.</summary>
    TryTimeout,

    /// <summary>Throwing overload with a zero timeout.</summary>
    Zero,

    /// <summary>Try* overload with a zero timeout.</summary>
    TryZero,

    /// <summary>Infinite wait with a token that is already canceled.</summary>
    PreCanceled,

    /// <summary>The synchronous Try* method.</summary>
    Sync,
}

/// <summary>One acquisition request issued by a driver, with the outcome the model expects for it.</summary>
internal sealed class Request
{
    private Func<Outcome> _observe = () => Outcome.Pending;
    private Func<object?> _result = () => null;

    public Request(int id, string label, Variant variant, int timeoutMs)
    {
        Id = id;
        Label = label;
        Variant = variant;
        TimeoutMs = timeoutMs;
    }

    public int Id { get; }

    public string Label { get; }

    public Variant Variant { get; }

    /// <summary>Gets the finite timeout used by <see cref="Variant.Timeout"/> and <see cref="Variant.TryTimeout"/>.</summary>
    public int TimeoutMs { get; }

    public Outcome Expected { get; set; } = Outcome.Pending;

    /// <summary>Gets or sets the absolute fake time (ms) at which a queued request times out; -1 for none.</summary>
    public long Deadline { get; set; } = -1;

    public CancellationTokenSource? Cts { get; set; }

    /// <summary>Gets or sets a value indicating whether the model timed this request out.</summary>
    public bool TimedOut { get; set; }

    /// <summary>Gets or sets the model's slot for this request (key, target scope, mode...), driver-specific.</summary>
    public int Slot { get; set; }

    /// <summary>Gets or sets the real handle once the request is granted.</summary>
    public object? Handle { get; set; }

    public bool ThrowsOnTimeout => Variant is Variant.Timeout or Variant.Zero;

    public bool HasTimeout => Variant is Variant.Timeout or Variant.TryTimeout;

    public bool IsImmediateOnly => Variant is Variant.Zero or Variant.TryZero or Variant.Sync;

    public Outcome FailedOutcome => ThrowsOnTimeout ? Outcome.TimedOut : Outcome.NotAcquired;

    public Outcome Observe() => _observe();

    public object? Result() => _result();

    public void Bind<T>(ValueTask<T> valueTask, Func<T, bool> isAcquired)
    {
        Observed<T> task = valueTask.Observe();
        _observe = () => ObserveTask(task, isAcquired);
        _result = () => task.Result;
    }

    public void BindSync<T>(bool acquired, T handle)
    {
        Outcome outcome = acquired ? Outcome.Granted : Outcome.NotAcquired;
        _observe = () => outcome;
        _result = () => handle;
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"#{Id} {Label} {Variant}");

    private static Outcome ObserveTask<T>(Observed<T> task, Func<T, bool> isAcquired)
    {
        if (!task.IsCompleted)
        {
            return Outcome.Pending;
        }

        if (task.IsCanceled)
        {
            return Outcome.Canceled;
        }

        if (task.IsFaulted)
        {
            return task.Exception!.InnerException switch
            {
                TimeoutException => Outcome.TimedOut,
                ObjectDisposedException => Outcome.Disposed,
                Exception e => throw new InvalidOperationException("Unexpected fault: " + e, e),
                null => throw new InvalidOperationException("Faulted without an exception."),
            };
        }

        return isAcquired(task.Result) ? Outcome.Granted : Outcome.NotAcquired;
    }
}

/// <summary>
/// Shared machinery of the model drivers: request bookkeeping, fake time, cancellation and timeout ops, and
/// the per-op comparison of every request's observed outcome with the model's expectation.
/// </summary>
internal abstract class DriverBase
{
    private readonly StringBuilder _trace = new();

    protected FakeTimeProvider Time { get; } = new();

    /// <summary>Gets the model's clock: milliseconds advanced since the start.</summary>
    protected long Now { get; private set; }

    protected List<Request> Requests { get; } = [];

    /// <summary>Gets the longest single queue (one key, one node, or the RW queue) seen after any op.</summary>
    public int MaxQueueDepth { get; private set; }

    /// <summary>Gets the number of requests that timed out (throwing or Try).</summary>
    public int TimedOutCount => Requests.Count(r => r.TimedOut);

    /// <summary>Gets the current longest single queue of the model.</summary>
    protected abstract int CurrentMaxQueue { get; }

    public void Run(Op[] ops)
    {
        try
        {
            foreach (Op op in ops)
            {
                _trace.Append(op).Append(": ");
                Apply(op);
                _trace.AppendLine();
                CheckRequests();
                CheckSnapshot();
                MaxQueueDepth = Math.Max(MaxQueueDepth, CurrentMaxQueue);
            }
        }
        catch (Exception e)
        {
            throw new InvalidOperationException(e.Message + Environment.NewLine + "Trace:" + Environment.NewLine + _trace, e);
        }
        finally
        {
            foreach (Request r in Requests)
            {
                r.Cts?.Dispose();
            }
        }
    }

    protected abstract void Apply(Op op);

    /// <summary>Compares the primitive's snapshot properties with the model; throws on mismatch.</summary>
    protected abstract void CheckSnapshot();

    /// <summary>Removes a pending request from the model after it was canceled or timed out.</summary>
    protected abstract void OnAborted(Request r);

    /// <summary>Called after a request's expected outcome became <see cref="Outcome.Granted"/> and its handle was captured.</summary>
    protected virtual void OnGranted(Request r)
    {
    }

    protected void Note(string text) => _trace.Append(text).Append(' ');

    protected static void Expect(bool condition, string what)
    {
        if (!condition)
        {
            throw new InvalidOperationException("Model mismatch: " + what);
        }
    }

    protected static void ExpectEqual<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Model mismatch: {what}: expected {expected}, actual {actual}"));
        }
    }

    protected static Variant VariantOf(int a) => (Variant)(a % 8);

    /// <summary>Timeouts are whole seconds plus the request id, so no two requests ever share a deadline.</summary>
    protected static int TimeoutMsFor(int b, int id) => ((1 + (b % 4)) * 1000) + id;

    protected Request NewRequest(string label, Variant variant, int b)
    {
        Request r = Detached(Requests.Count, label, variant, b);
        Requests.Add(r);
        Note(r.ToString());
        return r;
    }

    /// <summary>Creates a request (with its token source, canceled for <see cref="Variant.PreCanceled"/>) without tracking it.</summary>
    protected static Request Detached(int id, string label, Variant variant, int b)
    {
        var r = new Request(id, label, variant, TimeoutMsFor(b, id));
        if (variant is Variant.WaitCancelable or Variant.Timeout or Variant.TryTimeout or Variant.PreCanceled)
        {
            r.Cts = new CancellationTokenSource();
            if (variant == Variant.PreCanceled)
            {
                r.Cts.Cancel();
            }
        }

        return r;
    }

    /// <summary>
    /// Applies the common admission rules to the model: pre-canceled token, immediate entry, immediate failure
    /// (zero timeout or synchronous try), or queuing (with a deadline for finite timeouts).
    /// </summary>
    protected void Admit(Request r, bool canEnter, Action enter, Action enqueue)
    {
        if (r.Variant == Variant.PreCanceled)
        {
            r.Expected = Outcome.Canceled;
        }
        else if (canEnter)
        {
            enter();
            r.Expected = Outcome.Granted;
        }
        else if (r.IsImmediateOnly)
        {
            r.Expected = r.FailedOutcome;
        }
        else
        {
            enqueue();
            r.Expected = Outcome.Pending;
            if (r.HasTimeout)
            {
                r.Deadline = Now + r.TimeoutMs;
            }
        }
    }

    /// <summary>Issues the real async call matching <paramref name="r"/>'s variant (not <see cref="Variant.Sync"/>).</summary>
    protected static ValueTask<T> Invoke<T>(
        Request r,
        Func<CancellationToken, ValueTask<T>> wait,
        Func<TimeSpan, CancellationToken, ValueTask<T>> withTimeout,
        Func<TimeSpan, CancellationToken, ValueTask<T>> tryWithTimeout)
    {
        CancellationToken token = r.Cts?.Token ?? CancellationToken.None;
        return r.Variant switch
        {
            Variant.Wait or Variant.WaitCancelable or Variant.PreCanceled => wait(token),
            Variant.Timeout => withTimeout(TimeSpan.FromMilliseconds(r.TimeoutMs), token),
            Variant.TryTimeout => tryWithTimeout(TimeSpan.FromMilliseconds(r.TimeoutMs), token),
            Variant.Zero => withTimeout(TimeSpan.Zero, token),
            Variant.TryZero => tryWithTimeout(TimeSpan.Zero, token),
            _ => throw new InvalidOperationException("Sync variant has no async call."),
        };
    }

    /// <summary>Picks the <paramref name="a"/>-th (modulo) request matching <paramref name="filter"/>, or null.</summary>
    protected Request? Pick(int a, Func<Request, bool> filter)
    {
        var candidates = Requests.Where(filter).ToList();
        return candidates.Count == 0 ? null : candidates[a % candidates.Count];
    }

    /// <summary>
    /// Picks from the requests matching <paramref name="live"/> three times out of four (when there are any),
    /// otherwise from those matching <paramref name="any"/>, so dead-handle paths are exercised without
    /// dominating.
    /// </summary>
    protected Request? PickBiased(int a, Func<Request, bool> live, Func<Request, bool> any)
    {
        if (a % 4 != 0 && Pick(a / 4, live) is { } r)
        {
            return r;
        }

        return Pick(a, any);
    }

    /// <summary>Cancels the token of a request that has one (pending or not: canceling after a grant is a no-op).</summary>
    protected void CancelOp(int a)
    {
        Request? r = PickBiased(a, x => x.Expected == Outcome.Pending && x.Cts is { IsCancellationRequested: false }, x => x.Cts is { IsCancellationRequested: false });
        if (r is null)
        {
            return;
        }

        Note("cancel " + r);
        bool wasPending = r.Expected == Outcome.Pending;
        if (wasPending)
        {
            r.Expected = Outcome.Canceled;
            OnAborted(r);
        }

        r.Cts!.Cancel();
    }

    /// <summary>Advances fake time by whole seconds; queued requests whose deadline passed time out in deadline order.</summary>
    protected void AdvanceOp(int a)
    {
        int ms = (1 + (a % 4)) * 1000;
        Note(string.Create(CultureInfo.InvariantCulture, $"advance {ms}ms"));
        Now += ms;
        foreach (Request r in Requests.Where(x => x.Expected == Outcome.Pending && x.Deadline >= 0 && x.Deadline <= Now).OrderBy(x => x.Deadline).ToList())
        {
            // An earlier expiry in this batch may have changed nothing for r (expiries never grant a timed request
            // and then expire it in the same batch, because a granted request is no longer pending).
            if (r.Expected == Outcome.Pending)
            {
                r.Expected = r.FailedOutcome;
                r.TimedOut = true;
                OnAborted(r);
            }
        }

        Time.Advance(TimeSpan.FromMilliseconds(ms));
    }

    /// <summary>Marks a request granted by the model (as a side effect of another op).</summary>
    protected static void MarkGranted(Request r)
    {
        Expect(r.Expected == Outcome.Pending, "granting a request that is not pending: " + r);
        r.Expected = Outcome.Granted;
    }

    private void CheckRequests()
    {
        foreach (Request r in Requests)
        {
            Outcome observed = r.Observe();
            Outcome expected = r.Expected == Outcome.Released ? Outcome.Granted : r.Expected;
            if (observed != expected)
            {
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Model mismatch: request {r}: expected {r.Expected}, observed {observed}"));
            }

            if (expected == Outcome.Granted && r.Handle is null)
            {
                r.Handle = r.Result();
                OnGranted(r);
            }
        }
    }
}
#endif
