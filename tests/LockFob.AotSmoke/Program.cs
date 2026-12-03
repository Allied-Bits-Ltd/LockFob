// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob;
using LockFob.HostScenarios;

// Report mode: with LOCKFOB_HOST_RESULTS set, run the shared scenarios and write the host report.
HostSettings settings = HostSettings.FromEnvironment();
if (settings.ResultsPath is not null)
{
    try
    {
        var env = new ScenarioEnvironment(
            () => LockFob.HostScenarios.Check.True(SynchronizationContext.Current is null, "SynchronizationContext.Current is null"),
            isSingleThreaded: false,
            canBlockThreads: true);
        HostReport report = await ScenarioRunner.RunAsync("Aot", "default", env, CommonScenarios.All, settings.Filter);
        HostReportWriter.WriteToFile(report, settings.ResultsPath);
        return report.ExitCode;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine(ex.ToString());
        try
        {
            // Best effort: a harness-error report lets the orchestrator show the cause.
            HostReportWriter.WriteToFile(
                new HostReport
                {
                    Host = "Aot",
                    Variant = "default",
                    Framework = RuntimeFacts.Framework,
                    Architecture = RuntimeFacts.Architecture,
                    IsBrowser = RuntimeFacts.IsBrowser,
                    IsMultithreaded = RuntimeFacts.IsMultithreaded,
                    LibraryTarget = RuntimeFacts.LibraryTarget,
                    DynamicCode = RuntimeFacts.IsDynamicCodeSupported,
                    HarnessError = ex.ToString(),
                },
                settings.ResultsPath);
        }
        catch (Exception writeEx)
        {
            Console.Error.WriteLine("Could not write the host report: " + writeEx);
        }
        return 2;
    }
}

// Exercises every primitive; each acquisition is released in a finally block. Exit code 0 means success.
static void Check(bool condition, string what)
{
    if (!condition)
    {
        throw new InvalidOperationException("AOT smoke check failed: " + what);
    }
}

try
{
    // AsyncLock: contention hands off in FIFO order.
    var mutex = new AsyncLock();
    var first = await mutex.LockAsync();
    try
    {
        Check(mutex.IsHeld, "AsyncLock.IsHeld");
        Check(!mutex.TryLock(out _), "AsyncLock.TryLock while held");
        Task<AsyncLock.Releaser> pending = mutex.LockAsync().AsTask();
        Check(!pending.IsCompleted, "second waiter queued");
        first.Dispose();
        var second = await pending;
        try { Check(second.IsAcquired, "waiter granted"); }
        finally { second.Dispose(); }
    }
    finally { first.Dispose(); }
    Check(!mutex.IsHeld, "AsyncLock released");

    var timed = await mutex.TryLockAsync(TimeSpan.FromSeconds(1));
    try { Check(timed.IsAcquired, "TryLockAsync"); }
    finally { timed.Dispose(); }

    // AsyncKeyedLock.
    var keyed = new AsyncKeyedLock<string>();
    var k = await keyed.LockAsync("a");
    try
    {
        Check(keyed.IsHeld("a") && !keyed.IsHeld("b"), "keyed IsHeld");
        var other = await keyed.LockAsync("b");
        try { Check(keyed.Count == 2, "keyed Count"); }
        finally { other.Dispose(); }
    }
    finally { k.Dispose(); }
    Check(keyed.Count == 0, "keyed entries removed");

    // AsyncReaderWriterLock: readers, writer, upgradeable read with upgrade and downgrade.
    var rw = new AsyncReaderWriterLock();
    var r1 = await rw.ReadLockAsync();
    try
    {
        var r2 = await rw.ReadLockAsync();
        try { Check(rw.CurrentReadCount == 2, "reader count"); }
        finally { r2.Dispose(); }
    }
    finally { r1.Dispose(); }

    var w = await rw.WriteLockAsync();
    AsyncReaderWriterLock.ReadReleaser dg = default;
    try
    {
        Check(rw.IsWriteHeld, "IsWriteHeld");
        dg = w.DowngradeToRead();
        Check(rw.IsReadHeld && !rw.IsWriteHeld, "downgraded to read");
    }
    // The write releaser was consumed by DowngradeToRead; disposing it again is a deliberate no-op check.
    finally { dg.Dispose(); w.Dispose(); }

    var up = await rw.UpgradeableReadLockAsync();
    try
    {
        var uw = await up.UpgradeAsync();
        try { Check(rw.IsWriteHeld, "upgraded to write"); }
        finally { uw.Dispose(); }
    }
    finally { up.Dispose(); }
    Check(!rw.IsReadHeld && !rw.IsWriteHeld && !rw.IsUpgradeableReadHeld, "rw released");

    // ReentrantAsyncLock: nested scopes.
    var re = new ReentrantAsyncLock();
    var outer = await re.LockAsync();
    try
    {
        var inner = await outer.LockNestedAsync();
        try { Check(re.IsHeld, "reentrant held"); }
        finally { inner.Dispose(); }
    }
    finally { outer.Dispose(); }
    Check(!re.IsHeld, "reentrant released");

    // Cancellation path.
    var gate = new AsyncLock();
    var held = await gate.LockAsync();
    try
    {
        using var cts = new CancellationTokenSource();
        Task<AsyncLock.Releaser> waiting = gate.LockAsync(cts.Token).AsTask();
        cts.Cancel();
        bool cancelled = false;
        try { await waiting; }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled, "cancellation observed");
    }
    finally { held.Dispose(); }
    Check(!gate.IsHeld, "gate released after cancellation");

    Console.WriteLine("LockFob AOT smoke: OK");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.ToString());
    return 1;
}
