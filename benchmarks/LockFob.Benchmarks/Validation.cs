// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

namespace LockFob.Benchmarks;

internal sealed record ValidationResult(string Library, string Scenario, bool ThirdParty, string? Failure)
{
    public bool Ok => Failure is null;

    /// <summary>A documented library behaviour (e.g. a cancel/grant race) rather than a defect; reported separately.</summary>
    public bool IsNote => Failure is not null && Failure.StartsWith("NOTE:", StringComparison.Ordinal);

    public bool IsViolation => Failure is not null && !IsNote;
}

/// <summary>
/// Runs every benchmark body once under the exclusion oracle (plus scenario postconditions) BEFORE any timing.
/// A failure in LockFob is fatal (Program exits 1); a failure in a third-party library is recorded and reported.
/// </summary>
internal static class Validation
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(30);

    public static async Task<List<ValidationResult>> RunAllAsync()
    {
        var results = new List<ValidationResult>();

        foreach (var lib in Libs.Mutex)
        {
            await Check(results, lib.Name, lib.ThirdParty, "uncontended", async () =>
            {
                var o = new Oracle();
                await Workloads.MutexUncontended(lib.Create(), o);
                return OracleFailure(o);
            });
            foreach (int workers in new[] { 2, 8, 64 })
            {
                await Check(results, lib.Name, lib.ThirdParty, $"contention-{workers}-workers", async () =>
                {
                    var o = new Oracle();
                    await Workloads.MutexContention(lib.Create(), workers, o);
                    return OracleFailure(o);
                });
            }

            await Check(results, lib.Name, lib.ThirdParty, "cancel-heavy", async () =>
            {
                var o = new Oracle();
                var (cancelled, acquired, whileHeld) = await Workloads.MutexCancelHeavy(lib.Create(), o);
                // A cancelled waiter that is still granted (more acquired than expected) is a cancel/grant race. For
                // third-party libraries that is a NOTE (variable work per run); for LockFob it is a violation
                // (cancellation must win deterministically). Any other count mismatch is a violation for everyone.
                string prefix = lib.ThirdParty && acquired > Workloads.CancelWaiters / 4
                    ? "NOTE: cancel/grant race - cancelled waiter may still be granted; work varies per run: "
                    : string.Empty;
                return OracleFailure(o)
                    ?? (whileHeld > 0 ? $"{whileHeld} waiter(s) acquired while the holder still held the lock" : null)
                    ?? (cancelled != Workloads.CancelWaiters * 3 / 4 || acquired != Workloads.CancelWaiters / 4
                        ? $"{prefix}expected {Workloads.CancelWaiters * 3 / 4} cancelled + {Workloads.CancelWaiters / 4} acquired, got {cancelled} + {acquired}"
                        : null);
            });
            await Check(results, lib.Name, lib.ThirdParty, "timeout-heavy", async () =>
            {
                var o = new Oracle();
                var (a, b) = await Workloads.MutexTimeoutHeavy(lib.Create(), o);
                return OracleFailure(o)
                    ?? (a != 0 ? $"{a} timed waiter(s) acquired while the holder still held the lock" : null)
                    ?? (b != Workloads.TimeoutWaiters ? $"only {b}/{Workloads.TimeoutWaiters} long-timeout waiters acquired after release" : null);
            });
        }

        foreach (var lib in Libs.Keyed)
        {
            foreach (var (name, body) in new (string, Func<IKeyedAdapter, Oracle, Task>)[]
            {
                (nameof(Workloads.KeyedHot), Workloads.KeyedHot),
                (nameof(Workloads.KeyedUniform), Workloads.KeyedUniform),
                (nameof(Workloads.KeyedChurn), Workloads.KeyedChurn),
                // Validation-only pre-pass: KeyedChurn uses never-reused keys, so its oracle cannot fire; the
                // KeyedChurnContended pass re-uses each key across all workers so exclusion + entry removal are exercised.
                (nameof(Workloads.KeyedChurnContended), Workloads.KeyedChurnContended),
            })
            {
                await Check(results, lib.Name, lib.ThirdParty, name, async () =>
                {
                    var o = new Oracle(Workloads.KeyedOracleSpace(name));
                    var adapter = lib.Create();
                    await body(adapter, o);
                    return OracleFailure(o) ?? adapter.LeakCheck();
                });
            }
        }

        foreach (var lib in Libs.Rw)
        {
            await Check(results, lib.Name, lib.ThirdParty, "rw-uncontended", async () =>
            {
                var o = new Oracle();
                await Workloads.RwUncontended(lib.Create(), o);
                return OracleFailure(o);
            });
            foreach (var (name, writes) in new[] { ("rw-read-heavy", 1), ("rw-write-heavy", 16) })
            {
                await Check(results, lib.Name, lib.ThirdParty, name, async () =>
                {
                    var o = new Oracle();
                    await Workloads.RwMixed(lib.Create(), writes, o);
                    return OracleFailure(o);
                });
            }
        }

        return results;
    }

    private static string? OracleFailure(Oracle o)
        => o.Violations == 0 ? null : $"{o.FirstViolation} ({o.Violations} violation(s))";

    private static async Task Check(List<ValidationResult> results, string library, bool thirdParty, string scenario, Func<Task<string?>> body)
    {
        string? failure;
        var task = Task.Run(body);
        bool finished;
        using (var watchdogTimer = new CancellationTokenSource())
        {
            // Cancellable delay: once the body finishes, the watchdog's timer is stopped (CA2027).
            finished = await Task.WhenAny(task, Task.Delay(Watchdog, watchdogTimer.Token)) == task;
            watchdogTimer.Cancel();
        }

        if (!finished)
        {
            failure = $"did not complete within {Watchdog.TotalSeconds:0}s (hang / lost wake-up)";
        }
        else
        {
            try
            {
                failure = await task;
            }
            catch (Exception e)
            {
                failure = $"threw {e.GetType().Name}: {e.Message}";
            }
        }

        var r = new ValidationResult(library, scenario, thirdParty, failure);
        results.Add(r);
        Console.WriteLine($"  [{(r.Ok ? "ok  " : r.IsNote ? "NOTE" : thirdParty ? "THIRD-PARTY VIOLATION" : "LOCKFOB VIOLATION")}] {library} / {scenario}{(r.Ok ? string.Empty : ": " + failure)}");
    }
}
